# OpenCodeNet — 用 .NET 10 重构 OpenCode（学习型编码 Agent）

> 目标不是复刻 OpenCode 的全部功能，而是**通过亲手重写它的核心骨架来学会 Agent Harness 工程**：
> 一个 while 循环 + 六个工具 + 权限系统 + 两种 Agent 模式 + 会话持久化 + 上下文压缩 + 可观测事件。
> 全部核心代码零第三方依赖（仅 .NET 10 BCL），每一层都能在 1~3 个文件里读完。
>
> **版本**：`v0.4.59`（三段式 `vMAJOR.MINOR.PATCH`，单一来源见根目录 `VERSION`；默认提交只递增最后一位 PATCH，前两位由作者控制）。

---

## 1. 快速开始

```bash
# 构建 & 测试
cd opencode-dotnet
dotnet build OpenCodeNet.slnx
dotnet test OpenCodeNet.slnx

# 方式 A：离线演示（不需要 API Key，用脚本模拟模型返回 tool_call / SSE 流式增量）
python scripts/fake-openai-server.py 8765 &
cd demo-workspace
dotnet ../src/OpenCodeNet.Cli/bin/Debug/net10.0/OpenCodeNet.Cli.dll --prompt "请读取 hello.txt 并总结"

# 方式 B：接真实模型（任意 OpenAI 兼容端点：DeepSeek / Qwen / GLM / Ollama / vLLM / OpenAI …）
export OPENAI_API_KEY=sk-xxx
export OPENAI_BASE_URL=https://api.deepseek.com/v1
export OPENCODE_MODEL=deepseek-chat
dotnet run --project src/OpenCodeNet.Cli
# 或本地模型：OPENAI_BASE_URL=http://127.0.0.1:11434/v1  OPENCODE_MODEL=qwen2.5-coder（Key 可省）

# 方式 C：AwAUI 桌面端（.awaui 标记 + 纯 C# 自绘 UI）
export OPENCODE_NET_WORKSPACE="$PWD/demo-workspace"
export OPENAI_BASE_URL=http://127.0.0.1:8765/v1
export OPENCODE_MODEL=fake-model
dotnet run --project src/OpenCodeNet.Desktop -- --software   # 显卡异常时加 --software 走软件渲染
```

OpenCode 风格 CLI 子命令：

```bash
dotnet run --project src/OpenCodeNet.Cli -- agents
dotnet run --project src/OpenCodeNet.Cli -- models --provider opencode-free
dotnet run --project src/OpenCodeNet.Cli -- session list -n 10 --json
dotnet run --project src/OpenCodeNet.Cli -- session stats
dotnet run --project src/OpenCodeNet.Cli -- permission list
dotnet run --project src/OpenCodeNet.Cli -- permission add bash "git status*" allow --note "safe git"
dotnet run --project src/OpenCodeNet.Cli -- status
dotnet run --project src/OpenCodeNet.Cli -- debug paths
dotnet run --project src/OpenCodeNet.Cli -- debug recovery --session drill
dotnet run --project src/OpenCodeNet.Cli -- debug archive --session desktop --keep 100
dotnet run --project src/OpenCodeNet.Cli -- debug compact --session desktop --keep 100
dotnet run --project src/OpenCodeNet.Cli -- codegen events
dotnet run --project src/OpenCodeNet.Cli -- codegen events --check
dotnet run --project src/OpenCodeNet.Cli -- codegen check --baseline schemas/run-events.json
dotnet run --project src/OpenCodeNet.Cli -- codegen schema --lang all
dotnet run --project src/OpenCodeNet.Cli -- codegen schema --lang all --check

# client/server 模式
dotnet run --project src/OpenCodeNet.Cli -- serve http://127.0.0.1:4096
dotnet run --project src/OpenCodeNet.Cli -- api info --base-url http://127.0.0.1:4096
dotnet run --project src/OpenCodeNet.Cli -- api agents
dotnet run --project src/OpenCodeNet.Cli -- api models --provider opencode-free
```

交互式 REPL 命令：`/help` `/plan` `/build` `/new` `/sessions` `/resume <id>` `/tools` `/status` `/exit`。

