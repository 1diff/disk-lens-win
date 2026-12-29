# WinDiskLens v1.0 验收记录 (`docs/Acceptance.md`)

**当前交付状态**：**候选交付（Candidate Delivery）** — 已在 macOS 环境完成 M0–M4 全部源码、规则、Schema、三套离线模拟报告、静态安全审计与跨平台确定性断言；**尚未在 Windows 10 22H2 实机执行 PowerShell 5.1 编译与 Win32 原生 API 实测**，故严格不宣称已完成 Windows 10 实机验收。

## 1. 运行环境与架构决策记录

| 项目 | 记录 |
|---|---|
| 开发与模拟验证环境 | macOS (`Python 3.13.18`；并在隔离副本通过便携版 PowerShell 7.7.1 + 无头 Chrome 159 完成内核编译、模拟流程与双分辨率渲染实测) |
| 目标运行基线 | Windows 10 22H2 x64（设计兼容 Windows 11 x64，本地 NTFS 卷），Windows PowerShell 5.1 + C# 5 (`Add-Type`) |
| 离线图表方案决定（规格 4.1） | 仓库离线环境下不引入外部未审分发包，采用**原生无依赖网页图形（macOS Light 分段存储条 + 悬停原始字节提示 + `nochart=1` 降级开关）**，零外部网络请求、零第三方许可证冲突 |
| UI 视觉风格变更决策 | 原开发规格初稿曾描述偏黑白配色；经用户明确确认，已统一升级为 **`DESIGN.md` 定义的 macOS Light（白苹果，System Settings → Storage 风格：浅灰画布 + 纯白卡片 + Apple Blue `#007AFF` + 12 色存储条）**，后续迭代以 `DESIGN.md` 为准 |
| 交付边界 | P0 只读分析与离线报告；所有 P1/P2 能力默认关闭且未包含任何自动清理/迁移/联网代码 |

## 1.5 macOS 便携运行时实测记录（非 Windows 原生）

在隔离副本上使用便携版 PowerShell 7.7.1 + C# 5 语言模式 + 无头 Chrome 159 完成了跨平台运行时验证（结果不能替代 Windows 10/11 原生 NTFS 实测）：

- **C# 5 编译与 PowerShell 回归**：`Run-Tests.ps1` 6 项及扩展 20 项覆盖卷号优先、配额、硬链接、跨卷跳过、冲突撤账、稀疏文件、负差、应用聚合、版本与残留反证全部通过；集合传参修复（`return ,$list` / `.ToArray()`）已合入主仓库。
- **离线报告双分辨率实测**：三套样例（`baseline` / `partial` / `conflict`）× `1366×768` / `1920×1080` × 正常与 `?nochart=1` 共 12 组全部通过，零外链请求、零 XSS 注入；已修复大文件搜索框连续输入失焦问题（改为 `tbody` 局部刷新）。
- **内存合成性能基准**：10 万条内存合成记录约 `194 ms`；100 万条目标在约 `471,506` 条时触发内存预算安全截断并返回 `partial`（约 `1,240 ms`）；取消响应约 `101 ms`。注：仅反映内存枚举与记账，**不代表真实 NTFS 磁盘扫描速度**。

## 2. 自动化与跨平台验证结果（`python3 tests/verify_spec.py --package`）

