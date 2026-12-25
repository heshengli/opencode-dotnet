# OpenCodeNet ↔ OpenCode `origin/dev` 包级功能对齐清单（除 `client` 外）

> 参考基线：`opencode-src` 分支 `dev`（`8d3fd1b49f`，package.json `2.6.7`）。
> 口径：逐 `packages/*` 核对上游源码模块与本地 `src/OpenCodeNet.*` 的实现现状，列出**未实现 / 部分实现**功能。
> 编制日期：2026-12-25。最近更新：2026-12-25。本地基线：`v0.4.59`（997 项 xUnit 测试通过，`docs/TEST_PARITY.md` T0–T4 完成；包级实现见 §2）。
>
> 状态图例：✅ 已实现（语义等价）｜🟡 部分实现（有骨架/子集，缺完整能力）｜⬜ 未实现（本地无对应）。

---

## 1. 总览：11 个包规模与实现度

| 包 | 上游源码 | 上游测试文件 | 本地对应 | 实现度 |
|---|---|---|---|---|
| `core` | 628 文件 / 128,391 行 | 431 | `Core` + `Persistence` + `Server` 大部 | 🟡（详见 `ROADMAP.md` 3.1/3.2 的 19 项核心缺口） |
| `cli` | 125 文件 / 13,966 行 | 60 + 3 内联 | `Cli`（业务命令已对齐 T3） | 🟡（TUI 交互界面与系统服务未实现） |
| `codemode` | 15 文件 / 4,115 行 | 11 | `OpenCodeNet.Codemode`（11 文件，独立项目） | 🟢（OpenAPI spec+runtime、BM25 检索、静态扫描、TS 类型生成与运行时全量实现，仅 psychoscript 层 warmup/SessionBinding/trim 无对应） |
| `util` | 68 文件 / 6,669 行 | 7 + 18 内联 | `OpenCodeNet.Util`（19 文件，独立项目） | 🟢（跨进程文件锁、QR 编码、npm 包解析、OTLP 日志、依赖图层节点图、媒体提及与会话轮次等全量实现，147 项边界用例） |
| `protocol` | 51 文件 / 6,204 行 | 6 | `OpenCodeNet.Protocol`（9 文件，独立项目） | 🟢（214 endpoints / 41 组契约目录、47 错误目录、中间件布局、OpenAPI 3.0 生成、Simulation 握手/RPC、OpenApi 稳定化脚本，70 项边界用例） |
| `schema` | 117 文件 / 8,930 行 | 23 | `Persistence` schema 代码生成与 validator | 🟡（治理链已有；Zod 定义未逐一映射） |
| `server` | 73 文件 / 8,233 行 | 75 | `Server`（约 20 个端点组） | 🟡（配对/RPC/PTY socket/middleware/workerd 缺） |
| `simulation` | 13 文件 / 2,241 行 | 9 | 无 | ⬜（完全未实现） |
| `plugin` | 67 文件 / 4,213 行 | 1 | `OpenCodeNet.Plugin`（7 文件，独立项目） | 🟡 **待 .NET 原生重设计**（现为 Node ESM/Effect-TS 语义移植，66 项边界用例；与「零 Node 运行时依赖」冲突，已列入 `ROADMAP.md` Phase H + `docs/PLUGIN_DOTNET_DESIGN.md`：新建强类型 Sdk + `AssemblyLoadContext` 隔离 + 显式权限 + 22 域原生化，替换 TS 语义模拟层） |
| `plugin-browser` | 19 文件 / 6,508 行 | 11 | `OpenCodeNet.PluginBrowser`（22 文件，独立项目） | 🟡（44 RPC 操作、权限/出站/预览路径/工作区安全、线协议、隧道/代理/连接状态机、流多路复用纯算法与 server/client mux 运行时、HTTP 目标解析、真实 TCP 隧道池与 browser skill 全量实现，188 项边界用例；WebSocket 宿主适配与 `connection.ts` 连接驱动未落地） |
| `client` | — | 28 | `Client` | 本清单按要求排除 |

> 汇总：上游 10 个非客户端包共 **1,176 个源码文件 / 189,470 行**；`codemode` / `util` / `protocol` 3 个包已 🟢 全量实现，`plugin` / `plugin-browser` 已按独立项目落地核心契约与安全/状态机（🟡），仅 `simulation` 完全未实现，其余 4 个为不同程度的部分实现。