桌面端说明：
- 工作区来自 `OPENCODE_NET_WORKSPACE`，未设置时使用进程当前目录。
- 模型配置优先读环境变量 `OPENCODE_MODEL` / `OPENAI_BASE_URL`，其次读工作区的 `opencode-net.json`。
- 发送消息后，AgentLoop 的 Step / AssistantDelta / ToolCall / ToolResult / Compacted 事件会实时映射到时间线；流式增量会追加到同一条消息气泡。
- 写操作触发权限弹窗：拒绝 / 仅本次 / 本会话总是允许；停止按钮会取消当前运行。
- 输入框输入 `/` 弹出 OpenCode 风格命令建议：`/help` `/clear` `/new` `/mode` `/terminal` `/settings` `/permissions` `/status` `/export`；偏好设置新增"权限"分类，可视化管理 allow/ask/deny 规则。
- 顶部栏 `⌘K 命令面板` 提供统一搜索（全部 / 命令 / 会话 / 设置）；偏好设置支持实时搜索过滤分类，并补齐快捷键表与关于页。
- 独立组件库 `OpenCodeNet.AwaUI.AntDesign` 对齐 Ant Design 6 纯 CSS 变量 Token + Ant Design X 2.0：17 个基础组件 + 14 个 AI 对话组件（Bubble/Sender/Think/ThoughtChain/Welcome/Prompts 等），顶部栏 `AntD` 按钮可打开双标签组件画廊。
- Desktop 主对话区已用 Ant Design X 组件重构：`XWelcome`/`XPrompts` 欢迎态、`XBubble` 消息气泡（含 Markdown 块）、`XSender` 输入框，支持斜杠命令与队列提示。
- 供应商/模型设置对齐 OpenCode desktop：行式「已连接 / 热门提供商」列表（OpenCode 推荐、Google AI Ultra、OpenAI、Anthropic、GitHub Copilot、Gemini、OpenRouter）与「连接 OpenCode」弹窗（使用 OpenCode 登录 / 改用 API 密钥），凭据持久化到 `account.json`、接入 OpenCode Free（v2 `inference/openai/v1` 端点，匿名 `Bearer public` 或账号 token，公开模型目录带缓存与离线回退）。
- 设备码 OAuth 回调打开：注册 `opencodenet://` 协议 + 单实例，验证 URL 改写为 `client_id=opencode-desktop&return_window=<id>`，Console 批准后回调 `opencodenet://console/authorized?window=<id>` 立即触发令牌交换并置前窗口。
- 模型页对齐 OpenCode desktop：搜索模型、标题生成模型、可折叠连接配置、OpenCode Free 供应商分组与逐模型启用开关（`DisabledModels` 持久化），登录后自动刷新公开模型目录。
- 主对话区对齐 OpenCode desktop：OPENCODE 背景水印、双行圆角输入框（输入行 + `+`/Build·Plan/模型选择器/发送箭头工具栏）、模型选择弹层（搜索/收藏/最近/免费标签/Low·High·Max 思考强度）、工作区/分支状态栏；模型下拉与设置页启用开关联动（仅列已启用模型），选择后切换供应商并真正应用配置。
- 模型错误友好化：解析 `error.type` 并跳过确定性 429 重试，把 OpenCode Free 的 `FreeUsageLimitError` 转成可操作中文提示（登录/订阅/切换模型），而非原始 JSON。
- 热门提供商新增 CodeBuddy（对齐 `opencode-codebuddy-oauth` 的 `https://copilot.tencent.com/v2` + auto 等模型）与 DeepSeek，并提供「查看更多提供商」集成目录弹窗（搜索 + 30 个集成）。
- 供应商连接流程对齐 OpenCode：点击集成目录/热门供应商弹出「连接 › {供应商}」密钥输入对话框（DeepSeek 等），`ProviderCredentialStore` 持久化 API 密钥并真正应用到推理请求；已连接/待连接分区按凭据动态联动。
- 主对话区模型下拉与已连接供应商联动：按 `ConnectedProviders` 动态分组展示各已连接供应商的已启用模型，收藏「Auto · {当前供应商}」，选择后切换供应商/模型并应用。
- 外观页与全局窗体主题：对齐 OpenCode「外观」设置（配色方案 系统/浅色/深色、界面/代码/终端字体、缩放、减弱动态效果、屏幕阅读器），`ThemeCatalog` 提供 11 套色板（VS Code / Rose Pine / TokyoNight / Solarized 等），零销毁覆盖 `--aw-*` 与 `--ant-*` 变量实现整个窗体实时换肤。
- 主窗体完全受控：`WindowDecorations.None` 去掉系统默认标题栏与原生菜单，自绘一体化标题栏（`.OCN` 图标 + 标题 + 自绘菜单「文件(F) 编辑(E) 查看(V) 帮助(H)」+ 细线居中「− ▢ ×」窗口按钮），`TitleBar` / `WindowChrome` / `WindowMenu` 全部走 `--aw-*` 主题变量，随色板实时换肤，支持拖动、四边缩放与全屏/缩放等菜单动作。
- 系统托盘常驻（`SystemTray`）：标题栏 `×` 隐藏窗体到托盘（不退出），托盘左键恢复窗口；托盘右键上下文菜单对齐 WorkBuddy（「最近任务」分组列出最近会话可一键恢复 + 「新对话 / 打开 OpenCodeNet / 退出 OpenCodeNet」，仅退出才真正关闭应用）。标准 `.ico` + `NIM_SETVERSION` + `TaskbarCreated` 重建，并提供 `Ctrl+Alt+O` 全局热键与单实例二次启动双重兜底。
- 设置页导航对齐 OpenCode：左侧改为无边框图标+文字列表（选中浅色高亮），统一单色几何图标，带搜索图标输入框；去掉 AntButton 默认凸起的边框样式与返回按钮双箭头。
- 侧边栏会话列表对齐 OpenCode：原生 `<div>` 无边框紧凑列表 + 当前会话高亮 + 主题色细滚动条，中文「侧边栏」标签。
- 弹窗主题受控：所有弹窗在状态变更后重应用主题，深浅色与窗体统一；Ant Design 组件库入口移至「帮助(H)」菜单下，画廊改为遮罩 + 圆角卡片弹窗。
- 侧边栏对齐 Trae（移除顶部品牌 TopBar，入口迁至菜单）：「Agent + 新建会话」、快捷入口（连接 OpenCode 账号/集成/命令面板/终端）、底部账号入口（头像 + 名称 + 套餐标签）与弹出菜单（我的账户/语言/主题/设置/报告问题/退出登录），对接 OpenCode OAuth/API Key/匿名免费账号体系。
- 会话/项目 ⋮ 操作菜单（对齐 Trae）：会话支持重命名、置顶（持久化优先排序 + 📌）、复制会话、资源管理器打开、导出、归档、删除（红色）；项目支持创建新任务、资源管理器打开、编辑项目、导出全部会话。
- OpenCode 设备码登录修复：补全服务端相对验证 URL 的 `https://opencode.ai` 前缀、浏览器打开多级回退，验证码/链接常驻显示并提供「打开浏览器 / 复制链接」按钮。

**全量对齐 `origin/dev`（P1–P6，引用 NuGet 基础库加速，跳过 Desktop UI）**：

| 阶段 | 能力 | 关键文件 / NuGet |
|---|---|---|
| P1 工具 | 13 个内置工具：`read/write/edit/bash/glob/grep` + `patch/todowrite/webfetch/websearch/filediff/question/skill` | `Core/Tools/*.cs`；DiffPlex、AngleSharp、Markdig |
| P2 会话 | all-words 搜索、fork 分支、revert 快照回退、重命名/消息编辑 | `Core/Sessions/SessionStore.cs` |
| P3 MCP/插件 | MCP stdio/HTTP 客户端与工具桥接、指令/skill 装配 | `Core/Mcp/McpClientManager.cs`；ModelContextProtocol SDK |
| P4 账号/策略 | Provider Policy 引擎（v2 规格）、OAuth 令牌自动刷新 | `Core/Config/ProviderPolicy.cs`、`Desktop/Services/OpenCodeFreeClient.cs` |
| P5 基础设施 | Git worktree 管理、内容寻址 BlobStore、Automation 存储 | `Core/Infrastructure/*.cs` |
| P6 CLI | `config/auth/mcp/plugin/session/automation/worktree/debug` 扩展命令 | `Cli/Commands/ExtendedCommands.cs` |

