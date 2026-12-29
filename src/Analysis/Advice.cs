using System;
using System.Collections.Generic;
using System.Linq;
using WinDiskLens.Core;

namespace WinDiskLens.Analysis
{
    public sealed class RecommendationItem
    {
        public string Id { get; set; }
        public string Title { get; set; }
        public string ScopeRef { get; set; }
        public string DirectoryId { get; set; }
        public string ProductKey { get; set; }
        public RiskLevel Risk { get; set; }
        public long CandidateBytes { get; set; }
        public long? UpperBoundBytes { get; set; }
        public List<string> Evidence { get; set; }
        public string Impact { get; set; }
        public string Uncertainty { get; set; }
        public string ManualStep { get; set; }
        public List<string> ObjectKeys { get; set; }

        public RecommendationItem()
        {
            Evidence = new List<string>();
            ObjectKeys = new List<string>();
        }
    }

    public sealed class RecommendationSummary
    {
        public bool UnionDedupAvailable { get; set; }
        public long? LowRiskUpperBoundBytes { get; set; }
        public long? AllEstimableUpperBoundBytes { get; set; }
        public string DisabledReason { get; set; }
    }

    public static class AdviceEngine
    {
        private sealed class BucketAcc
        {
            public string Key;
            public string Title;
            public string ScopeRef;
            public string ProductKey;
            public RiskLevel Risk;
            public bool Estimable;
            public long CandidateBytes;
            public long UpperBoundBytes;
            public HashSet<string> Evidence = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            public List<string> ObjectKeys = new List<string>();
            public string Impact;
            public string Uncertainty;
            public string ManualStep;
        }