---

## 2. 重点包逐一清单（用户点名）

### 2.1 `@opencode/codemode`（15 文件 / 4,115 行）

已拆分为独立项目 `OpenCodeNet.Codemode`，用 **Jint + Acornima** 实现受控 JS 沙箱、命名空间目录、BM25 `search()`、hooks、快照/挂起恢复、durable 工具、`agent()`/`llm()` 扩展、OpenAPI 工具生成与执行、静态扫描准入与 TS 类型生成；配套 `OpenCodeNet.Codemode.Test` 边界用例。仅 psychoscript 引擎层的 `warmup` / `SessionBinding` / `trim` 在 Jint 下无对应概念：

| 上游模块 | 行数 | 功能 | 本地实现 | 状态 |
|---|---|---|---|---|
| `codemode/openapi/spec.ts` | 725 | OpenAPI 3.x 规范解析与可表示性裁剪 | `CodeModeOpenApi.FromSpec`（方向性投影、请求体扁平化、字段冲突消解、认证/传输拒绝与跳过原因） | ✅ |
| `codemode/openapi/runtime.ts` | 331 | OpenAPI 操作经 `HttpClient` 执行 | `CodeModeOpenApi.InvokeAsync`（path/query/header/body 绑定、认证解析、50 MiB 上限、1024 字符错误体截断） | ✅ |
| `codemode/openapi/index.ts` / `types.ts` | 132 / 106 | `fromSpec()` 将 OpenAPI 操作转为 CodeMode 工具 | `CodeModeOpenApi.GeneratedTool` / `FromSpecResult` / `AuthContext` / `Credential` | ✅ |
| `codemode/tool-runtime.ts` | 1,088 | 工具目录 **BM25 加权检索**（`searchSignature`、字段名加权、短名偏好、词索引缓存）、`toolExpression` 命名空间路径解析、`Hooks`、`Unlisted` | `CodeModeToolRuntime`（字段加权 BM25、前缀匹配、词干化、只读索引 `CodeModeToolIndex`），已接入 `CodeModeRuntime.Search` 内置函数；`CodeModeCatalogBuilder` 提供签名/路径表达式 | ✅ |
| `codemode/scan.ts` | 386 | `scanTools` / `scanProgram` 静态提取 `tools.<path>` 引用，拒绝动态下标、别名传递与语法错误 | `CodeModeScan.ScanTools` / `ScanProgram`，并经 `CodeModeRuntime.Admit` 接入执行准入 | ✅ |
| `codemode/tool-schema.ts` | 333 | `jsonSchemaToTypeScript` / `toTypeScript`、`inputProperties`、`decodeInput/Output`、Effect Schema 编码边界处理 | `CodeModeToolSchema`（`JsonSchemaToTypeScript`、`InputProperties`、`InputTypeScript`/`OutputTypeScript`、`SearchWords`） | ✅ |
| `codemode/codemode.ts` | 654 | `compile` / `warmup`（进程级预热 ~35ms）、`SessionStore` / `SessionBinding` / `TrimOptions`、执行限制与快照字节序列化 | `CodeModeRuntime`/`CodeModeSnapshotStore`/`CodeModeSuspension`/`CodeModeLimits` 已覆盖沙箱、快照/挂起恢复与限制；`warmup`/`SessionBinding`/`trim` 属 psychoscript 引擎层，在 Jint 下无对应 | 🟡 |
| `codemode/tool.ts` / `extension.ts` / `namespace.ts` / `diagnostic.ts` / `tool-error.ts` / `tools.ts` | 192 / 59 / 24 / 32 / 11 / 6 | 工具/扩展/命名空间/诊断契约 | `CodeModeModels` / `CodeModeToolBridge` / `CodeModeAgents` 覆盖主要契约 | ✅ |

### 2.2 `@opencode/util`（68 文件 / 6,669 行）

已拆分为独立项目 `OpenCodeNet.Util`（19 个源文件），配套 `OpenCodeNet.Util.Test`（147 项边界用例，全部通过）。C# 无 Effect 运行时，图层节点图与异步互斥以等价的确定性拓扑编译 + `SemaphoreSlim` 实现；运行时导入 `/bun/node/workerd` 分支为 JS 运行时专属，无对应概念：