测试数从 99 增至 125。
- 终端面板右上角新增「✕」关闭按钮；侧边栏会话列表精简为 Trae 风格单行（📌 + 标题 + ⋮），始终垂直单列排列（移除自适应平铺），去掉重复 BUILD 标签与杂乱元信息。
- 侧边栏明确分「项目 / 任务」两组，⋮ 操作下拉菜单按点击行自适应定位。
- 完整富文本 Markdown 渲染（对齐 OpenCode）：行内粗体/斜体/行内代码/删除线/可点击链接/图片，块级标题(1-6)/有序与无序列表/任务列表/带语言标签代码块/引用/表格/水平线；连续文本流无逐块边框。
- 主聊天窗口与 AI 思考优化（对齐 OpenCode）：用户消息右对齐灰色圆角气泡 + 时间/复制/重试操作栏；助手青色 `✦` Chat 图标 + 连续文本流；`<think>` 思考过程默认折叠「› 思考过程」并支持流式「正在思考…」；工具活动/参考内容折叠摘要行（`XActivity`），可展开查看输出。
- 工具栏精简：移除顶部 BUILD/PLAN 切换（模式改由输入框 `Build▾`、`/mode` 命令与命令面板控制），去掉无效的「显示智能体」偏好开关。
- 品牌图标与命名：欢迎页水印「OpenCodeNet」，图标 `Assets/opencodenet-icon.png`（`.OCN` 字标：紫蓝渐变圆角方块 + 青蓝圆点「.」代表 .NET + 白色「OCN」代表 OpenCodeNet，4× 超采样抗锯齿），用于窗口图标、顶部品牌与欢迎页。
- 偏好设置补全为 5 组 27 项通用偏好（字体大小/侧栏排序/减少动效/代码块换行/时间戳/音效/托盘等），字号与减少动效实时生效，其余原子持久化。
- 顶部“偏好设置”打开仿 OpenCode 设置页：左侧 14 个分类导航，右侧“常规”设置卡片；配置写入 `.opencode-net/desktop-settings.json`。
- “提供商”页提供 OpenAI/DeepSeek/Qwen/GLM/Moonshot/Ollama/vLLM/Fake/**OpenCode Free**/自定义预设；“模型”页可编辑 Base URL、模型名、API Key 环境变量、Temperature、MaxSteps，并支持测试连接/保存并应用。
- UI 支持简体中文 / English 两种语言，语言切换即时生效并写入 `.opencode-net/desktop-settings.json`；资源表缺失键自动回退中文。
- Assistant 消息支持基础 Markdown 渲染：标题、列表、引用、代码块、行内代码、**管道表格**、`[文本](URL)` 链接。
- 顶部“终端”开关打开 Terminal 面板：在工作区根目录执行 shell 命令，流式显示 stdout/stderr，支持停止与 5 分钟超时。
- “偏好设置 → 常规”可开启**客户端模式**：Desktop 通过 `OpenCodeClient` 调 `OpenCodeNet.Server` 创建会话、发送 prompt、订阅 SSE 事件；关闭时仍可直接调用本地 `AgentLoop`。
- 发送消息经 `SessionRunCoordinator` 串行调度：同会话单消费者，后续消息按“排队 / 插话”处理；停止运行会取消当前 CTS 并清空待处理队列。
- 运行队列通过 SQLite 持久化：`run_events` 记录 enqueue/claim/delivered/cancel/idle/recovered 事件，崩溃后自动恢复 pending 输入。
- 门铃支持多进程 owner + lease 抢占：只有无主、租约过期或同 owner 才能认领；`RunProjector` 把事件流投影为 session 运行状态。
- 事件带版本与 upcaster：旧版 `run.claimed` / `run.idle` / `run.recovered` / `run.delivered` 事件自动升迁到 v2；`debug recovery` 可演练“proc-A 崩溃 → proc-B 接管”。
- 事件 schema 注册表统一登记类型/版本/必填字段/升迁目标；请求级原子领取保证多进程下每个请求恰好执行一次。
- `schemas/run-events.json` 是事件 schema 单一事实源，`codegen events` 生成事件常量、强类型 payload DTO、validator 与 upcaster 骨架；`--check` 可检查生成代码是否过期。
- `codegen check --baseline` 检测 schema 破坏性变更；`codegen schema --lang ts|py|cs|all` 从同一 schema 生成多语言事件契约，并支持 `--check` 检查生成文件是否过期。
- `SchemaTypeMap` 提供 C#/TypeScript/Python 的统一类型映射，避免多语言契约漂移。
- `schemas/fixtures/validator-cases.json` 提供跨语言 validator 夹具，测试实际运行生成的 TypeScript/Python validator 并与 C# 校验结果逐项对比。
- 旧事件可归档到 `run_events_archive`，再通过快照压缩并跨归档完整重放。
- 权限规则可持久化到 `.opencode-net/permission-rules.json`，CLI 通过 `permission list/add/remove/clear` 管理，规则优先于配置规则生效。

OpenCode Free 免费模型预设：

- Base URL：`https://opencode.ai/zen/v1`
- API Key 环境变量：`OPENCODE_API_KEY`
- 模型 ID：`big-pickle`、`deepseek-v4.1-flash-free`、`flint-v1.1-free`、`hy4-flash-free`、`iceman-free`、`mimo-v2.6-flash-free`、`nemotron-3.5-lightning-free`、`jev-1.13-free` 等
- 重要限制：官方文档说明免费聊天模型仅供 OpenCode 客户端使用，第三方客户端可能收到 `HTTP 403`；应用会在“测试连接”中把 403 翻译为明确提示。模型列表会轮换，建议以 OpenCode 内的 `/models` 或 Zen `/models` 结果为准。

---

## 2. 它现在能做什么（v0.4.59）

