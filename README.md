# WinDiskLens v1.0

面向 **Windows 10（基线 22H2 x64 / 本地 NTFS 卷；设计兼容 Windows 11 x64，尚未在 Win10 / Win11 实机验证）** 的 C 盘**只读**空间分析工具。帮助你从“C 盘已用 97%”追到具体目录、应用、系统占用与疑似卸载残留，生成离线可浏览的中文报告，所有清理或迁移均由你在工具外通过正规入口自行决定。

## 核心原则

- **严格只读**：默认仅扫描元数据，**不读取任何用户文件正文**，禁止删除、迁移、清空回收站、卸载、改注册表/服务、关休眠、联网或触发 OneDrive 云文件召回。
- **零污染输出**：默认输出至 `D:\WinDiskLens\Runs\<时间戳>-<随机后缀>\`，拒绝静默写回 C 盘、UNC 网络共享、映射网络驱动器或指向 C 盘的目录联接。
- **三套账严格守恒**：按 64 位 `FILE_ID_INFO.VolumeSerialNumber + FileId` 对硬链接去重，多路径共享文件只记入一次“共享对象”虚拟节点；**目录树（独占+共享）**、**12 主分类**、**应用归属**三套视图各自合计均等于 `accountedBytes`，互不叠加。
- **离线自包含报告**：单文件 `index.html` 断网双击可读，零远程字体/CDN/网络请求，采用 macOS Light 风格原生存储条与结构化表格（负差或 `?nochart=1` 时自动降级）。

## 快速运行（Windows 10 / 11）

1. 将离线包解压到非 C 盘可写目录（推荐 D 盘，如 `D:\Tools\WinDiskLens`）。
2. 双击 `Start-WinDiskLens.cmd`，核对扫描范围、权限、输出目录与隐私提示后输入 `Y` 开始。
3. 或通过 64 位 Windows PowerShell 5.1 命令行启动：

```powershell
# 正式扫描 C:\，输出到 D:\WinDiskLens（不自动打开浏览器）
.\src\Invoke-WinDiskLens.ps1 -OutputRoot 'D:\WinDiskLens' -NoOpen

# 运行隔离的模拟数据（禁止访问真实磁盘与软件清单）
.\src\Invoke-WinDiskLens.ps1 -Fixture '.\tests\fixtures\baseline.json' -OutputRoot '.\out' -NoOpen

# Windows 自动化回归测试
.\tests\Run-Tests.ps1

# Windows 隔离目录原生 API 冒烟测试（显式传入空测试目录）
.\tests\Windows-Smoke.ps1 -IsolatedTestDir 'D:\WinDiskLensSmoke' -OutputRoot 'D:\WinDiskLensSmokeOut'
```

> 注：报告中的 Windows 设置手动清理路径文案以 Windows 10 为基线，在 Windows 11 上个别子菜单名称略有差异，不影响扫描与统计口径；Windows 10 / 11 实机运行结果将在目标机器验收后回填至 `docs/Acceptance.md`。

## 离线演示报告预览（源码仓库）

在源码仓库中可直接用浏览器断网双击打开以下三套模拟报告预览完整交互界面（总览分段存储条、目录树 / 前 100 大目录、应用聚合、系统旁证、疑似残留、双排行大文件与分层建议）：

- `samples/baseline/index.html`（完整基线场景）
- `samples/partial/index.html`（普通用户受限 + 负差降级场景）
- `samples/conflict/index.html`（跨产品冲突 + XSS 注入隔离场景）

## 目录结构（源码仓库 vs 离线发行包）

```text
disk-lens-win/
├── Start-WinDiskLens.cmd          # [发行包] Windows 双击启动器（含范围/权限/隐私确认）
├── LICENSE                        # [发行包] MIT 许可证
├── README.md                      # [发行包] 使用说明
├── src/                           # [发行包] 主入口、C# 5 内核、分析引擎、采集器与离线报告模板
├── rules/                         # [发行包] 声明式 JSON 规则（protection/products/categories）
├── schemas/                       # [发行包] 报告与规则 JSON Schema 契约
├── tests/
│   ├── Run-Tests.ps1              # [发行包] Windows 自动化回归测试
│   ├── Windows-Smoke.ps1          # [发行包] Windows 隔离目录原生 API 冒烟测试
│   ├── fixtures/                  # [发行包] 模拟输入与基准样例
│   └── verify_spec.py             # [仅源码仓库] 跨平台契约校验与白名单离线打包脚本
├── docs/
│   ├── WinDiskLens-Development-Spec.md  # [发行包] 开发规格
│   └── Acceptance.md                    # [发行包] 验收记录
├── samples/                       # [仅源码仓库] 三套离线演示报告（由 verify_spec.py 生成）
├── AGENTS.md                      # [仅源码仓库] 工程与 AI 协作硬红线
└── DESIGN.md                      # [仅源码仓库] 离线报告视觉与交互规范
```

## 权限差异与数据含义

- **普通用户**：可正常运行，但无法访问 `System Volume Information` 及其他用户配置目录，报告会如实标记为 `partial`（退出码 `2`），仍具备完整参考价值。
- **管理员权限**：可获得更完整的本机目录与 Appx/进程覆盖范围，仍遵循只读原则，不主动更改权限或执行系统修改命令。
- **关键口径**：
  - `usedBytes = capacityBytes - freeBytes`（始终以结束时整卷同口径读数为准，不用当前用户配额可用量计算整卷已用量）。
  - `differenceBytes = usedBytes - accountedBytes`（有符号；正差可能来自受限目录、卷元数据、还原点或扫描期变化；负差会保留负号、标记 `partial` 并禁用占比图）。
  - 单位采用二进制标准：`1 MiB = 1,048,576 字节`，`1 GiB = 1,073,741,824 字节`，悬停报告中任意容量数值可查看原始字节。

## 退出码说明

| 退出码 | 状态 | 含义 |
|---:|---|---|
| `0` | `completed` | 计划阶段全部完成（允许存在未解释的正向卷差额，按规范如实披露） |
| `2` | `partial` | 部分目录拒绝访问、采集器降级、触发预算截断、卷配额异常或出现负差 |
| `3` | `cancelled` | 用户主动取消，已尽力输出部分结果并禁用全盘清理收益合计 |
| `4` | `preflightFailed` | 平台/文件系统不支持、规则校验失败、输出卷无效或策略受限 |
| `5` | `failed` | 扫描期间卷序列号变化、完整性断言失败或报告无法发布 |

## 常见错误排查

- **提示“正式扫描禁止输出到被扫描卷 (C:)”**：请指定 D 盘或其他非 C 盘本地可写目录（剩余空间需 ≥ 256 MiB）。
- **提示“无法加载 C# 扫描内核”**：可能受企业 AppLocker/WDAC 策略限制；工具会明确停止，**请勿**关闭系统安全防护。
- **无法自动复制路径**：部分离线浏览器限制 `file://` 下的剪贴板接口，点击“复制路径”会自动弹出可手动选中的输入框。

## 隐私说明

- 报告全程离线保存在你指定的本地输出目录，不上传、不遥测、不联网。
- 报告中的文件路径、用户名和已安装软件清单可能包含个人隐私，**切勿**将包含真实个人数据的报告（如 `Runs/`）提交到公开仓库或随意转发。

## 开发、校验与离线打包（仅源码仓库）

```bash
# 运行全部跨平台契约、规则安全与静态审计
python3 tests/verify_spec.py

# 运行全部校验并按显式白名单构建 Windows 离线发行包 -> dist/WinDiskLens-v1.0-windows-x64.zip
python3 tests/verify_spec.py --package
```