| 模块 / 文件 | 行数 | 功能 | 本地实现 | 状态 |
|---|---|---|---|---|
| `cross-spawn-spawner.ts` | 709 | 跨平台 spawn、进程组退出钩子、强制 kill 超时、捕获期限、信号类 | `AppProcess.RunAsync`（`ProcessStartInfo`、输出字节上限、超时 kill、退出码断言 `RequireSuccess`/`RequireExitIn`） | ✅ |
| `npm.ts` | 602 | `Npm.Service`：registry/本地/ Git/ URL 包解析、`installs` / `cacheKey` / `isInstallablePackage`、安装失败类型 | `NpmUtil`（`Parse`/`CacheKey`/`Installs`/`Follows`/`GitSlug`/`Registry`/`AddAsync` 经 `npm` CLI 与文件锁） | ✅ |
| `effect/layer-node.ts` | 556 | Effect 依赖图层节点图、tag/replacement/编译与测试层替换 | `LayerNode.Compile`（拓扑排序、循环检测、tag、replacement 覆盖、异步 release 钩子） | ✅ |
| `flock.ts` / `effect-flock.ts` | 365 / 327 | 跨进程文件锁与 Effect 封装 | `FileLock`（原子获取、stale 宽限、超时重试）与 `AsyncFlock`/`AsyncFlockRegistry` | ✅ |
| `qr.ts` | 323 | ISO/IEC 18004 QR 编码、SVG/Unicode 终端渲染（配对码用） | `QrCode`（GF(256) Reed-Solomon、版本/掩码选择、SVG 与半块 Unicode 渲染） | ✅ |
| `process.ts` | 270 | `AppProcess` 服务、输出字节上限采集、abort 等待、退出码断言 | `AppProcess` + `AppProcessException` + `RunOptions`（`MaxOutputBytes`/`Timeout`/`CancellationToken`） | ✅ |
| `fs-util.ts` | 271 | 文件系统工具（原子写、安全删除等） | `FileSystemUtil`（`FindUp`/`Up`/`GlobUp`/`Scan`/`WriteWithDirs`/`WriteJson`/`MimeType`/`WindowsPath`） | ✅ |
| `media.ts` | 233 | 会话资产类型/扩展名/MIME 与文本提及解析 | `Media`（`AssetMime`/`AssetType`/`MentionedAssets`/`NetworkPath`/`FileUrlPath`/`PathFlavor`） | ✅ |
| `observability/logging.ts` / `otlp.ts` / `observability.ts` / `tracing.ts` / `shared.ts` | 179 / 91 / 57 / 9 / 8 | OTLP 日志与追踪导出、资源属性 | `Observability`（`FormatLine`/`Trim` 跨进程锁、`ParseHeaders`/`ParseResourceAttributes`/`Resource`/`LogsUrl`/`TracesUrl`/`RunId`） | ✅ |
| `patch.ts` | 384 | unified diff 解析、BOM 合并、`derive` 文件更新 | `PatchUtil`（`Parse`/`Derive`/`JoinBom`、渐进式空白匹配与 BOM 语义） | ✅ |
| `path.ts` / `glob.ts` / `bom.ts` / `binary.ts` | 190 / 38 / 46 / 30 | 路径规范化、glob、BOM、二进制检测 | `PathUtil` / `GlobUtil` / `BinaryUtil` / `Bom` | ✅ |
| `heap-snapshot.ts` / `activity-calendar.ts` / `artifact.ts` / `global.ts` / `global-roots.ts` / `npm-config.ts` / `session-mention.ts` / `session-title-fallback.ts` / `session-turn.ts` / `text-boundary.ts` / `retry.ts` / `duration.ts` / `uuid.ts` / `hash.ts` / `base64.ts` / `encode.ts` / `execute-output.ts` / `process-signal.ts` / `open.ts` / `no-timeout-fetch.ts` / `abort.ts` / `go-models.ts` / `record.ts` / `teardown.ts` / `runtime-import.ts` | 合计 ~1,500 | 诊断/活动日历/产物/全局根/会话轮次/ mentions/文本边界/重试/编码等 | `ProcessDiagnostics` / `TextBoundary` / `Artifact` / `GlobalPaths` / `SessionUtil` / `RetryUtil` / `EncodeUtil` / `Hash` / `OpenUtil` / `Teardown` | ✅ |