| 能力 | 说明 | 对应文件 |
|---|---|---|
| Agent 主循环 | 模型调用 → 工具调用 → 权限决策 → 执行 → 结果回填 → 直至最终答复/步数上限 | `Core/Loop/AgentLoop.cs` |
| 6 个工具 | `read` `write` `edit` `bash` `glob` `grep`（含路径越界防护、二进制检测、超时与输出截断） | `Core/Tools/*.cs` |
| 权限系统 | Plan 只读硬拒绝 / allow-ask-deny 规则（按工具 + 通配符指纹）/ 会话内"总是允许" / 持久化规则 | `Core/Permissions/PermissionService.cs` + `PermissionRuleStore.cs` |
| 双 Agent 模式 | `build`（可写） / `plan`（只读，且不向模型暴露写工具，双重保险） | `Core/Agents/Agents.cs` |
| 会话持久化 | `.opencode-net/sessions/{id}.json`，原子写入，支持 `/resume`、`/sessions` | `Core/Sessions/SessionStore.cs` |
| 运行时组件结构化后端 | `SessionStore` / `SessionInbox` / `InstructionAssembler` 切换为 Drizzle 兼容 SQLite（session_v2/session_message/session_inbox/instruction_state+blob+entry），首次打开自动迁移旧 `.opencode-net` JSON，revert 快照仍保留 JSON | `Core/Sessions/*` + `Core/Persistence/StructuredDatabase.cs` |
| 上下文压缩 | 超阈值时清理较早工具输出（保留最近 N 条），发出 `ContextCompacted` 事件 | `AgentLoop.CompactIfNeeded` |
| 提示词装配 | 基础规则 + 模式说明 + 自动加载 `AGENTS.md` | `PromptBuilder` |
| 模型适配 | OpenAI 兼容 `/chat/completions`，含 tool_calls 映射、429/5xx 重试、用量统计 | `Core/Providers/OpenAiCompatibleModel.cs` |
| 流式输出 | `IStreamingChatModel` 能力检测 + SSE `delta.content` / `delta.tool_calls` 分片累积；不支持流式的模型自动回退非流式 | `Core/Chat/ChatModels.cs` + `Core/Providers/OpenAiCompatibleModel.cs` |
| 事件流 | Step / AssistantDelta / Assistant / ToolCall / ToolResult / Compacted → CLI 与 Desktop 实时渲染；可接 OTel/AG-UI | `Core/Loop/AgentEvents.cs` |
| 配置 | `opencode-net.json`（model、baseUrl、apiKeyEnv、maxSteps、permission） | `Core/Config/ConfigLoader.cs` |
| AwAUI 桌面端 | 会话列表 + 消息时间线 + BUILD/PLAN 切换 + 权限弹窗 + 停止/恢复/新建会话 | `Desktop/Views/MainPage.awaui` + `Desktop/Components/*` + `Program.cs` |
| OpenCode 风格 UI 增强 | 斜杠命令（`/help` `/clear` `/mode` `/permissions` `/export` 等）+ 命令建议面板 + 权限规则可视化管理 + 队列提示 + 终端运行态 | `Desktop/ViewModels/SlashCommandCatalog.cs` + `Components/PermissionsPanel.awaui` + `ComposerBar.awaui` |
| 统一命令面板与设置检索 | `⌘K` 命令面板（全部/命令/会话/设置四类，静态 order 表）+ 设置页实时搜索过滤 + 快捷键表 + 关于页（参考 OpenCode `features/switcher` 与 `keymap`） | `Desktop/ViewModels/SwitcherCatalog.cs` + `ShortcutCatalog.cs` + `Components/SwitcherOverlay.awaui` |
| Ant Design 6 + X 组件库 | `OpenCodeNet.AwaUI.AntDesign`：17 个 Ant Design 6 组件 + 14 个 Ant Design X AI 对话组件 + 语义化 Token（深浅主题）+ 双标签组件画廊 | `src/OpenCodeNet.AwaUI.AntDesign/` + `Desktop/Components/AntDesignGallery.awaui` |
| 偏好设置 | 主题、布局、语言、新会话位置、工作树、自动接受权限、显示智能体、后续消息行为 | `Desktop/DesktopSettings.cs` + `Desktop/ViewModels/MainViewModel.cs` |
| 供应商/模型对接 | 10 个 OpenAI 兼容预设（含 OpenCode Free 免费模型）+ 自定义端点；写回 `opencode-net.json`，测试连接，保存并热应用 | `Desktop/ProviderCatalog.cs` + `Core/Config/ConfigLoader.cs` |
| UI 国际化 | 简体中文 / English，设置页即时切换，状态消息与设置项全部走资源键，缺失键回退中文 | `Desktop/UiText.cs` + `Desktop/Components/*` + `Desktop/ViewModels/MainViewModel.cs` |
| Markdown 渲染 | 轻量解析器：标题 / 列表 / 引用 / 代码块 / 行内代码，流式增量时同步重解析 | `Desktop/MarkdownRenderer.cs` + `Desktop/Components/TimelineView.awaui` |
| Terminal 控件 | 工作区根目录执行命令，流式 stdout/stderr，取消/超时/退出码，中英提示 | `Desktop/TerminalRunner.cs` + `Desktop/Components/TerminalPanel.awaui` |
| Desktop MVVM | `Views/MainPage` 只做组合与主题适配；`ViewModels/MainViewModel` 承载状态/命令；`Components/*` 拆成 12 个组件，每个组件配套 `.awaui.css` 组件级样式 | `Desktop/Views` + `Desktop/ViewModels` + `Desktop/Components` |
| Core 中间件 | BeforeModel / AfterModel / BeforeTool / AfterTool 四个钩子，可组合横切逻辑 | `Core/Loop/AgentMiddleware.cs` + `AgentLoopOptions.Middlewares` |
| 结构化轨迹 | JSONL 轨迹记录器 + 轨迹中间件，记录模型请求/响应、工具调用/结果 | `Core/Loop/TrajectoryRecorder.cs` + `TrajectoryMiddleware.cs` |
| 会话运行协调器 | 单消费者 + 布尔门铃 + CTS，对齐 v2：steer 按入队顺序在 step 边界交付、queue 仅在 idle 边界一次交付一条、resume=false 只记录不调度、中断不删除 pending input | `Core/Loop/SessionRunCoordinator.cs` |
| v2 会话 inbox 与指令值增量 | 幂等准入（跨 Session/跨类型冲突检测）、control item 交付边界、SHA-256 内容寻址指令 delta 与 instruction_blob、稳定 epoch 基线 | `Core/Sessions/SessionInbox.cs` + `Core/Sessions/InstructionAssembler.cs` |
| Code Mode / psychoscript 沙箱 | Jint 受控解释器：仅经 tools 访问宿主、TS 签名目录与 search() 发现、tool.before/after 钩子与幂等键、timeout/maxToolCalls/maxOutputBytes 限制、11 类诊断、REPL 末尾表达式结果；execute 工具接入 AgentLoop 及 CLI/Server | `Core/Codemode/*` + `Cli/Commands/CodeModeCommand.cs` |
| Code Mode 挂起/恢复与 durable/idempotent 阶段 | `Program`/`SuspendAsync`/`Resume` 快照挂起恢复（构建指纹、幂等调用缓存、确定性重放、活跃时间与预算跨恢复累计、快照大小上限安全点预判）；工具三阶段 durable（`start`/`wait`/`cancel`）、idempotent 协作中断与 `tool.after` 保护；`CodeModeSnapshotStore` 基于 `codemode_repl_*` 三表做 Deflate + SHA-256 内容寻址持久化、Fork 零拷贝与 revert 释放；CLI `codemode suspend/resume/snapshots` 与 Server `/api/codemode/*` | `Core/Codemode/CodeModeSuspension.cs` + `CodeModeSnapshotStore.cs` + `CodeModeRuntime.cs` |
| 媒体生成工具 | `generate_image` / `generate_video`：`providerID/modelID#variant` 模型解析与默认回退 note、MIME magic bytes 检测与真实格式扩展名、aspect/大小/variant 校验、后台 Job 与 `<background-result>` 完成通知、OpenAI 兼容 `/images/generations` 与 `/videos/generations`（含异步轮询）；CLI `generate image/video/models/jobs`、Server `/api/generate/*` 与 Client `GenerateApi` | `Core/Media/*` + `Core/Tools/MediaGenerateTools.cs` + `Cli/Commands/GenerateCommand.cs` |
| `mini` 极简交互界面 | 对齐 origin/dev mini：TTY 校验、参数校验（`--continue/-c`、`--session/-s`、`--fork`、`--replay/--no-replay`、`--replay-limit`、`--model/-m`、`--agent`、`--prompt/-p`、`--demo`）、管道与 `--prompt` 合并、会话目标解析与历史回放（默认 200 条）、极简 REPL 与斜杠命令（`/exit` `/new` `/model` `/agent` `/replay` `/help`） | `Cli/Commands/MiniCommand.cs` |
| 剩余 parity 工具面 | `subagent` 后台化（`<background-result kind="subagent">`、深度限制、follow-up、关闭子代理拒绝）；`list_mcp_resources`/`read_mcp_resource`/`list_mcp_events`（过滤 `ui://`、skill 地址提示、媒体 data URL、push-only 事件）；`opencode.rename`/`session.move`/`worktree_*`/`models`（own provider 优先、family 去重、分页）；`opencode.session.create`/`prompt`（origin 元数据、steer/queue）；`machine.list/copy/move/forward/unforward`；均经 `ParityToolServices` 可注入 | `Core/Tools/{ParityToolServices,SubagentTool,McpResourceTools,OpenCodeTools,CrossSessionAndMachineTools}.cs` |
| Code Mode agents / worker / llm 全局扩展 | `agent(prompt, options?)`（durable 子代理，独立子会话、等待结果并关闭，支持挂起/恢复重连）、`agent.start(options?)`（可复用 worker，多轮 `ask()` 保持历史，FIFO 串行队列 + `id/ask/jobs/stop/close`，脚本结束自动关闭）、`llm(prompt, options?)`（无工具/无历史一次模型调用，默认 `low/minimal/none` 变体）；JSON Schema Draft 2020-12 校验（NJsonSchema，`pattern` 仅作模型指引、非对象根包装 `{ value }` 解包）、严格选项白名单与 `retries` 0–3、usage/quota/rate-limit 触发脚本级熔断；`structured_output` 工具仅带 `codemodeAgent` schema marker 的子代理可见，CLI/Server 经 `CodeModeAgentsResolver` 接入 | `Core/Codemode/{CodeModeAgents,CodeModeWorker,CodeModeAgentsHost}.cs` + `Server/ServerCodeModeAgentTurnRunner.cs` |
| Job / compaction_jobs 管理面 | 对齐 `job` 表与 `Job.Service` 状态机：start/wait/block/background/backgroundAll/cancel/cancelSession/rehydrate/consume/hold/unhold/subagent-report， Recovery 判别联合（shell/subagent/image/video/codemode）与 `experimental.job.updated` 事件；`SessionBackground.list/outstanding` 后代过滤、`SessionCompactionBackground` `<background-work>` checkpoint 收集与渲染、可恢复压缩作业；Server `/api/experimental/job` 与 CLI `job list/cancel/rehydrate/compact` | `Core/Jobs/{JobModels,JobService,CompactionBackgroundWork}.cs` + `Persistence/StructuredDatabase.cs` + `Cli/Commands/JobCommand.cs` |
| Space / Project / VCS 管理面 | `SpaceStore` 对齐 `space.ts` + `server/space-store.ts`：revision/floor/epoch/墓碑、`Write` 事务提交、`Delta`/`Snapshot` page 与 `BatchSize=500` 同步、`Attach/Subscribe/Unsubscribe` 事件流订阅与 catch-up、`Purge`/`ResetEpoch`；`ProjectService` 对齐 `project.ts` + `project/sql.ts`：git remote/cached/rootCommit/directoryID 身份解析、list/update/activate/sweep；`VcsPatch` 以 DiffPlex 复刻 jsdiff unified diff 与 `countPatch/splitGitPatch/chunksByFile`，`VcsService` 提供 info/base/branches/status/diff/initialize（10MB 补丁预算与未跟踪文件处理）；Server `/api/experimental/space/*`、`/api/project`、`/api/vcs/*` 与 SSE stream 订阅、CLI `space/project/vcs` | `Core/Spaces/SpaceStore.cs` + `Core/Projects/ProjectService.cs` + `Core/Vcs/{VcsPatch,VcsService}.cs` + `Cli/Commands/SpaceProjectVcsCommand.cs` |
| Drizzle 结构化数据库迁移 | 嵌入 Drizzle 最终 schema（33 表 + 24 显式索引，80 个上游迁移 ID）与迁移引擎（空库 bootstrap / 增量 applyOnly / 旧 journal 播种）；`StructuredDatabase` typed CRUD 与 `.opencode-net` JSON 导入；CLI `debug db` 与 Server `/api/debug/db` | `Persistence/Migrations/*` + `DatabaseMigration.cs` + `StructuredDatabase.cs` |
| ACP / WebSocket / 企业身份联合 / Copilot | ACP JSON-RPC 2.0 stdio 协议与本地代理、WebSocket 实时事件与 push.md 通知、OIDC(PKCE+loopback+refresh)/command 身份联合与 Bearer/`{identity:id}` 解析、GitHub Copilot 设备码登录与模型发现；CLI 与 Server 端点 | `Core/Acp/*` + `Core/Identity/*` + `Core/Providers/GitHubCopilot.cs` + `Server/WebSocketEventHub.cs` |
| ACP 双向权限/表单与 Copilot 完整目录 | `AcpDuplexPeer` 全双工 JSON-RPC 通道、`session/request_permission`（once/always/reject + 持久化）与 `elicitation/create`（表单 schema、凭据保护、custom 字段）；Copilot `/models` 路由与变体、Auto 虚拟模型与 `/meta` tiers、`/auto` 路由、请求策略头；models.dev v2/v1 归一化、reasoning→多协议 variants、usage-limits 预算与 `/zen/go`；CLI `copilot catalog/tiers/auto`、`models-dev`、`usage-limits` 与 Server 端点 | `Core/Acp/AcpPermission.cs` + `AcpElicitation.cs` + `AcpDuplexPeer.cs` + `Core/Providers/CopilotModelCatalog.cs` + `CopilotRequestPolicy.cs` + `VariantResolver.cs` + `ModelsDevCatalog.cs` + `UsageLimits.cs` |
| 持久化门铃与事件溯源 | SQLite 表 `run_events` / `run_inbox` / `run_doorbell`，append-only 事件流与崩溃恢复 | `Persistence/SqliteRunEventStore.cs` |
| 多进程抢占与投影 | `owner_id + lease_until` 原子 claim；`RunProjector` 重放事件得到 session 运行状态 | `Persistence/RunProjector.cs` |
| 事件版本升迁与恢复演练 | `EventUpcaster` 把 v1 run 事件升到 v2；CLI `debug recovery` 模拟进程崩溃接管 | `Persistence/EventUpcaster.cs` + `Cli/Program.cs` |
| Schema 治理与请求级原子领取 | `EventSchemaRegistry` 校验版本/必填字段；`TryDeliverAsync` 保证请求恰好一次 | `Persistence/EventSchemaRegistry.cs` + `SqliteRunEventStore.cs` |
| 事件代码生成与长期归档 | schema JSON + 统一类型映射生成 C#/TypeScript/Python 契约；跨语言 validator 一致性测试、生成差异与破坏性变更检查；归档、快照压缩与跨归档重放 | `Persistence/SchemaTypeMap.cs` + `EventSchemaGenerator.cs` + `SchemaCompatibilityAnalyzer.cs` + `SqliteEventArchiver.cs` |
| OpenCode 风格 CLI | `session` / `models` / `agents` / `status` / `debug paths`，支持 `--json` 与 `-n` | `Cli/Program.cs` |
| Core 服务层 | `AgentService` / `ModelService` / `SessionService`，CLI 与 Desktop 可共享 | `Core/Services/*.cs` |
| 协议事件模型 | `EventEnvelope` 区分 durable/ephemeral，持久事件带 aggregateId/seq/version | `Core/Protocol/EventEnvelope.cs` |
| HTTP Server | ASP.NET Core Minimal API：`/api/info` `/api/agent` `/api/model` `/api/session` `/api/config` `/api/debug/paths` `/api/event` SSE | `Server/ServerApp.cs` |
| Client SDK | `OpenCodeClient` 按 server/agent/model/session/event/config/debug 命名空间封装 HTTP 调用 | `Client/OpenCodeClient.cs` |
| CLI 客户端模式 | `serve` 启动本地服务，`api info/agents/models/sessions/stats/paths` 经 Client SDK 调用 | `Cli/Program.cs` |
| Desktop 客户端模式 | 偏好设置开关 + Server URL；会话列表、新建/恢复、prompt 与 SSE 事件全部经 Client SDK | `Desktop/DesktopSettings.cs` + `ViewModels/MainViewModel.cs` |

