# DESIGN.md — WinDiskLens 离线报告视觉与交互规范

本文件冻结 WinDiskLens 单文件离线报告（`src/Report/{template.html,style.css,app.js}`）的视觉风格、色板、排版与交互约束。

## 1. 视觉定位：macOS Light（白苹果）

- **参考基调**：macOS System Settings → Storage（明亮、克制、清爽的浅色桌面工具界面，**禁止**暗黑主题或纯黑高对比主按钮）。
- **核心设计令牌（`src/Report/style.css`）**：
  - 画布底色 `--bg-canvas: #f5f5f7`
  - 卡片表面 `--bg-surface: #ffffff`（圆角 `18px`，细描边 `rgba(60, 60, 67, 0.09)`，轻阴影）
  - 半透明侧边栏 `--bg-sidebar: rgba(246, 246, 249, 0.88)`（`backdrop-filter: saturate(180%) blur(24px)`，宽度 `252px`）
  - 主文本 `--ink-primary: #1d1d1f` · 次文本 `--ink-secondary: #6e6e73` · 辅助文本 `--ink-tertiary: #86868b`
  - 主强调色 `--accent: #007aff`（Apple Blue），激活导航项使用半透明蓝底 `--accent-soft: rgba(0, 122, 255, 0.12)` + `#0066d6` 文字
- **语义风险色阶（药丸标签 `.pill`）**：
  - 低风险 `low`：`#1e8235` / `rgba(52, 199, 89, 0.14)`
  - 中风险 `medium`：`#b25000` / `rgba(255, 149, 0, 0.15)`
  - 高风险 `high`：`#d70015` / `rgba(255, 59, 48, 0.12)`
  - 受保护 `protected`：`#515154` / `rgba(142, 142, 147, 0.15)`
  - 未知 `unknown`：`#636366` / `rgba(142, 142, 147, 0.11)`
- **12 色存储分段条（`STORAGE_PALETTE`）**：`#007aff`, `#af52de`, `#ff3b30`, `#ff9500`, `#34c759`, `#00c7be`, `#ffcc00`, `#5856d6`, `#ff2d55`, `#64d2ff`, `#a2845e`, `#aeaeb2`。

## 2. 排版与数字规范

- **系统无衬线字体栈**：`-apple-system, BlinkMacSystemFont, "SF Pro Text", "PingFang SC", "Microsoft YaHei UI", "Segoe UI", sans-serif`（零远程字体）。
- **等宽字体栈**（路径与编号）：`ui-monospace, "SF Mono", Menlo, Consolas, monospace`，路径单元格允许 `word-break: break-all`。
- **数字对齐**：所有容量、计数、百分比强制 `font-variant-numeric: tabular-nums` 且表格右对齐（`.num`）。
- **单位口径**：统一二进制单位（`1 MiB = 1,048,576 B`，`1 GiB = 1,073,741,824 B`），所有容量节点通过 `title` 属性提供精确千分位原始字节提示。

## 3. 七页结构与关键交互约束

1. **总览（`overview`）**：5 项核心 KPI、原生分段存储条 + 图例、可折叠“口径与盲区说明”、12 类互斥主账表、优先检查前 5 项。
2. **目录分析（`directories`）**：Apple 分段控件切换 **目录树下钻 | 前 100 大目录**；支持展开每目录 **前 20 文件** 面板；独占子树量与共享引用量严格分离。
3. **应用分析（`applications`）**：含特殊桶守恒展示，支持行内展开命中规则与分布路径。
4. **系统分析（`system`）**：区分“已在主账（勿重复加）”与“独立旁证（不加主账）”。
5. **疑似残留（`residuals`）**：残留置信度与数据风险两列独立展示；弱线索（`low`）默认折叠。
6. **大文件（`files`）**：全盘 3 档阈值统计（标注禁止累加）+ **按实际分配量 (`topAllocated`) / 按逻辑大小 (`topLogical`) 严格隔离双排行**（各 ≤ 100 条）。
   - **搜索框防失焦硬约束**：搜索输入事件必须仅局部重绘 `<tbody>`（`renderFileRows()`），**禁止**触发全页 `renderAll()` 导致失焦或打断中文输入法。
7. **处理建议（`recommendations`）**：并集去重上限汇总 + 分层建议表 + 扫描受限与问题汇总表。

## 4. 离线安全、降级与响应式

- **零外部依赖与零注入**：单文件内联 CSS/JS，Base64 UTF-8 JSON 载荷（`<script id="windisklens-payload" type="text/plain">`），全程仅用 `document.createElement` + `textContent`，严禁 `innerHTML`。
- **图表降级**：当 `reconciliation.negativeDifference === true` 或 URL 携带 `?nochart=1` 时自动隐藏占比条并给出明确提示，摘要与表格保持完整可用。
- **剪贴板回退**：`file://` 下 `navigator.clipboard.writeText` 不可用时，自动回退至 `window.prompt` 供手动复制。
- **适配基线**：重点保障 `1366×768` 与 `1920×1080` 桌面端排版清晰无溢出；`≤ 960px` 自动切换为顶部导航单列布局。