### 2.3 `@opencode/protocol`（51 文件 / 6,204 行）

上游是**类型化 HTTP/RPC 协议契约层**，本地已提炼为独立项目 `OpenCodeNet.Protocol`（9 文件），以静态契约目录 + OpenAPI 生成 + 仿真协议等价覆盖：

| 模块 / 文件 | 行数 | 功能 | 本地对应 / 状态 |
|---|---|---|---|
| `groups/*`（43 个契约组） | ~3,900 | 全部 214 个 `HttpApiEndpoint`（method / path / operationId / group / summary / 声明错误） | `EndpointCatalog` + `EndpointCatalog.Data`（41 组、214 端点、路由匹配、`:param`/`*` 捕获、`experimental.` operationId） | ✅ |
| `errors.ts` + 组本地错误 | 398 | 43 个带标签领域错误 + `VcsInitNotSupportedError` / `WorktreeError` / `InstructionEntryValueTooLargeError` + `SimulationRequestError` | `ProtocolError` / `ProtocolErrorCatalog`（47 条，HTTP 状态与字段、`ToJson`/`FromJson`/`Create`） | ✅ |
| `api.ts` / `client.ts` | 267 / 127 | `makeApi` / `makeDefaultApi`、组名映射、`clientNamespace`、`deprecatedClientPaths`、omit 集、中间件放置与 OpenAPI 3.0 | `ProtocolApi` / `ProtocolGroup` / `GroupNames` / `ToOpenApiJson` | ✅ |
| `simulation.ts` + `simulation/{image,terminal}.ts` | 669 / 51 / 71 | `JsonRpc` / `Handshake` / `Frontend` / `Backend` / `UiRpcs` / `BackendRpcs` 前后端仿真协议 | `Simulation`（JSON-RPC 2.0 编解码、握手三阶段校验、能力集、工具注册/语义快照校验） | ✅ |
| `groups/event.ts` | — | `V2Event` / `EventSubscribeQuery` / `isOpenCodeEvent` / SSE | `EventProtocol` | ✅ |
| `middleware/{authorization,schema-error}.ts` | 6 / 7 | 协议组级中间件 | `ProtocolMiddleware`（服务键与允许错误） | ✅ |
| `script/openapi-parameters.ts` / `openapi-stabilize.ts` | 62 / 167 | 参数描述提升、匿名组件内容寻址稳定化 | `OpenApiScripts`（`LiftParameterDescriptions` / `StabilizeOpenApi`） | ✅ |

### 2.4 `@opencode/plugin`（67 文件 / 4,213 行）

> **⚠️ 重设计决策（Phase H）**：下表描述的 `OpenCodeNet.Plugin`（7 个源文件、66 项边界用例）是对 `host.ts` 的 Node ESM 语义移植，无法脱离 Node/Bun 加载执行真实插件，与「零 Node 运行时依赖」冲突。已决定**基于 .NET 10 原生重新设计**：新增 `OpenCodeNet.Plugin.Sdk` 强类型契约 + `AssemblyLoadContext` 隔离加载 + 显式权限门 + 22 能力域原生化，分 H1–H5 逐步替换下表旧层。详见 `docs/PLUGIN_DOTNET_DESIGN.md` 与 `docs/ROADMAP.md` Phase H。下表保留作旧层现状与迁移对照：