---

## 3. OpenCode（TS）→ OpenCodeNet（.NET）概念对照

| OpenCode 概念 | OpenCodeNet 落点 | 备注 |
|---|---|---|
| TUI / server / SDK 多客户端 | CLI REPL + AwAUI Desktop + OpenCodeNet.Server + OpenCodeNet.Client（共享同一个 Core） | Server 暴露 Minimal API 与 SSE 事件流；CLI 的 `api` 子命令已改为 HTTP 客户端 |
| 200+ 提供商（Models.dev） | `IChatModel` + `OpenAiCompatibleModel` | OpenAI 兼容覆盖大多数；`IChatModel` 即 Microsoft.Extensions.AI `IChatClient` 的简化版 |
| 流式响应 | `IStreamingChatModel` + `AssistantDelta` 事件 | 能力检测而非强绑定；工具调用分片按 index 累积，上层只看到完整 `AssistantTurn` |
| 偏好设置页 | `DesktopSettingsStore` + AwAUI 设置面板 | 对齐截图的信息架构；主题/布局/权限/显示智能体/后续消息行为为真实行为，语言与工作树为持久化占位 |
| 供应商/模型管理 | `ProviderCatalog` + `ConfigLoader.Save` | 预设只描述连接参数，不引入 SDK；密钥只存环境变量名，不落盘明文 |
| 国际化 | `UiText` 资源表 + `T/Tf` | 轻量字典方案，设置分类用稳定 ID，文案与逻辑；新增语言只需补一份字典 |
| `build` / `plan` Agent | `AgentKind.Build / Plan` + `PromptBuilder` | plan 模式 = 只读 + 不暴露写工具 + 权限层硬拒绝 |
| 工具 read/write/edit/bash/glob/grep | 同名 `IAgentTool` 实现 | `edit` 唯一匹配语义、`read` 行号、输出截断都保留了原版设计意图 |
| 权限 allow/ask/deny + 按命令 glob | `PermissionService` + `Wildcard` | `"bash": { "git *": "allow", "*": "ask" }` 规则按顺序匹配 |
| `AGENTS.md` / `CLAUDE.md` | `ConfigLoader.LoadAgentsMd` | 追加到 system prompt 末尾 |
| 会话持久化 / resume | `Session` + `SessionStore`（结构化 SQLite，兼容旧 JSON 迁移） | OpenCode 用更复杂的存储；这里用原子写 JSON 便于学习 |
| 上下文压缩 | `CompactIfNeeded`（占位符清理早期工具输出） | OpenCode/Claude Code 会用模型做摘要，这里留给进阶练习 |
| 插件 hooks | `AgentEvent` 事件 | v0.1 只有事件；下一步加 `IAgentMiddleware` 管道（≈ ASP.NET Core 中间件） |
| MCP 客户端 | 未实现（练习） | 用官方 C# MCP SDK 接 `tools/list` → 动态转成 `IAgentTool` |
| 子代理 subagents | 未实现（练习） | `AgentLoop` 本身就是可嵌套的：给 task 工具再 new 一个 loop |
| Skills / 自定义命令 | 未实现（练习） | `.opencode/skills/**/SKILL.md` 按需载入 |

