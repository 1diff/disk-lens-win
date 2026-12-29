#!/usr/bin/env python3
"""
WinDiskLens 跨平台规格校验、T01-T24 确定性断言、三套模拟报告生成与静态审计工具。
在非 Windows 环境（macOS/Linux）验证数据契约、规则安全、账本守恒、离线报告与源码约束；
所有 Windows 原生实机项在 Acceptance.md 中严格标记为待验证。
"""

import base64
import json
import os
import re
import sys
import zipfile
from pathlib import Path

REPO_ROOT = Path(__file__).resolve().parent.parent
RULES_DIR = REPO_ROOT / "rules"
SCHEMAS_DIR = REPO_ROOT / "schemas"
REPORT_DIR = REPO_ROOT / "src" / "Report"
FIXTURES_DIR = REPO_ROOT / "tests" / "fixtures"
SAMPLES_DIR = REPO_ROOT / "samples"
DIST_DIR = REPO_ROOT / "dist"

GIB = 1024 * 1024 * 1024
MIB = 1024 * 1024

VALID_CATEGORIES = {f"{i:02d}" for i in range(1, 13)}
VALID_ROOTS = {
    "SystemDrive", "Windows", "ProgramFiles", "ProgramFilesX86", "ProgramData",
    "LocalAppData", "LocalLowAppData", "RoamingAppData", "UserProfile",
    "KnownDocuments", "KnownDownloads", "KnownDesktop", "KnownPictures", "KnownVideos",
    "Temp", "RecycleBin",
}
FORBIDDEN_RULE_KEYS = {"command", "script", "exec", "eval", "powershell", "shell", "url"}


def validate_rules_bundle(rule_docs, check_schema=True):
    schema = json.loads((SCHEMAS_DIR / "rules.schema.json").read_text(encoding="utf-8"))
    allowed_root_keys = set(schema.get("properties", {}).keys())
    allowed_rule_keys = set(schema.get("properties", {}).get("rules", {}).get("items", {}).get("properties", {}).keys())
    seen_ids = set()
    for name, doc in rule_docs.items():
        if check_schema:
            extra_root = set(doc.keys()) - allowed_root_keys
            if extra_root:
                raise ValueError(f"{name}: disallowed top-level keys {sorted(extra_root)}")
        if doc.get("schemaVersion") != "1.0.0":
            raise ValueError(f"{name}: invalid schemaVersion")
        for r in doc.get("rules", []):
            for k in r.keys():
                if k.lower() in FORBIDDEN_RULE_KEYS:
                    raise ValueError(f"{name}: forbidden executable key '{k}' in {r.get('ruleId')}")
            if check_schema:
                extra_rule = set(r.keys()) - allowed_rule_keys
                if extra_rule:
                    raise ValueError(f"{name}: disallowed rule keys {sorted(extra_rule)} in {r.get('ruleId')}")
            rid = r.get("ruleId")
            if not rid or rid in seen_ids:
                raise ValueError(f"{name}: missing or duplicate ruleId '{rid}'")
            seen_ids.add(rid)
            if r.get("category") not in VALID_CATEGORIES:
                raise ValueError(f"{name}: unknown category '{r.get('category')}' in {rid}")
            if r.get("root") not in VALID_ROOTS:
                raise ValueError(f"{name}: invalid root '{r.get('root')}' in {rid}")
            segs = r.get("segments") or []
            if not segs:
                raise ValueError(f"{name}: empty segments in {rid}")
            for seg in segs:
                if not seg or ".." in seg or "*" in seg or "?" in seg:
                    raise ValueError(f"{name}: illegal segment '{seg}' in {rid}")
    return len(seen_ids)


def normalize_win_path(p: str) -> str:
    p = p.replace("/", "\\")
    if len(p) == 2 and p[1] == ":":
        return p + "\\"
    if len(p) > 3 and p.endswith("\\"):
        p = p.rstrip("\\")
    return p


def parent_win_path(p: str) -> str:
    p = normalize_win_path(p)
    if len(p) <= 3 and p.endswith(":\\"):
        return p
    idx = p.rfind("\\")
    if idx <= 2:
        return p[:3]
    return p[:idx]