| 模块 / 文件 | 行数 | 功能 | 状态 |
|---|---|---|---|
| `effect/*`（21 文件） | ~900 | Effect 风格 `Plugin.define` 与 22 个能力切面钩子：agent / artifact / command / event / integration / mcp / model / permission / plugin / provider / push / reference / registration / rpc / session / shell / skill / storage / tool / vcs / websearch / worktree | 🟡（`PluginModel` 暴露 22 个切面 `HookBinder` / `TransformBinder` 与 Storage/Permission/Worktree 领域；Effect-TS 组合子无对应） |
| `promise/*`（25 文件） | ~1,800 | Promise 风格同套插件 API（面向第三方插件作者） | 🟡（`PluginDefinition.Define` / `PluginAdapter.PromisePlugin` 提供 sync/async setup + cleanup 契约） |
| `promise/adapter.ts` | 822 | Promise ↔ Effect 插件 API 双向适配 | 🟡（`PluginAdapter`：async setup 桥接、cleanup 追踪、RPC 错误映射、`Session.NotFoundError` 判别、`StreamSubscriptions` 与 `AdaptStream`） |
| `host.ts` | 203 | 插件入口解析（GUI/TUI/effect/promise entrypoints）、`packageID`、`package.json` 与 `plugin.toml` 清单读取、错误隔离 | ✅（`PluginHost`：Node 风格同步 ESM 解析、exports/main/扩展推断/自引用包、Psychoscript/legacy-cjs GUI、contract 2.x 排除、损坏 manifest 回退） |
| `runtime.ts` / `runtime-modules.ts` / `source.ts` / `source.{bun,node,package}.ts` | 52 / 116 / 66 / 71 / 52 / 13 | 插件运行时提供与加载、外部包过滤、bun/node/package 源解析 | 🟢（`PluginRuntime` 宿主模块提供与 foreign package 拒绝、`PluginSources` 源码指纹缓存与 watch） |
| `tui/context.ts` / `tui/{plugin,solid,index}.ts` | 573 / 14 / 19 / 2 | TUI 插件上下文与 Solid 渲染接入 | ⬜（Solid 渲染层无对应） |
| `app.ts` / `message.ts` / `permission.ts` / `storage.ts` / `worktree.ts` / `options.ts` / `rpc.ts` | ~100 | 顶层插件类型与选项 | ✅（`PluginApp` / `PluginOptions` / `PluginMessage` providerMetadata 投影 / `PermissionDomain` / `InMemoryStorageDomain` / `WorktreeDomain`） |

### 2.5 `@opencode/plugin-browser`（19 文件 / 6,508 行）

**核心契约、安全策略、状态机、流多路复用纯算法与 server/client mux 运行时、真实 TCP 隧道池已按独立项目 `OpenCodeNet.PluginBrowser` 落地**（22 个源文件、188 项边界用例）；WebSocket 宿主适配与 `connection.ts` 连接驱动未落地：

| 模块 / 文件 | 行数 | 功能 | 状态 |
|---|---|---|---|
| `tools.ts` | 561 | `BrowserTools.register`：浏览器工具注册、Playwright 风格输入规范化、wait 计划、脚本执行体包装 | 🟡（`BrowserTools`：`NormalizeAction` 别名/导航/扩展页拒绝、`WaitPlan`、`AsyncBody` + Acornima classic script `Compiles`、`Unmet`；Effect 工具注册未落地） |
| `rpc.ts` | 781 | Browser RPC 契约：`FailureCode`、`TabID`、扩展来源/loopback/URL glob 判定、文件与等待上限 | ✅（`BrowserRpc`：44 个 browser operations、Typed ID 正则、ExtensionOrigin/LoopbackAddress/MatchesURL、上限常量） |
| `machine.ts` | 731 | 机器侧浏览器会话与标签管理 | 🟡（`BrowserMachine`：Access / `ReconcileBrowserPermissions` / `IsGrant` / `SelectBrowserRule` / 超时常量；`BrowserConnectionMachine` 完整纯连接状态机已落地，25 项对账用例；连接驱动 I/O 未落地） |
| `egress-policy.ts` | 701 | 出站访问策略、扩展页拒绝、URL 通配符匹配 | ✅（`EgressPolicy`：SSRF/元数据/DNS rebinding、管理端口封禁、sticky DNS pin、hosts loopback 别名、`Wildcard`） |
| `connection.ts` | 635 | `BrowserConnection` 连接与生命周期 | ⬜ |
| `proxy.ts` / `proxy-machine.ts` | 533 / 55 | 浏览器代理与机器侧转发 | 🟡（`ProxyMachine` 读侧状态机 + `BrowserProxyHttp` hop-by-hop 头过滤 / URL 解析 / CONNECT 目标解析已实现；HTTP 连接池转发 I/O 未落地） |
| `stream-mux.ts` / `stream-wire.ts` | 1,275 / 328 | 浏览器流多路复用与线协议 | 🟡（`StreamWire` 10 字节帧头 + 9 帧类型 + 7 重置码、`StreamMuxConfig` 配置夹取、`StreamFrameScheduler` 单写者优先级/严格 round-robin/背压调度、`StreamMuxAlgorithms` 分片/credit/心跳判定、`ServerMux`/`ClientMux`/`MuxDuplex` 与 `InMemoryTransportPair` 完整 mux 运行时（信用窗口背压、FIFO 目标写入、半关闭、RESET、Ping/Pong、GOAWAY、文本帧协议失败、心跳；6 项端到端测试）已实现；真实 WebSocket 宿主适配未落地） |
| `files.ts` / `skill.ts` / `tunnel.ts` / `tunnel-host.ts` / `tunnel-machine.ts` / `preview-path.ts` / `wildcard.ts` / `workspace.ts` / `index.ts` | 209 / 97 / 197 / 121 / 194 / 31 / 23 / 19 / 13 | 文件上传、browser skill、隧道主机/机器端、预览路径、工作区映射、`Plugin.define` 入口 | 🟡（`BrowserFiles` / `BrowserSkill` / `BrowserTunnelHost.GlobalLimits` / `TunnelMachine` / `BrowserTunnelPool`（真实 TCP 隧道池，接入 `EgressPolicy` 与 `NetworkStream` 半关闭）/ `PreviewPath` / `Wildcard` / `Workspace` 已实现；`index.ts` 入口未落地） |