---

## 4. 推荐阅读顺序（读懂 1500 行核心）

1. `Core/Chat/ChatModels.cs` — 消息 / 工具调用 / `IChatModel` 契约（先看数据形状）
2. `Core/Loop/AgentLoop.cs` — **Harness 的心脏**：循环、工具分发、权限询问、错误回传、压缩
3. `Core/Tools/ToolAbstractions.cs` + `ReadTool.cs` — 工具接口与 JSON Schema 描述（描述即 prompt）
4. `Core/Tools/EditTool.cs` + `BashTool.cs` — 两类最容易出事故的工具（唯一匹配、超时/进程树）
5. `Core/Permissions/PermissionService.cs` — 工业场景最该学的部分：默认问、Plan 硬拒绝、会话级白名单
6. `Core/Providers/OpenAiCompatibleModel.cs` — OpenAI 消息/tool_calls 映射与重试
7. `Core/Sessions/SessionStore.cs` + `Config/ConfigLoader.cs` — 状态与配置
8. `Cli/Program.cs` — 事件如何变成终端 UI；REPL 命令如何驱动模式与会话
9. `Desktop/Views/MainPage.awaui` + `MainPage.awaui.cs` — 视图只做组件组合与主题适配；`Components/*` 是具体 UI 片段
10. `Desktop/ViewModels/MainViewModel.cs` — 状态、命令、AgentLoop 编排、权限等待与设置如何集中到 ViewModel
11. `Core/Loop/AgentMiddleware.cs` + `TrajectoryMiddleware.cs` — 如何用中间件管道做审计/轨迹，而不污染主循环
12. `tests/OpenCodeNet.*.Test/*.cs` — 7 个测试项目与各生产项目一一对应，每个关键行为都有断言，改代码先跑测试