        public static List<RecommendationItem> GenerateFromLedger(SpaceLedger ledger)
        {
            Dictionary<string, BucketAcc> buckets = new Dictionary<string, BucketAcc>(StringComparer.OrdinalIgnoreCase);

            foreach (LedgerObject obj in ledger.Objects)
            {
                if (obj.AllocatedBytes <= 0)
                {
                    continue;
                }

                string bucketKey = null;
                string title = null;
                string scopeRef = obj.PrimaryDirectoryPath;
                RiskLevel risk = obj.Risk;
                bool estimable = false;
                string impact = string.Empty;
                string uncertainty = "实际释放量需人工处理后复扫确认";
                string manualStep = string.Empty;

                if (obj.CategoryCode == "07" && !obj.IsShared && obj.Risk == RiskLevel.Low && obj.Tags.Contains("regenerable"))
                {
                    string pk = string.IsNullOrEmpty(obj.ProductKey) ? "generic" : obj.ProductKey;
                    string pname = string.IsNullOrEmpty(obj.ProductName) ? pk : obj.ProductName;
                    bucketKey = "low_cache:" + pk;
                    title = "检查 " + pname + " 可再生缓存";
                    risk = RiskLevel.Low;
                    estimable = true;
                    impact = "离线缓存或本地索引需重新加载或重建";
                    uncertainty = "应用后续运行会重新生成缓存，实际释放量可能低于上限";
                    manualStep = "优先在 " + pname + " 应用内存储/缓存管理界面手动清理";
                }
                else if (obj.CategoryCode == "08" && !obj.IsShared && obj.Risk == RiskLevel.Low && obj.Tags.Contains("regenerable"))
                {
                    bucketKey = "low_temp";
                    title = "检查系统与当前用户临时文件";
                    scopeRef = @"C:\Windows\Temp 及用户 AppData\Local\Temp";
                    risk = RiskLevel.Low;
                    estimable = true;
                    impact = "正在进行的安装或解压任务可能临时依赖部分文件";
                    uncertainty = "被当前进程占用的临时文件无法立即删除";
                    manualStep = "Windows 设置 -> 系统 -> 存储 -> 临时文件";
                }
                else if (obj.CategoryCode == "11" && !obj.IsShared)
                {
                    bucketKey = "med_recycle";
                    title = "核查当前卷回收站条目";
                    scopeRef = @"C:\$Recycle.Bin";
                    risk = RiskLevel.Medium;
                    estimable = false;
                    impact = "清空后将彻底失去原位置一键恢复入口";
                    uncertainty = "需人工确认回收站中无误删的重要文档";
                    manualStep = "打开桌面回收站逐项核对后再决定是否清空";
                }
                else if (obj.CategoryCode == "09" && !obj.IsShared)
                {
                    bucketKey = "med_logs";
                    title = "核查系统与应用日志及崩溃转储";
                    scopeRef = "日志与错误报告目录";
                    risk = RiskLevel.Medium;
                    estimable = false;
                    impact = "清理后将丢失历史排障与崩溃分析记录";
                    uncertainty = "若近期存在系统或软件故障，建议先保留日志";
                    manualStep = "确认无需排障后，通过 Windows 存储设置或应用日志设置清理";
                }
                else if (obj.CategoryCode == "05")
                {
                    string pk = string.IsNullOrEmpty(obj.ProductKey) ? "generic_appdata" : obj.ProductKey;
                    string pname = string.IsNullOrEmpty(obj.ProductName) ? "应用数据" : obj.ProductName;
                    bucketKey = "high_data:" + pk;
                    title = "核查 " + pname + " 业务与个人数据（高价值）";
                    risk = RiskLevel.High;
                    estimable = false;
                    impact = "直接删除或手工拖拽目录可能导致聊天记录、账户配置或数据库损坏丢失";
                    uncertainty = "仅应由用户判断数据留存价值，严禁直接删除目录";
                    if (string.Equals(pk, "tencent.wechat", StringComparison.OrdinalIgnoreCase))
                    {
                        manualStep = "在微信 -> 设置 -> 文件管理 中更改存储路径迁移至 D 盘（切勿直接手工移动目录）";
                    }
                    else
                    {
                        manualStep = "先完成备份，再通过 " + pname + " 内置存储管理或路径迁移功能处理";
                    }
                }
                else if (obj.CategoryCode == "03")
                {
                    bucketKey = "high_backup";
                    title = "核查旧系统备份与恢复文件 (Windows.old)";
                    scopeRef = @"C:\Windows.old";
                    risk = RiskLevel.High;
                    estimable = false;
                    impact = "清理后将无法回退至升级前的旧版 Windows";
                    uncertainty = "仅在确认当前系统稳定运行且无需回退时处理";
                    manualStep = "Windows 设置 -> 系统 -> 存储 -> 临时文件 -> 以前的 Windows 安装";
                }
                else if (obj.CategoryCode == "01" || obj.CategoryCode == "02")
                {
                    bucketKey = "protected_sys:" + obj.CategoryCode;
                    title = obj.CategoryCode == "02" ? "系统特殊文件说明 (hiberfil / pagefile / swapfile)" : "操作系统核心与组件存储说明 (WinSxS / System32)";
                    scopeRef = obj.CategoryCode == "02" ? @"C:\ 根目录系统特殊文件" : @"C:\Windows";
                    risk = RiskLevel.Protected;
                    estimable = false;
                    impact = "严禁直接删除系统目录或强制关闭分页/休眠，否则可能导致系统不稳定或无法启动";
                    uncertainty = "WinSxS 含大量硬链接，仅能通过 Windows 正规更新清理评估";
                    manualStep = "Windows 设置 -> 系统 -> 存储 -> 临时文件 / Windows 更新清理";
                }
                else
                {
                    continue;
                }

                BucketAcc acc;
                if (!buckets.TryGetValue(bucketKey, out acc))
                {
                    acc = new BucketAcc
                    {
                        Key = bucketKey,
                        Title = title,
                        ScopeRef = scopeRef,
                        ProductKey = obj.ProductKey,
                        Risk = risk,
                        Estimable = estimable,
                        Impact = impact,
                        Uncertainty = uncertainty,
                        ManualStep = manualStep
                    };
                    buckets[bucketKey] = acc;
                }

                acc.CandidateBytes = checked(acc.CandidateBytes + obj.AllocatedBytes);
                if (estimable && !obj.IsShared && !obj.Tags.Contains("protected") && !obj.Tags.Contains("userContent"))
                {
                    acc.UpperBoundBytes = checked(acc.UpperBoundBytes + obj.AllocatedBytes);
                }
                else
                {
                    acc.Estimable = false;
                }

                acc.ObjectKeys.Add(obj.ObjectKey);
                for (int i = 0; i < obj.EvidenceIds.Count; i++)
                {
                    acc.Evidence.Add(obj.EvidenceIds[i]);
                }
            }

            List<RecommendationItem> items = new List<RecommendationItem>();
            int seq = 1;
            foreach (BucketAcc acc in buckets.Values)
            {
                RecommendationItem item = new RecommendationItem
                {
                    Id = "r" + (seq++).ToString(),
                    Title = acc.Title,
                    ScopeRef = acc.ScopeRef,
                    DirectoryId = null,
                    ProductKey = acc.ProductKey,
                    Risk = acc.Risk,
                    CandidateBytes = acc.CandidateBytes,
                    UpperBoundBytes = acc.Estimable ? (long?)acc.UpperBoundBytes : null,
                    Impact = acc.Impact,
                    Uncertainty = acc.Uncertainty,
                    ManualStep = acc.ManualStep
                };
                foreach (string ev in acc.Evidence)
                {
                    item.Evidence.Add(ev);
                }
                for (int i = 0; i < acc.ObjectKeys.Count; i++)
                {
                    item.ObjectKeys.Add(acc.ObjectKeys[i]);
                }
                items.Add(item);
            }

            return SortRecommendations(items);
        }