---

## 3. 其余 5 个非客户端包概要

### 3.1 `@opencode/core`（628 文件 / 128,391 行）

已实现底座之外的未实现域（与 `docs/ROADMAP.md` 3.1 一致）：

| 域 | 上游依据 | 状态 |
|---|---|---|
| 多 Location / 多目录架构与管理面 | `location*`、`/api/location*` | ⬜ |
| 集成系统（OAuth/key/external/command/env + attempt 状态机） | `integration.ts`、`/api/integration/*` | ⬜ |
| Form 表服务端、Command 命令系统、Reference 引用、Flag 开关、Voice 语音代理 | `form.ts` / `command.ts` / `reference.ts` / `flag.ts` / `voice.ts` | ⬜ |
| 本地 PTY / Persistent PTY + handoff | `pty/*`、`persistent-pty/*` | 🟡（仅 Pure `PtyProtocol`） |
| Push 通知系统（加密盒/消息格式/回复） | `push/*` | ⬜ |
| Shell 进程服务与权限扫描完整覆盖 | `shell/*` | 🟡（已有 `ShellScan`/`ShellParse`） |
| 完整 Session 端点面与 durable 恢复 | `session/*`（74 文件）、`specs/v2/session.md` | 🟡 |
| Gateway 模型发现、Provider Policy Console、`tool.use`/`mcp.use`/`skill.use` 钩子、Event 流架构、工具三值契约、Catalog.transform | `model/*`、`managed-policy.ts`、`specs/v2/*` | 🟡/⬜ |
| `machine`(17)、`database`(107)、`plugin`(120)、`config/plugin`、`oauth`(5)、`models-dev`(2)、`modal`、`wellknown`、`formatter`、`env-secret`、`kv`、`account`、`credential`、`artifact`、`blob-store`、`v1` 迁移器 | 同名 `core/src/*` | 🟡/⬜ |

### 3.2 `@opencode/cli`（125 文件 / 13,966 行）

业务命令已按 T3 对齐；未实现的是**交互式 TUI 与系统服务层**：

| 模块 | 功能 | 状态 |
|---|---|---|
| `run/{run,ui,noninteractive}.ts`、`ui/prompt.ts`、`ui/integration-picker.ts` | Solid/Ink 交互式终端 UI、提示输入与集成选择器 | ⬜（本地为桌面 GUI + 非交互 CLI） |
| `acp/*`（20 文件） | ACP 客户端/服务、能力协商、内容翻译、权限/ elicitation/ replay | 🟡（`Core/Acp` 有部分） |
| `services/*`（service、updater、port-owner、remote-tunnel、server-connection、web-ui、standalone、plugin-startup、retained-image 等） | 后台服务注册、自动更新、端口归属、远端隧道、Web UI | ⬜ |
| `commands/handlers/*`（acp、auth、debug、machine、mcp、plugin、service、session、pair、upgrade、uninstall、stats、reload 等） | 细粒度命令处理器 | 🟡（部分命令已迁移） |
| `photon-worker.ts`、`claude-folder-worker.ts`、`app-archive.ts`、`app-assets.ts`、`cpu-profile.ts`、`heap.ts`、`mini-host.ts`、`server-process.ts` | 图像 worker、Claude 目录导入、应用打包、性能诊断、mini 宿主 | ⬜/🟡 |