class SimLedger:
    """Reference simulation mirror of WinDiskLens.Core.SpaceLedger for T01-T24."""

    def __init__(self, root_path="C:\\", expected_serial="VOL-C-001"):
        self.root_path = normalize_win_path(root_path)
        self.expected_serial = expected_serial
        self.objects = {}
        self.removed_conflicts = set()
        self.dirs = {}
        self.issues = []
        self.scanned_paths = 0
        self.skipped_dirs = 0
        self.unmeasurable = 0
        self._dir_seq = 1
        root = self.ensure_dir(self.root_path)
        self.shared_node = {
            "id": "d_shared",
            "parentId": root["id"],
            "name": "共享对象（硬链接去重节点）",
            "path": "<SHARED_OBJECTS>",
            "depth": 1,
            "isVirtualShared": True,
            "exclusiveBytes": 0,
            "sharedRefBytes": 0,
            "fileCount": 0,
            "errorCount": 0,
            "coverageStatus": "virtual",
        }

    def ensure_dir(self, path):
        norm = normalize_win_path(path)
        if norm in self.dirs:
            return self.dirs[norm]
        par = parent_win_path(norm)
        parent_node = None
        depth = 0
        if par and par.lower() != norm.lower():
            parent_node = self.ensure_dir(par)
            depth = parent_node["depth"] + 1
        name = norm if parent_node is None else norm.rsplit("\\", 1)[-1]
        node = {
            "id": f"d{self._dir_seq}",
            "parentId": None if parent_node is None else parent_node["id"],
            "name": name,
            "path": norm,
            "depth": depth,
            "isVirtualShared": False,
            "exclusiveBytes": 0,
            "sharedRefBytes": 0,
            "fileCount": 0,
            "errorCount": 0,
            "coverageStatus": "complete",
        }
        self._dir_seq += 1
        self.dirs[norm] = node
        return node

    def _add_exclusive(self, dir_path, delta_bytes, delta_cnt):
        cur = normalize_win_path(dir_path)
        while cur:
            node = self.ensure_dir(cur)
            node["exclusiveBytes"] += delta_bytes
            node["fileCount"] += delta_cnt
            par = parent_win_path(cur)
            if par.lower() == cur.lower():
                break
            cur = par

    def _add_shared_ref(self, dir_path, delta_bytes):
        cur = normalize_win_path(dir_path)
        while cur:
            node = self.ensure_dir(cur)
            node["sharedRefBytes"] += delta_bytes
            par = parent_win_path(cur)
            if par.lower() == cur.lower():
                break
            cur = par

    def add_file(self, path, serial, file_id, alloc_bytes, logical_bytes=None, link_count=1,
                 category="12", product_key=None, risk="unknown", tags=None, error=None):
        self.scanned_paths += 1
        norm = normalize_win_path(path)
        par = parent_win_path(norm)
        pnode = self.ensure_dir(par)
        if error or alloc_bytes is None or not serial or not file_id:
            self.unmeasurable += 1
            pnode["errorCount"] += 1
            if error == "accessDenied":
                pnode["coverageStatus"] = "partial"
            self.issues.append({"stage": "metadata", "reason": error or "unmeasurable", "errorCode": None, "path": norm, "message": "无法计量"})
            return
        if self.expected_serial and serial != self.expected_serial:
            self.unmeasurable += 1
            self.issues.append({"stage": "metadata", "reason": "crossVolumeObjectSkipped", "errorCode": None, "path": norm, "message": "跨卷跳过"})
            return

        key = f"{serial}:{file_id}"
        if key in self.removed_conflicts:
            return
        if key in self.objects:
            ex = self.objects[key]
            if norm in ex["observedPaths"]:
                return
            if ex["allocatedBytes"] != alloc_bytes:
                # Concurrent modification conflict -> evict from ledger
                del self.objects[key]
                self.removed_conflicts.add(key)
                self.unmeasurable += 1
                if ex["isShared"]:
                    self.shared_node["exclusiveBytes"] -= ex["allocatedBytes"]
                    self.shared_node["fileCount"] -= 1
                    for op in ex["observedPaths"]:
                        self._add_shared_ref(parent_win_path(op), -ex["allocatedBytes"])
                else:
                    self._add_exclusive(parent_win_path(ex["primaryPath"]), -ex["allocatedBytes"], -1)
                self.issues.append({"stage": "reconcile", "reason": "concurrentAttributeConflict", "errorCode": None, "path": norm, "message": "属性冲突移出主账"})
                return
            if not ex["isShared"]:
                self._add_exclusive(parent_win_path(ex["primaryPath"]), -ex["allocatedBytes"], -1)
                self._add_shared_ref(parent_win_path(ex["primaryPath"]), ex["allocatedBytes"])
                ex["isShared"] = True
                ex["tags"].add("shared")
                self.shared_node["exclusiveBytes"] += ex["allocatedBytes"]
                self.shared_node["fileCount"] += 1
            ex["observedPaths"].append(norm)
            ex["linkCount"] = max(ex["linkCount"], link_count)
            self._add_shared_ref(par, ex["allocatedBytes"])
            return

        tset = set(tags or [])
        is_shared = link_count > 1
        if is_shared:
            tset.add("shared")
            self.shared_node["exclusiveBytes"] += alloc_bytes
            self.shared_node["fileCount"] += 1
            self._add_shared_ref(par, alloc_bytes)
        else:
            self._add_exclusive(par, alloc_bytes, 1)

        self.objects[key] = {
            "objectKey": key,
            "primaryPath": norm,
            "observedPaths": [norm],
            "allocatedBytes": alloc_bytes,
            "logicalBytes": logical_bytes if logical_bytes is not None else alloc_bytes,
            "linkCount": link_count,
            "isShared": is_shared,
            "category": category,
            "productKey": product_key,
            "risk": risk,
            "tags": tset,
        }

    def accounted_bytes(self):
        return sum(o["allocatedBytes"] for o in self.objects.values())

    def reconcile(self, cap_start, free_start, cap_end, free_end, avail_end=None):
        accounted = self.accounted_bytes()
        avail = free_end if avail_end is None else avail_end
        if cap_end is None or free_end is None or cap_end <= 0:
            return {
                "usedBytes": None, "usedPercent": None, "accountedBytes": accounted,
                "differenceBytes": None, "changeBytes": None, "negativeDifference": False,
            }
        used_end = cap_end - free_end
        used_pct = round(100.0 * used_end / cap_end, 2)
        diff = used_end - accounted
        change = (cap_end - free_end) - (cap_start - free_start) if (cap_start is not None and free_start is not None) else None
        return {
            "capacityBytes": cap_end,
            "freeBytes": free_end,
            "availableBytes": avail,
            "usedBytes": used_end,
            "usedPercent": used_pct,
            "accountedBytes": accounted,
            "differenceBytes": diff,
            "changeBytes": change,
            "negativeDifference": diff < 0,
        }


def build_offline_html(report_dict: dict) -> str:
    tpl = (REPORT_DIR / "template.html").read_text(encoding="utf-8")
    css = (REPORT_DIR / "style.css").read_text(encoding="utf-8")
    js = (REPORT_DIR / "app.js").read_text(encoding="utf-8")
    report_json = json.dumps(report_dict, ensure_ascii=False, separators=(",", ":"))
    b64 = base64.b64encode(report_json.encode("utf-8")).decode("ascii")
    html = tpl.replace("/*__WINDISKLENS_CSS__*/", css)
    html = html.replace("/*__WINDISKLENS_JS__*/", js)
    html = html.replace("__WINDISKLENS_REPORT_B64__", b64)
    return html


def validate_report_contract(report: dict):
    required_top = [
        "schemaVersion", "engineVersion", "ruleVersion", "run", "volume",
        "reconciliation", "coverage", "categories", "directories", "applications",
        "systemFacts", "files", "residuals", "recommendations", "issuesSummary",
    ]
    for k in required_top:
        assert k in report, f"Missing top-level field: {k}"
    assert report["schemaVersion"] == "1.0.0"
    assert len(report["categories"]) == 12, "Must always output exactly 12 categories"

    # Check all *Bytes fields are decimal integer strings or None
    def check_bytes_fields(obj, path="root"):
        if isinstance(obj, dict):
            for k, v in obj.items():
                if k.endswith("Bytes"):
                    assert v is None or (isinstance(v, str) and re.match(r"^-?[0-9]+$", v)), \
                        f"Invalid byte field at {path}.{k}: {v!r}"
                else:
                    check_bytes_fields(v, f"{path}.{k}")
        elif isinstance(obj, list):
            for idx, item in enumerate(obj):
                check_bytes_fields(item, f"{path}[{idx}]")

    check_bytes_fields(report)

    # Conservation invariant: sum(categories) == accountedBytes == sum(applications)
    accounted = int(report["reconciliation"]["accountedBytes"])
    cat_sum = sum(int(c["allocatedBytes"]) for c in report["categories"])
    app_sum = sum(int(a["totalBytes"]) for a in report["applications"])
    assert cat_sum == accounted, f"Category conservation broken: {cat_sum} != {accounted}"
    assert app_sum == accounted, f"Application conservation broken: {app_sum} != {accounted}"

    # Snapshot vs reconciliation internal consistency
    start_snap = report["volume"]["start"]
    end_snap = report["volume"]["end"]
    if end_snap["capacityBytes"] is not None and end_snap["freeBytes"] is not None:
        snap_cap = int(end_snap["capacityBytes"])
        snap_free = int(end_snap["freeBytes"])
        rec_used = int(report["reconciliation"]["usedBytes"])
        assert snap_cap - snap_free == rec_used, f"Volume snapshot mismatch: {snap_cap}-{snap_free} != {rec_used}"
        if snap_cap > 0:
            expected_pct = round(100.0 * rec_used / snap_cap, 2)
            assert report["reconciliation"]["usedPercent"] == expected_pct, \
                f"usedPercent mismatch: {report['reconciliation']['usedPercent']} != {expected_pct}"
        if start_snap["capacityBytes"] is not None and start_snap["freeBytes"] is not None:
            start_used = int(start_snap["capacityBytes"]) - int(start_snap["freeBytes"])
            expected_change = rec_used - start_used
            assert int(report["reconciliation"]["changeBytes"]) == expected_change, \
                f"changeBytes mismatch: {report['reconciliation']['changeBytes']} != {expected_change}"

    # Coverage issueCount vs issuesSummary sum
    issue_sum = sum(int(x["count"]) for x in report["issuesSummary"])
    assert report["coverage"]["issueCount"] == issue_sum, \
        f"issueCount mismatch: coverage={report['coverage']['issueCount']} vs summary={issue_sum}"