| 用例编号 | 验证范围 | 状态 | 说明 |
|---|---|---|---|
| M0-RULES | `rules/{protection,products,categories}.json` Schema 与安全校验 | **模拟通过** | 严格对照 `schemas/rules.schema.json` 校验顶层与规则键白名单、唯一 `ruleId`、12 分类与根路径白名单、禁止 `..`/通配符/执行字段 |
| RULE-SAFETY | 规则安全粒度校验 | **模拟通过** | 确认 JetBrains 混合目录已拆分为 `Toolbox\cache` 专用低风险缓存与混合中风险目录，Temp 目录降为中风险不计入低风险上限 |
| T01 | 第 3.3 节基线对账（256-8=248，已测 244，正差 4，96.88%） | **模拟通过** | 字节级断言、卷快照一致性（`capacity - free == usedBytes`）与三套账守恒断言通过 |
| T02 | 负差场景（已用 100，已测 103 → 差额 -3） | **模拟通过** | 保留负号、`negativeDifference=true`、前端禁用占比图；`partial` 示例快照/使用率/错误数完全自洽 |
| T03 | 卷总空闲 20 vs 当前用户可用 5 | **模拟通过** | 整卷已用量仅基于总空闲计算（80 GiB），与用户可用量分离展示 |
| T04 | 硬链接双路径去重（各 4 GiB，同 `volumeSerial+fileId`） | **模拟通过** | 根目录独占 0、虚拟共享节点 4 GiB、总已测 4 GiB；多路径硬链接全路径参与冲突检查 |
| T05 | 同大小不同 `fileId` 文件 | **模拟通过** | 计为 8 GiB，不读正文、不标称重复 |
| T06 | 稀疏文件（逻辑 100 GiB / 分配 3 GiB）+ 0 字节 + 未知 | **模拟通过** | 主账 +3 GiB、逻辑 100 GiB、0 与未知严格区分 |
| T07 / T08 | 跨卷对象、云占位符、拒绝访问 | **模拟通过** | 安全跳过并记录 `issues`，继续计量其余文件 |
| T09 | 示例聊天应用 1+32+4+1=38 GiB | **模拟通过** | 应用聚合与 12 类/目录账本严格守恒 |
| T10–T13 | 便携软件、反证优先、高置信残留聊天库（`category=05`, `risk=high`, `upperBoundBytes=null`） | **模拟通过** | 残留置信与风险完全解耦；无安装文件时保守标 `unknown`/`insufficient`，并补齐服务/启动项/计划任务/卸载事件采集 |
| T14 | 重叠建议对象并集去重（3 GiB + 3 GiB → 3 GiB） | **模拟通过** | 按 `objectKeys` 求并集，不重复叠加 |
| T15 | 中文/空格/超长路径/>4 GiB/`Foo` vs `FooBar` 边界 | **模拟通过** | 64 位字节不截断，分隔符边界精确匹配 |
| T16 | 产品名与路径含 `</script><img onerror=...>` | **模拟通过** | Base64 UTF-8 嵌入 + `textContent` 渲染 + 严格 CSP，无裸脚本注入 |
| T19 | 重复规则、未知分类、`..` 跳转、执行字段注入 | **模拟通过** | 4 类非法规则全部在预检阶段被拒绝 |
| T22 / T23 | 静态审计：UTF-8 BOM、StrictMode/可空类型安全、退出码、64 位 `FILE_ID_INFO` 卷序列号统一、C# 5 兼容、双排行独立与目录增强、禁 `Win32_Product`、零 `innerHTML`/外链 | **静态+模拟通过** | 覆盖全部 Review 阻断项与输出目录防护（拒网络映射盘、64 位卷比对、`Runs` 重解析点检查、256 MiB 空间与输出预算） |
| T24 | 零容量、空扫描、大整数字符串 | **模拟通过** | 不除零，派生值为 `null`，前端 `BigInt` 排序无精度损失 |

## 3. Windows 10 实机待验证项（当前环境阻塞）

由于当前开发机为 macOS，以下项目**未运行**，需在授权的 Windows 10 22H2 x64 机器上执行后回填结果：

| 阻塞项 | 待执行命令 / 操作 | 对结论的影响 |
|---|---|---|
| PowerShell 5.1 `Add-Type` 编译 C# 5 内核 | `.\tests\Run-Tests.ps1` | 需实机确认 `.NET Framework 4.x` 下零编译告警/错误 |
| Win32 原生 API（`FindFirstFileExW`、`FileIdInfo`、`GetCompressedFileSizeW`、`GetDiskFreeSpaceExW`） | `.\tests\Windows-Smoke.ps1 -IsolatedTestDir 'D:\WinDiskLensSmoke' -OutputRoot 'D:\WinDiskLensSmokeOut'` | 需实机确认真实 NTFS 硬链接、稀疏文件与长路径行为 |
| 真实 C 盘全盘扫描、取消响应（目标 ≤ 2s）与性能基准（10 万/100 万条元数据） | `.\src\Invoke-WinDiskLens.ps1 -OutputRoot 'D:\WinDiskLens' -NoOpen` | 不得以模拟速率承诺真实 C 盘耗时 |
| 断网浏览器 `file://` 双分辨率人工核对（1366×768、1920×1080）与 `?nochart=1` 降级 | 打开 `samples/baseline/index.html`、`samples/partial/index.html`、`samples/conflict/index.html` | 需人工确认 Edge/Chrome 下离线排版、剪贴板回退与打印表现 |

## 4. 如何核验最重要的三个结论

1. **最大占用来源**：打开报告**总览**与**目录分析**，确认 `已解释文件分配量` 等于 12 类之和及应用页之和，按独占子树量逐层展开定位大头目录，并区分共享引用。
2. **可优先检查的项目**：切换到**处理建议**，仅优先处理标注为`低风险`且具有明确人工入口（如 Windows“设置 → 存储 → 临时文件”或应用内存储管理）的项目；高风险应用数据（如微信聊天记录）务必通过软件内置路径迁移入口处理。
3. **无法解释的空间**：查看总览中的**尚未解释的卷差额**以及“每个数字怎么算？哪些地方没扫到？”面板，结合 `issuesSummary` 中的 `accessDenied` / `reparsePointSkipped` 与**系统分析**中的还原点/保留存储提示判断是否需要管理员权限复扫或人工核查系统保护配置。