### 3.3 `@opencode/schema`（117 文件 / 8,930 行）

本地 `Persistence` 已有事件 schema 代码生成、跨语言契约与 validator 一致性测试，但**上游 117 个领域 Zod Schema 未逐一映射**为强类型契约：`config/*`（24 个子配置：agent/command/compaction/experimental/flag/formatter/identity/lsp/mcp/media/model/plugin/policy/provider/reference/shell/tool-output/warming/watcher/websearch/worktree）、`v1/*`（legacy 契约）、以及 `event-manifest` / `durable-event-manifest` / `server-event` / `session-*` / `location-event` / `mcp-event` / `lsp-event` / `vcs-event` / `worktree-event` / `workspace-event` / `installation-event` 等事件目录。状态：🟡。

### 3.4 `@opencode/server`（73 文件 / 8,233 行）

| 未实现模块 | 功能 | 状态 |
|---|---|---|
| `pairing.ts`、`auth.ts`、`remote-access.ts`、`cors.ts`、`content-headers.ts`、`request-site.ts`、`request-tracing.ts` | 设备配对（`/api/pair`、`/auth/connect/:code`）、鉴权、远端访问、安全头与请求追踪 | ⬜/🟡 |
| `handlers/{pty-socket,persistent-pty,persistent-pty-handoff,experimental/browser-tunnel,form,command,reference,flag,push,voice,integration,blob,artifact,plugin,skill,migration,rpc,machine,location}.ts` | 对应未实现协议组的 HTTP/WebSocket 处理器 | ⬜ |
| `middleware/{etag,authorization,defect-response,form-location,session-location,schema-error}.ts`、`range.ts`、`event-feed.ts` | 中间件、HTTP Range、事件流 | 🟡/⬜ |
| `workerd.ts`、`workerd-machine-link.ts`、`process.ts`、`service-status.ts` | Cloudflare workerd 承载与机器链路 | ⬜ |

### 3.5 `@opencode/simulation`（13 文件 / 2,241 行）

**完全未实现**：前端渲染器与语义（`frontend/{renderer,semantics,actions,simulation,server}.ts`）、后端（`backend/{openai,network,simulated-provider}.ts`）、录制回放（`recording.ts`）、控制服务（`control-server.ts`）、清单与协议（`manifest.ts`、`protocol/index.ts`）。状态：⬜。

---

## 4. 依赖顺序建议（若后续按包推进）

1. **`util` 底座**：文件锁 `flock`、进程组 `cross-spawn-spawner`、`npm` 包解析 → 被 `plugin` / `core` 复用。
2. **`schema` + `protocol`**：先补齐强类型契约与 `errors.ts` 目录，作为 Server/Client 的共同语言。
3. **`plugin`（按 Phase H 重设计，不沿用 Node 语义移植）**：`OpenCodeNet.Plugin.Sdk` 强类型契约 + `AssemblyLoadContext` 宿主 + 权限门 + 22 域适配器 → 是 `plugin-browser` 与其他插件的前提；H1/H2 应优先于 Phase A 启动以尽早切断 Node 运行时依赖。
4. **`plugin-browser`**：依赖 plugin 宿主 + protocol 的 `browser-tunnel` 组 + util 的出站/流控能力。
5. **`codemode` 增量**：OpenAPI→工具、`tool-schema` 的 `jsonSchemaToTypeScript`、`scanTools`、`BM25` 检索。
6. **`simulation`**：独立测试/仿真工具链，优先级最低，可按产品需要裁剪。

> 说明：`core` / `cli` / `server` 的未实现域已在 `docs/ROADMAP.md`（Phase A–G）与 `docs/TEST_PARITY.md` 中给出分批落地计划，本清单侧重**包级模块视角**，尤其补全此前覆盖较少的 `codemode` / `util` / `protocol` / `plugin` / `plugin-browser` / `simulation`。