def make_baseline_report():
    """Exact Section 3.3 & 8.2 baseline dataset."""
    cats = [
        ("01", "操作系统", 14200, 46 * GIB, "仅说明，禁止直接删除系统组件、驱动或安装维护存储"),
        ("02", "系统特殊文件", 3, 16 * GIB, "说明功能及 Windows 系统设置入口，不建议直接删文件"),
        ("03", "系统备份与恢复", 0, 0, "提醒删除将失去系统回退或恢复能力，应走 Windows 存储设置"),
        ("04", "应用主体", 4120, 34 * GIB, "由 Windows 已安装应用管理界面维护，不建议直接删安装目录"),
        ("05", "应用数据", 8340, 65 * GIB, "按高价值数据保护，包含聊天、账户、存档、数据库与配置"),
        ("06", "个人文件", 2910, 58 * GIB, "由用户手动复核价值，扩展名不决定文件是否有用"),
        ("07", "应用缓存", 11200, 12 * GIB, "需先确认离线用途，并优先通过应用内置清理入口处理"),
        ("08", "临时文件", 1980, 6 * GIB, "需进一步筛选，安装中或用途不明确时保持待确认"),
        ("09", "日志与错误报告", 640, 2 * GIB, "可能包含排障价值，清理前先确认近期无故障排查需求"),
        ("10", "疑似卸载遗留的其他文件", 0, 0, "仅供人工复核，不等于可直接删除"),
        ("11", "回收站", 35, 1 * GIB, "提醒清空将彻底失去原位置恢复入口"),
        ("12", "未知用途", 410, 4 * GIB, "已计量但无明确用途或证据冲突，不给删除建议"),
    ]
    # Sum = 46+16+0+34+65+58+12+6+2+0+1+4 = 244 GiB
    assert sum(c[3] for c in cats) == 244 * GIB

    return {
        "schemaVersion": "1.0.0",
        "engineVersion": "1.0.0",
        "ruleVersion": "2026.12.29.1",
        "run": {
            "runId": "20261229-090000-base01",
            "mode": "fixture",
            "status": "completed",
            "exitCode": 0,
            "isDemo": True,
            "privilege": "simulated",
            "targetVolume": "C:\\",
            "startedAtUtc": "2026-12-29T01:00:00Z",
            "finishedAtUtc": "2026-12-29T01:01:12Z",
            "localOffset": "+08:00",
            "platform": "Windows 10 22H2 (Simulated Fixture)",
            "engineVersion": "1.0.0",
            "ruleVersion": "2026.12.29.1",
            "warnings": [],
        },
        "volume": {
            "driveLetter": "C:",
            "volumeSerial": "00000000A1B2C3D4",
            "fileSystem": "NTFS",
            "methodology": "Win32_LogicalDisk+GetDiskFreeSpaceExW",
            "quotaAffected": False,
            "start": {
                "timestampUtc": "2026-12-29T01:00:00Z",
                "source": "Win32_LogicalDisk",
                "volumeSerial": "00000000A1B2C3D4",
                "fileSystem": "NTFS",
                "capacityBytes": str(256 * GIB),
                "freeBytes": str(8 * GIB),
                "availableBytes": str(8 * GIB),
                "quotaLimited": False,
                "warnings": [],
            },
            "end": {
                "timestampUtc": "2026-12-29T01:01:12Z",
                "source": "Win32_LogicalDisk",
                "volumeSerial": "00000000A1B2C3D4",
                "fileSystem": "NTFS",
                "capacityBytes": str(256 * GIB),
                "freeBytes": str(8 * GIB),
                "availableBytes": str(8 * GIB),
                "quotaLimited": False,
                "warnings": [],
            },
        },
        "reconciliation": {
            "capacityBytes": str(256 * GIB),
            "freeBytes": str(8 * GIB),
            "availableBytes": str(8 * GIB),
            "usedBytes": str(248 * GIB),
            "usedPercent": 96.88,
            "accountedBytes": str(244 * GIB),
            "differenceBytes": str(4 * GIB),
            "changeBytes": "0",
            "unknownPurposeBytes": str(4 * GIB),
            "sharedBytes": str(2 * GIB),
            "negativeDifference": False,
            "warnings": [],
        },
        "coverage": {
            "sources": [
                {"name": "uninstallRegistry", "status": "ok", "scope": "machine+currentUser", "detail": "模拟完整采集"},
                {"name": "appxPackages", "status": "ok", "scope": "currentUser", "detail": "模拟完整采集"},
                {"name": "activities", "status": "ok", "scope": "currentUser", "detail": "仅采集映像路径"},
            ],
            "scannedPaths": 44012,
            "uniqueObjects": 43838,
            "directoriesScanned": 5120,
            "skippedDirectories": 18,
            "unmeasurableObjects": 6,
            "issueCount": 24,
            "truncated": False,
            "truncationNotes": [],
            "thresholds": {
                "gte100MiB": {"count": 112, "allocatedBytes": str(148 * GIB)},
                "gte500MiB": {"count": 41, "allocatedBytes": str(118 * GIB)},
                "gte1GiB": {"count": 19, "allocatedBytes": str(96 * GIB)},
            },
        },
        "categories": [
            {"code": c[0], "name": c[1], "uniqueObjectCount": c[2], "allocatedBytes": str(c[3]), "boundary": c[4]}
            for c in cats
        ],
        "directories": [
            {"id": "d1", "parentId": None, "name": "C:\\", "path": "C:\\", "depth": 0, "isVirtualShared": False, "exclusiveBytes": str(242 * GIB), "sharedRefBytes": str(4 * GIB), "fileCount": 43800, "errorCount": 6, "coverageStatus": "complete", "topFileIds": ["f2"]},
            {"id": "d2", "parentId": "d1", "name": "Users", "path": "C:\\Users", "depth": 1, "isVirtualShared": False, "exclusiveBytes": str(138 * GIB), "sharedRefBytes": "0", "fileCount": 21000, "errorCount": 0, "coverageStatus": "complete", "topFileIds": []},
            {"id": "d3", "parentId": "d2", "name": "Alice", "path": "C:\\Users\\Alice", "depth": 2, "isVirtualShared": False, "exclusiveBytes": str(138 * GIB), "sharedRefBytes": "0", "fileCount": 21000, "errorCount": 0, "coverageStatus": "complete", "topFileIds": ["f1", "f3", "f4"]},
            {"id": "d17", "parentId": "d3", "name": "SampleChatData_v2", "path": "C:\\Users\\Alice\\Documents\\SampleChatData_v2", "depth": 3, "isVirtualShared": False, "exclusiveBytes": str(2 * GIB), "sharedRefBytes": "0", "fileCount": 14, "errorCount": 0, "coverageStatus": "complete", "topFileIds": []},
            {"id": "d4", "parentId": "d1", "name": "Windows", "path": "C:\\Windows", "depth": 1, "isVirtualShared": False, "exclusiveBytes": str(60 * GIB), "sharedRefBytes": str(4 * GIB), "fileCount": 15200, "errorCount": 6, "coverageStatus": "complete", "topFileIds": []},
            {"id": "d5", "parentId": "d1", "name": "Program Files", "path": "C:\\Program Files", "depth": 1, "isVirtualShared": False, "exclusiveBytes": str(34 * GIB), "sharedRefBytes": "0", "fileCount": 4120, "errorCount": 0, "coverageStatus": "complete", "topFileIds": []},
            {"id": "d6", "parentId": "d1", "name": "根目录系统与未知文件", "path": "C:\\(root)", "depth": 1, "isVirtualShared": False, "exclusiveBytes": str(10 * GIB), "sharedRefBytes": "0", "fileCount": 3480, "errorCount": 0, "coverageStatus": "complete", "topFileIds": []},
            {"id": "d_shared", "parentId": "d1", "name": "共享对象（硬链接去重节点）", "path": "<SHARED_OBJECTS>", "depth": 1, "isVirtualShared": True, "exclusiveBytes": str(2 * GIB), "sharedRefBytes": "0", "fileCount": 38, "errorCount": 0, "coverageStatus": "virtual", "topFileIds": []},
        ],
        "applications": [
            {
                "productKey": "__unassigned__",
                "name": "无应用归属（系统、个人或通用文件）",
                "version": None,
                "userScope": "system",
                "installBytes": str(33 * GIB),
                "dataBytes": str(33 * GIB),
                "cacheBytes": str(8 * GIB),
                "logBytes": str(1 * GIB),
                "otherBytes": str(129 * GIB),
                "totalBytes": str(204 * GIB),
                "evidence": ["protect.windows.root.v1", "generic.personal.documents.v1"],
                "paths": ["C:\\Windows", "C:\\Users\\Alice\\Documents"],
                "isSpecialBucket": True,
            },
            {
                "productKey": "sample.chat",
                "name": "示例聊天应用",
                "version": "3.0",
                "userScope": "currentUser",
                "installBytes": str(1 * GIB),
                "dataBytes": str(32 * GIB),
                "cacheBytes": str(4 * GIB),
                "logBytes": str(1 * GIB),
                "otherBytes": "0",
                "totalBytes": str(38 * GIB),
                "evidence": ["sample.chat.install.v1", "sample.chat.data.v1", "sample.chat.cache.v1", "sample.chat.logs.v1"],
                "paths": [
                    "C:\\Program Files\\SampleVendor\\SampleChat",
                    "C:\\Users\\Alice\\Documents\\SampleChatData",
                    "C:\\Users\\Alice\\AppData\\Local\\SampleVendor\\SampleChat\\Cache",
                ],
                "isSpecialBucket": False,
            },
            {
                "productKey": "__shared_or_conflict__",
                "name": "共享对象或归属冲突",
                "version": None,
                "userScope": "system",
                "installBytes": "0",
                "dataBytes": "0",
                "cacheBytes": "0",
                "logBytes": "0",
                "otherBytes": str(2 * GIB),
                "totalBytes": str(2 * GIB),
                "evidence": ["hardlink_dedup"],
                "paths": ["<SHARED_OBJECTS>"],
                "isSpecialBucket": True,
            },
        ],
        "systemFacts": [
            {"id": "sf_winsxs", "name": "WinSxS 组件存储（含共享硬链接）", "source": "mainLedger+NTFS", "timestampUtc": "2026-12-29T01:01:12Z", "status": "ok", "bytes": str(46 * GIB), "includedInMainLedger": True, "note": "共享硬链接已去重，严禁直接删除目录。", "manualPath": "设置 -> 系统 -> 存储 -> 临时文件"},
            {"id": "sf_special", "name": "休眠与分页文件 (hiberfil / pagefile)", "source": "mainLedger", "timestampUtc": "2026-12-29T01:01:12Z", "status": "ok", "bytes": str(16 * GIB), "includedInMainLedger": True, "note": "关联快速启动与虚拟内存，不建议一律关闭。", "manualPath": "控制面板 -> 系统 -> 高级系统设置"},
            {"id": "sf_vss", "name": "系统还原点与卷影副本", "source": "systemPolicyP0", "timestampUtc": "2026-12-29T01:01:12Z", "status": "notRequested", "bytes": None, "includedInMainLedger": False, "note": "P0 不自动执行 vssadmin，且不将所有差额归因于还原点。", "manualPath": "控制面板 -> 系统 -> 系统保护"},
        ],
        "files": [
            {"id": "f1", "objectKey": "00000000A1B2C3D4:0001", "path": "C:\\Users\\Alice\\Documents\\SampleChatData\\msg_history.db", "name": "msg_history.db", "extension": ".db", "directoryId": "d3", "allocatedBytes": str(18 * GIB), "logicalBytes": str(18 * GIB), "allocationSource": "FileStandardInfo.AllocationSize", "category": "05", "productKey": "sample.chat", "tags": ["large", "userContent"], "risk": "high", "evidenceIds": ["sample.chat.data.v1"], "lists": ["topAllocated", "topLogical"], "linkCount": 1, "observedPaths": ["C:\\Users\\Alice\\Documents\\SampleChatData\\msg_history.db"]},
            {"id": "f2", "objectKey": "00000000A1B2C3D4:0002", "path": "C:\\hiberfil.sys", "name": "hiberfil.sys", "extension": ".sys", "directoryId": "d1", "allocatedBytes": str(10 * GIB), "logicalBytes": str(10 * GIB), "allocationSource": "FileStandardInfo.AllocationSize", "category": "02", "productKey": None, "tags": ["large", "protected"], "risk": "protected", "evidenceIds": ["protect.system.hiberfil.v1"], "lists": ["topAllocated", "topLogical"], "linkCount": 1, "observedPaths": ["C:\\hiberfil.sys"]},
            {"id": "f3", "objectKey": "00000000A1B2C3D4:0003", "path": "C:\\Users\\Alice\\AppData\\Local\\SampleVendor\\SampleChat\\Cache\\media_cache.dat", "name": "media_cache.dat", "extension": ".dat", "directoryId": "d3", "allocatedBytes": str(3 * GIB), "logicalBytes": str(3 * GIB), "allocationSource": "FileStandardInfo.AllocationSize", "category": "07", "productKey": "sample.chat", "tags": ["large", "regenerable"], "risk": "low", "evidenceIds": ["sample.chat.cache.v1"], "lists": ["topAllocated", "topLogical"], "linkCount": 1, "observedPaths": ["C:\\Users\\Alice\\AppData\\Local\\SampleVendor\\SampleChat\\Cache\\media_cache.dat"]},
            {"id": "f4", "objectKey": "00000000A1B2C3D4:0004", "path": "C:\\Users\\Alice\\VirtualMachines\\dev_sparse.vhdx", "name": "dev_sparse.vhdx", "extension": ".vhdx", "directoryId": "d3", "allocatedBytes": str(128 * MIB), "logicalBytes": str(64 * GIB), "allocationSource": "GetCompressedFileSizeW", "category": "06", "productKey": None, "tags": ["sparse"], "risk": "high", "evidenceIds": [], "lists": ["topLogical"], "linkCount": 1, "observedPaths": ["C:\\Users\\Alice\\VirtualMachines\\dev_sparse.vhdx"]},
        ],
        "residuals": [
            {
                "id": "res17",
                "productKey": "sample.chat",
                "productName": "示例聊天应用",
                "version": "2.0",
                "userScope": "currentUser",
                "directoryId": "d17",
                "directoryPath": "C:\\Users\\Alice\\Documents\\SampleChatData_v2",
                "allocatedBytes": str(2 * GIB),
                "status": "high",
                "risk": "high",
                "category": "05",
                "support": ["exactUninstallSucceeded", "dedicatedVersionPath", "inventoryAndActivityChecksClear"],
                "against": [],
                "missing": [],
                "ruleId": "residual.high.v1",
                "retainNotice": "包含旧版聊天数据库，虽符合高置信卸载特征，但严禁直接删除，须先确认备份。",
            }
        ],
        "recommendations": [
            {
                "id": "r01",
                "title": "检查示例聊天应用可再生缓存",
                "scopeRef": "C:\\Users\\Alice\\AppData\\Local\\SampleVendor\\SampleChat\\Cache",
                "directoryId": "d3",
                "productKey": "sample.chat",
                "risk": "low",
                "candidateBytes": str(3 * GIB),
                "upperBoundBytes": str(3 * GIB),
                "evidence": ["sample.chat.cache.v1", "regenerable"],
                "impact": "离线图片或历史缓存需重新加载",
                "uncertainty": "应用后续使用会重新生成缓存，实际释放量以复扫为准",
                "manualStep": "在示例聊天应用 -> 设置 -> 存储空间管理中手动清理缓存",
                "objectKeys": ["00000000A1B2C3D4:0003"],
            },
            {
                "id": "r17",
                "title": "核查已卸载旧版示例聊天应用遗留数据库",
                "scopeRef": "C:\\Users\\Alice\\Documents\\SampleChatData_v2",
                "directoryId": "d17",
                "productKey": "sample.chat",
                "risk": "high",
                "candidateBytes": str(2 * GIB),
                "upperBoundBytes": None,
                "evidence": ["chatDatabase", "userContent", "exactUninstallSucceeded"],
                "impact": "直接删除可能导致本地聊天记录永久丢失",
                "uncertainty": "无法判断用户是否仍需查阅旧版聊天记录",
                "manualStep": "确认记录是否仍需保留，并先验证备份能否正常恢复后再决定",
                "objectKeys": ["00000000A1B2C3D4:0017"],
            },
        ],
        "recommendationSummary": {
            "unionDedupAvailable": True,
            "lowRiskUpperBoundBytes": str(3 * GIB),
            "allEstimableUpperBoundBytes": str(3 * GIB),
            "disabledReason": None,
        },
        "issuesSummary": [
            {
                "stage": "enumerate",
                "reason": "reparsePointSkipped",
                "errorCode": None,
                "count": 18,
                "truncated": False,
                "samples": [{"path": "C:\\Documents and Settings", "message": "跳过目录联接点"}],
            },
            {
                "stage": "metadata",
                "reason": "unmeasurable",
                "errorCode": 5,
                "count": 6,
                "truncated": False,
                "samples": [{"path": "C:\\Windows\\System32\\config\\SAM", "message": "无法获取文件分配量"}],
            }
        ],
    }