---

## 5. 练习路线（从"读过"到"会写 Harness"）

| 级别 | 练习 | 你会学到 |
|---|---|---|
| ⭐ | 给 `read` 加 `grep` 风格的行号范围显示；给 `bash` 加 `stdin` 输入 | 工具契约与 Schema 设计 |
| ⭐ | 新增 `todo` 工具（写/读工作区 `.opencode-net/todo.json`）并更新 system prompt | 多步任务跟踪（OpenCode 的 TodoProvider） |
| ⭐⭐ | 把 `AgentEvent` 写成 `IAgentMiddleware` 管道（`beforeModel / beforeTool / afterTool`），用依赖注入装配 | 像 ASP.NET Core 一样组织中间件 |
| ⭐⭐ | 加 `--stream`：`OpenAiCompatibleModel` 解析 SSE 增量，CLI 实时打印 | 流式输出与增量解析 |
| ⭐⭐ | 会话压缩升级：超过阈值时调用同一模型生成摘要，替换早期消息 | 真正的 compaction（训练上下文工程直觉） |
| ⭐⭐ | 落地持久化权限规则（"总是允许"写进 `opencode-net.json`） | 权限策略的工程化 |
| ⭐⭐⭐ | 拆出 `OpenCodeNet.Server`（ASP.NET Core Minimal API：`POST /session/{id}/prompt`、SSE 事件流），CLI 改为 HTTP 客户端 | OpenCode 的 client/server 架构；为 AG-UI 铺路 |
| ⭐⭐⭐ | 接入 MCP C# SDK：`tools/list` 动态注册为 `IAgentTool`，`tools/call` 转发 | MCP 协议实操；MES 工具化 |
| ⭐⭐⭐ | 加 `task` 工具：派生子 Agent（只读探查）并汇总结果 | 子代理 / 多 Agent 编排 |
| ⭐⭐⭐ | 用 OTel ActivitySource 发 span（模型调用、工具调用），导出到控制台 | 生产可观测性 |
| ⭐⭐⭐⭐ | 把 `IChatModel` 换成 `Microsoft.Extensions.AI` 的 `IChatClient`，再迁移到 **Microsoft Agent Framework**（`AsHarnessAgent`），对比你写的循环与它的差距 | 从"会写 Harness"到"会选 Harness" |

> 提醒：做到 ⭐⭐ 之后再看 MAF 的 `AsHarnessAgent`，你会突然看懂它每个 Provider 在防什么；
> 做到 ⭐⭐⭐ 之后，再考虑自研工业领域中间件（硬护栏 / 审计 / 评测）——底座仍然建议用 MAF。

---

## 6. 已知边界（刻意留白）

- 流式输出已支持 OpenAI 兼容 SSE；CLI 目前把增量直接打印，Desktop 把增量合并到同一消息气泡；`HttpClient` 超时 180s 保护。
- 命令执行的"权限询问"仅终端/Desktop 交互；`--prompt` 非交互模式下所有 `ask` 一律拒绝（安全默认）。
- `bash` 未做 OS 级沙箱，只有权限规则 + 超时 + 工作目录限制；高风险场景请在容器/WSL 中运行。
- 仅支持 OpenAI 兼容 Chat Completions（不支持 Anthropic Messages / Responses API）。
- 桌面端是"学习用工作台"，不是完整 IDE：没有文件树、文件编辑、LSP、插件系统、分享链接；这些属于 OpenCode/Octopus 的产品层，不影响 Harness 学习。
- AwAUI 桌面端目前支持鼠标/键盘基础交互；流式输出、基础 Markdown 与 Terminal 控件已接入。Terminal 面向用户手动输入，复用工作区根目录但不走 Agent 权限弹窗；命令只在用户主动执行时运行。
- 偏好设置中“工作树”“新会话启动位置”目前只做持久化占位，未改变实际 Git 工作树；语言已接入真实多语言切换；其余设置项均已接入真实行为。
- 模型设置写入 `opencode-net.json`；若环境变量 `OPENCODE_MODEL` / `OPENAI_BASE_URL` 存在，它们仍优先覆盖配置文件。API Key 只读取环境变量，不写入配置文件。

