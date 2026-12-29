# AGENTS.md — WinDiskLens 工程与协作约束

本文件定义 `disk-lens-win`（WinDiskLens v1.0+）的强制工程红线。任何 AI Agent 或开发者修改源码、规则、Schema、测试或报告模板前，必须先遵循本文件及 `DESIGN.md`。

## 1. 产品与安全红线（不可突破）

- **严格只读**：P0 默认仅读取元数据；**禁止**读取用户文件正文、删除、迁移、清空回收站、卸载软件、修改注册表/服务/任务/休眠配置、联网上传或触发 OneDrive/云占位符召回。
- **零污染输出**：正式扫描禁止写回被扫描卷（C 盘）、UNC 网络路径、映射网络驱动器或指向被扫描卷的重解析点/目录联接；写入期间必须维持输出卷 ≥ 256 MiB 剩余空间且总输出 ≤ 256 MiB。
- **禁止 `Win32_Product`**：所有 `.ps1`（含注释）严禁出现 `Win32_Product`（防止触发 MSI 一致性检查与修复副作用）。
- **规则安全粒度**：规则文件（`rules/*.json`）严格声明式，禁止任何可执行键（`command`/`script`/`exec`/`eval`/`powershell`/`shell`/`url`）；禁止将混合数据目录（如整个 `LocalAppData\JetBrains`）或通用 `Temp` 目录标为 `low` 风险并计入低风险可释放上限。
- **隐私防呆**：真实扫描产物（`Runs/`）禁止提交到 Git 仓库。

## 2. 运行时与语言兼容红线

- **目标基线**：Windows 10 22H2 x64（兼容 Windows 11 x64），Windows PowerShell 5.1 + `.NET Framework 4.x`（`Add-Type` C# 5 编译器）。
- **C# 5 兼容**：`src/**/*.cs` 严禁使用 C# 6+ 语法（字符串插值 `$"..."`、空条件 `?.`、`nameof()`）。
- **PowerShell 5.1 编码与严格模式**：
  - 所有 `src/**/*.ps1` 和 `tests/**/*.ps1` 必须保存为 **UTF-8 with BOM (`\xef\xbb\xbf`)**。
  - `Set-StrictMode -Version Latest` 下，访问 JSON 可选属性必须经由 `Get-OptionalProp`，严禁直接访问可空长整型的 `.HasValue`/`.Value`。
  - 表达式内条件必须使用子表达式 `$(if ...)`，禁止 `(if ...)`。
  - 预期退出码（`4`/`5`）前严禁调用 `Write-Error`（防止 `$ErrorActionPreference = 'Stop'` 提前截断退出码），统一使用 `Write-FatalAndExit`。
  - 返回泛型 `List<T>` 时必须使用一元逗号 `return ,$list` 防止管道展开；向函数传参或导出 JSON 数组时使用 `.ToArray()` 或强类型 `[string[]]`，防止单元素数组被拆包成标量字符串。
  - 必填数组参数允许空集合时必须加 `[AllowEmptyCollection()]`。

## 3. 核心数据契约与账本不变量

- **卷序列号统一**：扫描根目录、文件元数据与输出目录校验全部统一使用 64 位 `FILE_ID_INFO.VolumeSerialNumber`（16 位十六进制，原生探针优先于 CIM 32 位卷号）。
- **三套账严格守恒**：按 `volumeSerial:fileId` 对硬链接去重，多路径共享文件只计入虚拟“共享对象”节点一次；`sum(categories.allocatedBytes) == reconciliation.accountedBytes == sum(applications.totalBytes)`。
- **有符号差额**：`usedBytes = capacityBytes - freeBytes`（仅基于整卷总空闲，不混用用户配额可用量）；`differenceBytes = usedBytes - accountedBytes` 保留负号，负差时禁用占比图并标记 `partial`。
- **字节大整数**：所有 `*Bytes` JSON 字段必须以十进制字符串或 `null` 表达，前端统一使用 `BigInt` 解析与排序。

## 4. 离线报告前端约束（详见 `DESIGN.md`）

- 100% 离线单文件 HTML，零外链、零 CDN、零 `fetch`/`XMLHttpRequest`。
- 严禁使用 `innerHTML`；载荷采用 Base64 UTF-8 JSON 嵌入并配合严格 CSP。
- 修改 UI 前先阅读 `DESIGN.md`，保持 macOS Light（白苹果）风格与双排行独立、搜索局部刷新不失焦等交互要求。

## 5. 验证与 Git 协作规范

- **改动后必跑校验**：每次修改代码、规则、Schema 或报告模板后，运行 `python3 tests/verify_spec.py --package` 确认现有全部自动化校验通过并验证 PS1 UTF-8 BOM。
- **三层验证诚实原则**：明确区分 `实测通过` / `静态与模拟通过` / `待 Windows 实机验证`；未在 Windows 10/11 实机执行的项目严禁宣称通过。
- **Git 纪律**：未经用户明确确认，严禁执行 `git commit`、`git push`、`git reset --hard` 或修改分支历史；提交前同步检查 `README.md` 与 `docs/Acceptance.md`。
- **精简注释**：只保留解释强约束、不变量与非显而易见规避逻辑的高信噪比注释。

## 6. 变更范围控制

- 仅处理用户明确要求的任务，避免无关重构和扩大功能范围。
- 禁止直接修改 `samples/` 和 `tests/fixtures/` 下的生成文件，应修改生成逻辑后重新生成。
- 未经用户明确要求，不引入新的运行时依赖、技术框架或构建工具。