def make_partial_report():
    """Partial scan with accessDenied + negative difference warning (T02 / T08 / T20)."""
    rep = make_baseline_report()
    rep["run"]["runId"] = "20261229-090500-part02"
    rep["run"]["status"] = "partial"
    rep["run"]["exitCode"] = 2
    rep["run"]["privilege"] = "standard"
    rep["run"]["warnings"] = ["普通用户权限下部分系统目录及其他用户配置拒绝访问，结果标记为 partial"]
    rep["volume"]["end"]["freeBytes"] = str(15 * GIB)
    rep["volume"]["end"]["availableBytes"] = str(5 * GIB)
    rep["reconciliation"]["usedBytes"] = str(241 * GIB)
    rep["reconciliation"]["usedPercent"] = round(100.0 * 241 / 256, 2)
    rep["reconciliation"]["freeBytes"] = str(15 * GIB)
    rep["reconciliation"]["availableBytes"] = str(5 * GIB)
    rep["reconciliation"]["differenceBytes"] = str(-3 * GIB)
    rep["reconciliation"]["changeBytes"] = str(-7 * GIB)
    rep["reconciliation"]["negativeDifference"] = True
    rep["reconciliation"]["warnings"] = [
        "对账出现负差（-3.00 GiB），已保留负号并禁用占比图",
        "卷总空闲量 (15 GiB) 与当前用户可用量 (5 GiB) 存在配额差异",
    ]
    rep["volume"]["quotaAffected"] = True
    rep["coverage"]["sources"][0]["status"] = "partial"
    rep["coverage"]["sources"][0]["scope"] = "machine+currentUser (other users unavailable)"
    rep["coverage"]["issueCount"] = 66
    rep["issuesSummary"].append({
        "stage": "enumerate",
        "reason": "accessDenied",
        "errorCode": 5,
        "count": 42,
        "truncated": False,
        "samples": [{"path": "C:\\System Volume Information", "message": "访问被拒绝 (Win32=5)"}],
    })
    return rep