---

## 7. 目录结构

```
opencode-dotnet/
├─ OpenCodeNet.slnx
├─ opencode-net.example.json      # 配置样例
├─ src/
│  ├─ OpenCodeNet.AwaUI.AntDesign/   # Ant Design 6 + X 组件库（31 组件 + Token + 深浅主题）
│  │  ├─ Components/              # 17 个 Ant Design 6 基础组件
│  │  ├─ Components/X/            # 14 个 Ant Design X AI 对话组件
│  ├─ OpenCodeNet.Core/           # 零依赖核心库
│  │  ├─ Chat/                    # 消息模型、IChatModel
│  │  ├─ Providers/               # OpenAI 兼容实现
│  │  ├─ Tools/                   # 接口 + 6 个内置工具 + glob/路径
│  │  ├─ Permissions/             # 权限规则与决策
│  │  ├─ Agents/                  # build/plan 定义与提示词
│  │  ├─ Loop/                    # AgentLoop、事件
│  │  ├─ Sessions/                # 会话模型与 JSON 存储
│  │  ├─ Services/                # AgentService / ModelService / SessionService
│  │  ├─ Protocol/                # EventEnvelope / EventCatalog
│  │  └─ Config/                  # opencode-net.json / AGENTS.md
│  ├─ OpenCodeNet.Cli/            # OpenCode 风格子命令 + 终端 REPL（Program.cs）
│  ├─ OpenCodeNet.Client/         # HttpClient SDK（server/agent/model/session/event/config/debug）
│  ├─ OpenCodeNet.Persistence/    # SQLite 运行事件存储（inbox / doorbell / event log / archive）
│  │  └─ Generated/               # codegen events 生成的事件常量与 upcaster 骨架
│  ├─ OpenCodeNet.Server/         # ASP.NET Core Minimal API + SSE（ServerApp.cs / ServerEventBus.cs）
│  └─ OpenCodeNet.Desktop/        # AwAUI 桌面端
│     ├─ Views/                   # MainPage.awaui + MainPage.awaui.cs（组合根）
│     ├─ Components/              # 12 个组件，每个组件配套 .awaui.css（组件级作用域）
│     ├─ ViewModels/              # MainViewModel.cs + ChatLine.cs + TerminalLine.cs + 目录模型
│     ├─ Services/                # OpenCodeAccountStore / ProviderCredentialStore / OpenCodeFreeClient / ProtocolRegistrar / OpenCodeCallbackSink（账号、凭据、免费模型与协议回调）
│     ├─ ThemeCatalog.cs          # 11 套 OpenCode 主题色板（--aw-* / --ant-* 全局 token）
│     ├─ WindowMenu.cs            # 主窗体原生菜单栏（文件/编辑/查看/帮助）与窗口受控
│     └─ Program.cs + DesktopSettings.cs + ProviderCatalog.cs + UiText.cs + MarkdownRenderer.cs + TerminalRunner.cs
├─ schemas/run-events.json        # 事件 schema 单一事实源
├─ schemas/generated/             # 多语言生成结果（events.ts / events.py / C# contract）
├─ schemas/fixtures/              # 跨语言 validator 一致性测试夹具
├─ docs/SCHEMA_GOVERNANCE.md      # 跨语言 schema 治理规范
├─ tests/                         # 7 个 OpenCodeNet.*.Test 项目 + OpenCodeNet.Testing 公共辅助，共 514 个 xUnit 测试；全量对齐清单见 docs/TEST_PARITY.md
│   ├─ OpenCodeNet.Testing/       # 公共测试辅助（TempDir）
│   ├─ OpenCodeNet.Core.Test/     # 296：工具/权限/循环/会话/v2 inbox/Code Mode/配置/Provider/身份/MCP/媒体/Job/Space·Project·VCS + T1 边界补强（Config/搜索补丁/inbox/权限规则/SpaceStore/ProviderPolicy/SessionStore/SessionRunCoordinator/Provider 模型鉴权重试）+ T4 终端域（ShellScan/ShellParse/BashTool/PtyProtocol）
│   ├─ OpenCodeNet.Server.Test/   # 27：ACP/WebSocket/双向权限表单/StructuredRuntimeBackends + T2 真实 Kestrel 端点面/SSE 流
│   ├─ OpenCodeNet.Cli.Test/      # 98：CLI 管理命令/媒体与 mini/Job/Space·Project·VCS 命令 + T3 Extended/Management/Enterprise·CodeMode/Generate 全命令边界
│   ├─ OpenCodeNet.Client.Test/   # 0：SDK 测试骨架（T7 补齐上游 28 文件）
│   ├─ OpenCodeNet.Persistence.Test/ # 36：SQLite/归档/压缩/schema/压力/兼容性/validator 一致性 + T2 StructuredDatabase 事务/CRUD/序列边界
│   ├─ OpenCodeNet.Desktop.Test/  # 46：账号/偏好/Markdown/目录/斜杠命令 + T3 主题/供应商/菜单/命中测试/国际化/设置版本边界
│   └─ OpenCodeNet.AwaUI.AntDesign.Test/ # 11：自绘组件库 + T3 主题辅助/Ant Design X 内容块/CSS 契约
├─ scripts/fake-openai-server.py  # 离线演示用假模型服务（支持非流式 + SSE 流式）
└─ demo-workspace/                # 演示工作区（hello.txt / AGENTS.md / 配置）
```

## 相关规范

- [设计总览与第一版 Road Map](docs/ROADMAP.md)（第一版完整迁移 `origin/dev` 全部能力的分批计划与依赖拓扑，含 Phase H 插件体系 .NET 原生重设计）
- [插件体系 .NET 原生重设计](docs/PLUGIN_DOTNET_DESIGN.md)（Phase H 详稿：强类型 SDK / AssemblyLoadContext 隔离 / 显式权限 / 22 能力域 / 迁移策略）
- [OpenCode `origin/dev` 全量对比表](docs/origin-dev-parity.md)
- [包级未实现功能清单（除 `client` 外）](docs/PACKAGE_PARITY.md)（逐 `packages/*` 核对 `codemode` / `util` / `protocol` / `plugin` / `plugin-browser` / `simulation` 等未实现与部分实现模块）
- [跨语言 Schema 治理规范](docs/SCHEMA_GOVERNANCE.md)