        public static RecommendationSummary ComputeUnionSummary(
            List<RecommendationItem> items,
            SpaceLedger ledger,
            bool scanCompleted)
        {
            RecommendationSummary summary = new RecommendationSummary();
            if (!scanCompleted)
            {
                summary.UnionDedupAvailable = false;
                summary.DisabledReason = "扫描未完成（已取消或达到预算上限），已禁用全盘清理收益合计";
                return summary;
            }

            Dictionary<string, LedgerObject> byKey = new Dictionary<string, LedgerObject>(StringComparer.OrdinalIgnoreCase);
            foreach (LedgerObject obj in ledger.Objects)
            {
                byKey[obj.ObjectKey] = obj;
            }

            HashSet<string> lowKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            HashSet<string> allKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            bool allHaveKeys = true;

            for (int i = 0; i < items.Count; i++)
            {
                RecommendationItem rec = items[i];
                if (!rec.UpperBoundBytes.HasValue)
                {
                    continue;
                }
                if (rec.ObjectKeys == null || rec.ObjectKeys.Count == 0)
                {
                    allHaveKeys = false;
                    break;
                }
                for (int k = 0; k < rec.ObjectKeys.Count; k++)
                {
                    string ok = rec.ObjectKeys[k];
                    allKeys.Add(ok);
                    if (rec.Risk == RiskLevel.Low)
                    {
                        lowKeys.Add(ok);
                    }
                }
            }

            if (!allHaveKeys)
            {
                summary.UnionDedupAvailable = false;
                summary.DisabledReason = "部分建议缺少对象去重集合，已隐藏跨建议合计以防重复叠加";
                return summary;
            }

            long lowSum = 0;
            foreach (string k in lowKeys)
            {
                LedgerObject obj;
                if (byKey.TryGetValue(k, out obj) && !obj.IsShared && !obj.Tags.Contains("protected") && !obj.Tags.Contains("userContent"))
                {
                    lowSum = checked(lowSum + obj.AllocatedBytes);
                }
            }

            long allSum = 0;
            foreach (string k in allKeys)
            {
                LedgerObject obj;
                if (byKey.TryGetValue(k, out obj) && !obj.IsShared && !obj.Tags.Contains("protected") && !obj.Tags.Contains("userContent"))
                {
                    allSum = checked(allSum + obj.AllocatedBytes);
                }
            }

            summary.UnionDedupAvailable = true;
            summary.LowRiskUpperBoundBytes = lowSum;
            summary.AllEstimableUpperBoundBytes = allSum;
            return summary;
        }

        public static List<RecommendationItem> SortRecommendations(List<RecommendationItem> items)
        {
            return items
                .OrderBy(r => (int)r.Risk)
                .ThenByDescending(r => r.UpperBoundBytes.HasValue ? 1 : 0)
                .ThenByDescending(r => r.UpperBoundBytes ?? r.CandidateBytes)
                .ThenBy(r => r.Id, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
    }
}