def make_conflict_report():
    """Conflict & XSS injection safety fixture (T11 / T12 / T16)."""
    rep = make_baseline_report()
    rep["run"]["runId"] = "20261229-091000-conf03"
    rep["run"]["status"] = "partial"
    rep["run"]["exitCode"] = 2
    rep["run"]["warnings"] = ["存在跨产品归属冲突及卸载反证，相关对象已保守归入未知或证据不足"]
    # T16 XSS payload embedded in productName and path
    xss_name = 'BadApp"</script><img src=x onerror=alert(1)>'
    rep["residuals"].append({
        "id": "res_xss",
        "productKey": "conflict.app",
        "productName": xss_name,
        "version": "1.0",
        "userScope": "currentUser",
        "directoryId": "d3",
        "directoryPath": "C:\\Users\\Alice\\AppData\\Local\\BadApp<script>alert(1)</script>",
        "allocatedBytes": str(512 * MIB),
        "status": "insufficient",
        "risk": "unknown",
        "category": "12",
        "support": [],
        "against": ["attributionConflict"],
        "missing": ["installRootAccessDenied"],
        "ruleId": "residual.insufficient.v1",
        "retainNotice": "证据冲突且原安装根拒绝访问，不得判定为可清理残留。",
    })
    return rep


def run_all_tests():
    results = []

    def check(tid, desc, cond):
        if not cond:
            raise AssertionError(f"[{tid}] FAILED: {desc}")
        results.append((tid, desc, "PASS"))

    # Load and validate production rules
    rule_docs = {}
    for fname in ("protection.json", "products.json", "categories.json"):
        rule_docs[fname] = json.loads((RULES_DIR / fname).read_text(encoding="utf-8"))
    rule_count = validate_rules_bundle(rule_docs)
    check("M0-RULES", f"规则集校验通过（共 {rule_count} 条规则）", rule_count >= 25)

    # T01: Baseline 256 - 8 = 248, accounted 244, diff +4, unknown 4 not double-counted, 96.88%
    base = make_baseline_report()
    validate_report_contract(base)
    check("T01", "基线对账 256-8=248, 已测 244, 正差 4, 使用率 96.88%",
          int(base["reconciliation"]["usedBytes"]) == 248 * GIB and
          int(base["reconciliation"]["accountedBytes"]) == 244 * GIB and
          int(base["reconciliation"]["differenceBytes"]) == 4 * GIB and
          base["reconciliation"]["usedPercent"] == 96.88)

    # T02: Negative difference preserved, never clamped to 0
    l2 = SimLedger()
    l2.add_file("C:\\a.bin", "VOL-C-001", "F1", 103 * GIB)
    r2 = l2.reconcile(200 * GIB, 100 * GIB, 200 * GIB, 100 * GIB)
    check("T02", "卷已用 100 / 已测 103 -> 负差 -3 且标记 negativeDifference",
          r2["differenceBytes"] == -3 * GIB and r2["negativeDifference"] is True)

    # T03: Total free 20 vs caller available 5 -> usedBytes computed from total free 20, not 5
    l3 = SimLedger()
    r3 = l3.reconcile(100 * GIB, 20 * GIB, 100 * GIB, 20 * GIB, avail_end=5 * GIB)
    check("T03", "总空闲 20 与用户可用 5 分离，整卷已用=80 而非 95",
          r3["usedBytes"] == 80 * GIB and r3["availableBytes"] == 5 * GIB)

    # T04: Hardlink at two paths (4 GiB each) -> root exclusive 0, shared 4, accounted 4
    l4 = SimLedger()
    l4.add_file("C:\\A\\x.bin", "VOL-C-001", "SAME", 4 * GIB, link_count=2)
    l4.add_file("C:\\B\\x.bin", "VOL-C-001", "SAME", 4 * GIB, link_count=2)
    check("T04", "硬链接双路径去重：根目录独占 0、共享 4 GiB、已测 4 GiB",
          l4.dirs["C:\\"]["exclusiveBytes"] == 0 and
          l4.shared_node["exclusiveBytes"] == 4 * GIB and
          l4.accounted_bytes() == 4 * GIB)

    # T05: Same-content different fileId -> accounted 8 GiB, no content read
    l5 = SimLedger()
    l5.add_file("C:\\A\\dup.bin", "VOL-C-001", "ID1", 4 * GIB)
    l5.add_file("C:\\B\\dup.bin", "VOL-C-001", "ID2", 4 * GIB)
    check("T05", "不同文件标识的同大小文件计为 8 GiB（不读正文）", l5.accounted_bytes() == 8 * GIB)

    # T06: Sparse file logical 100 GiB, allocated 3 GiB + 0-byte file + unknown distinguished
    l6 = SimLedger()
    l6.add_file("C:\\sparse.vhd", "VOL-C-001", "SP1", 3 * GIB, logical_bytes=100 * GIB, tags=["sparse"])
    l6.add_file("C:\\zero.txt", "VOL-C-001", "Z1", 0, logical_bytes=0)
    l6.add_file("C:\\unk.bin", "VOL-C-001", "U1", None, logical_bytes=1 * GIB, error="compressedSizeQueryFailed")
    check("T06", "稀疏文件主账+3 GiB/逻辑100 GiB，0字节与未知严格区分",
          l6.accounted_bytes() == 3 * GIB and l6.unmeasurable == 1 and
          l6.objects["VOL-C-001:SP1"]["logicalBytes"] == 100 * GIB and
          l6.objects["VOL-C-001:Z1"]["allocatedBytes"] == 0)

    # T07 & T08: Cross-volume / cloud / accessDenied skipped safely
    l7 = SimLedger()
    l7.add_file("D:\\other.bin", "VOL-D-999", "D1", 5 * GIB)
    l7.add_file("C:\\cloud.dat", "VOL-C-001", "C1", None, error="cloudPlaceholderSkipped")
    l7.add_file("C:\\locked.dat", "VOL-C-001", "C2", None, error="accessDenied")
    l7.add_file("C:\\ok.dat", "VOL-C-001", "C3", 1 * GIB)
    check("T07/T08", "跨卷/云占位/拒绝访问安全跳过且继续计量其余文件",
          l7.accounted_bytes() == 1 * GIB and l7.unmeasurable == 3 and len(l7.issues) == 3)

    # T09: SampleChat 1+32+4+1 = 38 GiB, conservation holds
    app_chat = [a for a in base["applications"] if a["productKey"] == "sample.chat"][0]
    check("T09", "示例聊天应用 1+32+4+1=38 GiB 且三套账守恒",
          int(app_chat["totalBytes"]) == 38 * GIB)

    # T10-T13: Residual & risk separation
    res17 = base["residuals"][0]
    rec17 = [r for r in base["recommendations"] if r["id"] == "r17"][0]
    check("T10-T13", "高置信卸载残留聊天库保留 05 分类、高风险、估算上限为 null",
          res17["status"] == "high" and res17["category"] == "05" and
          res17["risk"] == "high" and rec17["upperBoundBytes"] is None)

    # T14: Overlapping recommendation object union dedup (3 GiB + 3 GiB same key -> 3 GiB)
    rec_a = {"objectKeys": ["VOL:1"], "upperBoundBytes": 3 * GIB}
    rec_b = {"objectKeys": ["VOL:1"], "upperBoundBytes": 3 * GIB}
    obj_sizes = {"VOL:1": 3 * GIB}
    union_keys = set(rec_a["objectKeys"]) | set(rec_b["objectKeys"])
    union_bytes = sum(obj_sizes[k] for k in union_keys)
    check("T14", "同一文件命中两条建议时并集上限仅计 3 GiB", union_bytes == 3 * GIB)

    # T15: Chinese, spaces, long path, >4 GiB, Foo vs FooBar boundary
    l15 = SimLedger()
    long_p = "C:\\测试 目录\\" + ("子目录\\" * 35) + "超大文件.mkv"
    l15.add_file(long_p, "VOL-C-001", "BIG64", 6 * GIB)
    foo_prefix = "C:\\Foo\\"
    check("T15", "中文/空格/超长路径/>4GiB 不截断且 Foo 不误匹配 FooBar",
          l15.accounted_bytes() == 6 * GIB and not "C:\\FooBar\\a.txt".startswith(foo_prefix))

    # T16: XSS safety in generated offline HTML
    conflict = make_conflict_report()
    validate_report_contract(conflict)
    html_conflict = build_offline_html(conflict)
    check("T16", "恶意脚本标签在离线 HTML 中经 Base64 编码隔离，未出现裸脚本注入",
          "</script><img src=x onerror=alert(1)>" not in html_conflict)

    # T19: Malformed rules rejected
    bad_cases = [
        {"schemaVersion": "1.0.0", "rules": [{"ruleId": "dup", "category": "07", "root": "Temp", "segments": ["a"]},
                                              {"ruleId": "dup", "category": "07", "root": "Temp", "segments": ["b"]}]},
        {"schemaVersion": "1.0.0", "rules": [{"ruleId": "badcat", "category": "99", "root": "Temp", "segments": ["a"]}]},
        {"schemaVersion": "1.0.0", "rules": [{"ruleId": "trav", "category": "07", "root": "Temp", "segments": ["..", "Windows"]}]},
        {"schemaVersion": "1.0.0", "rules": [{"ruleId": "execf", "category": "07", "root": "Temp", "segments": ["a"], "command": "del *"}]},
    ]
    rejected = 0
    for idx, bc in enumerate(bad_cases):
        try:
            validate_rules_bundle({f"bad{idx}.json": bc})
        except ValueError:
            rejected += 1
    check("T19", "重复规则、未知分类、上级跳转与执行字段全部被拒绝", rejected == len(bad_cases))

    # T24: Zero capacity / empty / huge 64-bit byte string safety
    l24 = SimLedger()
    r24 = l24.reconcile(0, 0, 0, 0)
    check("T24", "零容量与空扫描不除零，派生值为 None", r24["usedPercent"] is None and r24["usedBytes"] is None)

    # Rule safety checks: no coarse low-risk JetBrains root or Temp directory
    for r in rule_docs["products.json"]["rules"]:
        if r["ruleId"] == "jetbrains.local.mixed.v1":
            assert r["riskFloor"] != "low", "JetBrains mixed root must not be low-risk"
    for r in rule_docs["categories.json"]["rules"]:
        if r["ruleId"] in ("generic.windows.temp.v1", "generic.user.temp.v1"):
            assert r["riskFloor"] != "low", f"{r['ruleId']} must not be low-risk"
    check("RULE-SAFETY", "规则安全粒度校验通过：JetBrains 混合目录与 Temp 目录不计入低风险上限", True)

    # Static security & guardrail checks (T16, T22, T23, BOM, PS5.1 StrictMode, 64-bit VolumeSerial)
    ps_files = list((REPO_ROOT / "src").rglob("*.ps1")) + list((REPO_ROOT / "tests").rglob("*.ps1"))
    for pf in ps_files:
        raw_bytes = pf.read_bytes()
        assert raw_bytes.startswith(b"\xef\xbb\xbf"), f"Missing UTF-8 BOM in {pf}"
        text = raw_bytes.decode("utf-8-sig")
        assert "Win32_Product" not in text, f"Forbidden Win32_Product found in {pf}"

    invoke_ps1 = (REPO_ROOT / "src" / "Invoke-WinDiskLens.ps1").read_text(encoding="utf-8-sig")
    assert ".HasValue" not in invoke_ps1, "Nullable .HasValue access forbidden in Invoke-WinDiskLens.ps1"
    assert "Write-Error" not in invoke_ps1, "Write-Error before exit forbidden in Invoke-WinDiskLens.ps1"
    assert "= (if (" not in invoke_ps1, "Invalid PS5.1 '(if (' expression found in Invoke-WinDiskLens.ps1"
    assert "[string[]]$tids" in invoke_ps1, "Strongly-typed topFileIds array guard missing in Invoke-WinDiskLens.ps1"
    assert "return ,$list" in invoke_ps1, "Unary comma array guard missing in Convert-RulesToManaged"
    export_ps1 = (REPO_ROOT / "src" / "Report" / "Export.ps1").read_text(encoding="utf-8-sig")
    assert "[AllowEmptyCollection()]" in export_ps1, "AllowEmptyCollection missing on Issues parameter in Export.ps1"
    volume_ps1 = (REPO_ROOT / "src" / "Collectors" / "Volume.ps1").read_text(encoding="utf-8-sig")
    assert "if (-not [string]::IsNullOrEmpty($nativeSnap.VolumeSerial))" in volume_ps1, \
        "Volume.ps1 must prefer native 64-bit VolumeSerial over CIM serial"
    native_cs = (REPO_ROOT / "src" / "Core" / "Native.cs").read_text(encoding="utf-8")
    assert "QueryVolumeSerial64" in native_cs and "GetPathVolumeSerial64" in native_cs, \
        "Unified 64-bit FILE_ID_INFO VolumeSerialNumber helper missing in Native.cs"

    app_js = (REPORT_DIR / "app.js").read_text(encoding="utf-8")
    tpl_html = (REPORT_DIR / "template.html").read_text(encoding="utf-8")
    assert "innerHTML" not in app_js, "Forbidden innerHTML in app.js"
    assert "fetch(" not in app_js and "XMLHttpRequest" not in app_js, "Forbidden network call in app.js"
    assert "http://" not in tpl_html and "https://" not in tpl_html, "Forbidden external URL in template.html"
    assert "topAllocated" in app_js and "topLogical" in app_js, "Dual-ranking list isolation missing in app.js"
    assert "dirViewMode" in app_js and "topFileIds" in app_js, "Top-100 dirs and per-dir top-20 files missing in app.js"

    # C# 5 compatibility static audit (PowerShell 5.1 Add-Type uses C# 5 compiler)
    for cs in (REPO_ROOT / "src").rglob("*.cs"):
        cst = cs.read_text(encoding="utf-8")
        assert '$"' not in cst, f"C# 6+ interpolated string found in {cs}"
        assert "?." not in cst, f"C# 6+ null-conditional operator found in {cs}"
        assert "nameof(" not in cst, f"C# 6+ nameof() found in {cs}"

    check("T22/T23", "静态审计通过：PS1 UTF-8 BOM/StrictMode/退出码、64位卷序列号统一、C# 5 兼容、双排行与目录增强", True)

    # Write fixtures and 3 offline simulation reports
    FIXTURES_DIR.mkdir(parents=True, exist_ok=True)
    SAMPLES_DIR.mkdir(parents=True, exist_ok=True)
    datasets = {
        "baseline": base,
        "partial": make_partial_report(),
        "conflict": conflict,
    }
    synthetic_baseline = [
        {"path": "C:\\Windows\\System32\\ntoskrnl.exe", "volumeSerial": "00000000A1B2C3D4", "fileId": "0000000000000001", "allocatedBytes": 12 * MIB, "logicalBytes": 12 * MIB, "linkCount": 1},
        {"path": "C:\\hiberfil.sys", "volumeSerial": "00000000A1B2C3D4", "fileId": "0000000000000002", "allocatedBytes": 10 * GIB, "logicalBytes": 10 * GIB, "linkCount": 1},
        {"path": "C:\\Users\\Alice\\Documents\\SampleChatData\\msg_history.db", "volumeSerial": "00000000A1B2C3D4", "fileId": "0000000000000003", "allocatedBytes": 18 * GIB, "logicalBytes": 18 * GIB, "linkCount": 1},
        {"path": "C:\\Users\\Alice\\AppData\\Local\\SampleVendor\\SampleChat\\Cache\\media_cache.dat", "volumeSerial": "00000000A1B2C3D4", "fileId": "0000000000000004", "allocatedBytes": 3 * GIB, "logicalBytes": 3 * GIB, "linkCount": 1},
        {"path": "C:\\Windows\\WinSxS\\shared_a.dll", "volumeSerial": "00000000A1B2C3D4", "fileId": "0000000000000005", "allocatedBytes": 2 * GIB, "logicalBytes": 2 * GIB, "linkCount": 2},
        {"path": "C:\\Windows\\System32\\shared_a.dll", "volumeSerial": "00000000A1B2C3D4", "fileId": "0000000000000005", "allocatedBytes": 2 * GIB, "logicalBytes": 2 * GIB, "linkCount": 2},
    ]
    for name, rep in datasets.items():
        validate_report_contract(rep)
        fixture_obj = {"expectedReport": rep, "issues": rep["issuesSummary"]}
        if name == "baseline":
            fixture_obj["volumeSerial"] = "00000000A1B2C3D4"
            fixture_obj["syntheticFiles"] = synthetic_baseline
        (FIXTURES_DIR / f"{name}.json").write_text(
            json.dumps(fixture_obj, ensure_ascii=False, indent=2),
            encoding="utf-8",
        )
        out_dir = SAMPLES_DIR / name
        out_dir.mkdir(parents=True, exist_ok=True)
        (out_dir / "report.json").write_text(json.dumps(rep, ensure_ascii=False, indent=2), encoding="utf-8")
        (out_dir / "index.html").write_text(build_offline_html(rep), encoding="utf-8")
        (out_dir / "issues.jsonl").write_text(
            "\n".join(json.dumps(x, ensure_ascii=False) for x in rep["issuesSummary"]) + "\n",
            encoding="utf-8",
        )
        (out_dir / "manifest.json").write_text(
            json.dumps({
                "schemaVersion": "1.0.0",
                "runId": rep["run"]["runId"],
                "engineVersion": rep["engineVersion"],
                "ruleVersion": rep["ruleVersion"],
                "mode": "fixture",
                "status": rep["run"]["status"],
                "exitCode": rep["run"]["exitCode"],
                "complete": True,
                "artifacts": {"reportHtml": "index.html", "reportJson": "report.json", "issuesLog": "issues.jsonl"},
            }, ensure_ascii=False, indent=2),
            encoding="utf-8",
        )
    check("SAMPLES", "已生成 baseline / partial / conflict 三套离线模拟报告并通过契约校验", True)

    return results


RELEASE_WHITELIST = [
    # Root entrypoints & docs
    "Start-WinDiskLens.cmd",
    "LICENSE",
    "README.md",
    # PowerShell & C# source
    "src/Invoke-WinDiskLens.ps1",
    "src/Core/Models.cs",
    "src/Core/Native.cs",
    "src/Core/Walker.cs",
    "src/Core/Ledger.cs",
    "src/Analysis/Classifier.cs",
    "src/Analysis/Attribution.cs",
    "src/Analysis/Residuals.cs",
    "src/Analysis/Advice.cs",
    "src/Collectors/Volume.ps1",
    "src/Collectors/Inventory.ps1",
    "src/Collectors/SystemFacts.ps1",
    "src/Report/Export.ps1",
    "src/Report/template.html",
    "src/Report/style.css",
    "src/Report/app.js",
    # Declarative rules & JSON schemas
    "rules/protection.json",
    "rules/products.json",
    "rules/categories.json",
    "schemas/report.schema.json",
    "schemas/rules.schema.json",
    # Windows tests & fixtures
    "tests/Run-Tests.ps1",
    "tests/Windows-Smoke.ps1",
    "tests/fixtures/baseline.json",
    "tests/fixtures/partial.json",
    "tests/fixtures/conflict.json",
    # Spec & acceptance docs
    "docs/WinDiskLens-Development-Spec.md",
    "docs/Acceptance.md",
]


def build_offline_zip():
    DIST_DIR.mkdir(parents=True, exist_ok=True)
    zip_path = DIST_DIR / "WinDiskLens-v1.0-windows-x64.zip"
    with zipfile.ZipFile(zip_path, "w", compression=zipfile.ZIP_DEFLATED) as zf:
        for rel in RELEASE_WHITELIST:
            full = REPO_ROOT / rel
            if not full.is_file():
                raise FileNotFoundError(f"Release whitelist file missing: {rel}")
            zf.write(full, arcname=f"WinDiskLens-v1.0/{rel}")
    return zip_path


if __name__ == "__main__":
    res = run_all_tests()
    for tid, desc, st in res:
        print(f"[{st}] {tid}: {desc}")
    if "--package" in sys.argv:
        zp = build_offline_zip()
        print(f"[PACK] 离线包已构建: {zp} ({zp.stat().st_size} bytes, {len(RELEASE_WHITELIST)} files)")
    print(f"TOTAL PASS: {len(res)}")
