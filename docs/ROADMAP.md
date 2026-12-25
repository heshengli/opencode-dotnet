# OpenCodeNet 设计总览与第一版 Road Map

> 参考基线：`opencode-src` 分支 `dev`（`8d3fd1b49f`，package.json `2.6.7`）。
> 本文件口径：**第一版（V1）= 完整迁移 OpenCode `origin/dev` 的全部能力**，客户端页面 UI 跳过（沿用自绘 AwAUI 桌面端）。
> 编制日期：2026-12-24。最近更新：2026-12-25。当前基线：`v0.4.58`（997 项 xUnit 测试通过）。

---

## 1. 目标、口径与版本规则

### 1.1 第一版定义

"完整迁移全部能力"以**上游 43 个协议组 + 9 个 `specs/v2` 规格 + `packages/core/src` 顶层模块**为验收边界，达到功能与协议等价（非逐行照搬 TS）：

- 每个上游协议组的端点路径、payload、事件语义在 OpenCodeNet 有对应实现；
- 每个 `specs/v2` 规格的契约语义有落地；
- 工具面、会话 v2、Code Mode、权限/ACP、Provider、身份、后台作业、管理面全部对齐；
- **不做**：复刻上游 Web/TUI 客户端 UI（桌面端继续用自绘 AwAUI + `.OCN` 主题）。

### 1.2 版本规则（沿用项目约定）

- 三段式 `vMAJOR.MINOR.PATCH`，单一来源 `VERSION`；
- 默认提交只递增 PATCH，前两位 `MAJOR.MINOR` 由作者控制；
- 只做本地 Git 提交，不推送；
- 本 Road Map 的每个批次对应一个 PATCH 递增，第一版全部落定后是否升 `1.0.0` 由作者决定。

### 1.3 现状快照（v0.4.58）

> **重要口径校正**：本 Road Map 的 Phase A–G 编制于 `v0.4.43`。此后 `v0.4.44 ~ v0.4.58` 实际推进的是另一条主线——**单元测试全量对齐 T0–T4**（`docs/TEST_PARITY.md`，266→514）+ **包级拆分与实现**（`docs/PACKAGE_PARITY.md`，`codemode`/`util`/`protocol`/`plugin`/`plugin-browser` 独立项目，514→997）。因此 **Phase A–G 除其中零散纯算法被顺带实现外，尚未正式启动**；下表与第 3 节仍按"第一版终态缺口"描述，作为 Phase A–G 的待办边界。

| 维度 | 状态（v0.4.58） |
|---|---|
| 包级实现 | `codemode` / `util` / `protocol` 🟢 全量；`plugin` / `plugin-browser` / `core` / `cli` / `schema` / `server` 🟡；`simulation` ⬜ |
| xUnit 测试 | **997 项全通过**（Core 296 / PluginBrowser 188 / Util 147 / Cli 98 / Plugin 66 / Protocol 70 / Desktop 46 / Persistence 36 / Server 27 / AwaUI 11 / Codemode 12 / Client 0），0 警告 0 错误 |
| 协议组 / specs/v2 | `OpenCodeNet.Protocol` 已落地 41 组 / 214 端点的**契约目录与 OpenAPI**，运行期 Server 端点仍约 20 组；Phase A–G 的 19 项核心缺口见 §3.1 |
| 插件体系 | 现有 `OpenCodeNet.Plugin` 为 Node ESM/Effect-TS 语义移植，**需基于 .NET 原生重设计**（见 Phase H + `docs/PLUGIN_DOTNET_DESIGN.md`） |

> 结论：核心「工具 + Agent 循环 + 会话 v2 + Code Mode + 身份 + 管理面骨架 + 5 个独立包」已成体系；缺口集中在**Phase A–G 的端点面/多 Location/终端 PTY/Push/外部集成**、**`simulation` 包**，以及**插件体系的 .NET 原生重构（Phase H）**。

---

## 2. 设计原则

1. **纯 .NET 10 托管，零 Node / Bun 运行时依赖**
   - Code Mode 用 `Jint` 纯托管解释器替代 `node:vm`；
   - 交互式终端用 `Windows ConPTY` / `Unix openpty` 的 P/Invoke 替代上游外置 `opencode-pty` Bun 守护进程；
   - 唯一会涉及 Node 的场景是「用户项目自身的命令」，那是被执行的外部命令，不是运行依赖。

2. **单向依赖、增量叠加**
   - 四块及所有新增能力**依赖已铺好的底座**（`ServerEventBus` / `EventCatalog`、`StructuredDatabase.kv` + 33 表、`JobService`、`SessionInbox`/`SessionRunCoordinator`、`VcsPatch`/`VcsService`、`CodeModeSuspension`、`PermissionService`/`AcpElicitation`、`WebSocketEventHub`）；
   - **不反向侵入**已实现功能；新增能力均可通过向前兼容的端点/字段扩展接入（如 `/api/info` 增 `capabilities`、`EventCatalog` 增事件类型）。

3. **分层结构**
   ```
   Core（能力域，UI 无关）
     ├─ 基础：Persistence / Protocol / Config / Permissions / Providers / Identity
     ├─ 执行：Loop / Sessions / Agents / Tools / Codemode / Mcp / Jobs / Media
     ├─ 管理面：Spaces / Projects / Vcs / Location / Command / Form / Reference / Flag
     └─ 外设：Pty / PersistentPty / Push / Snapshot / Integration / Voice / Shell
   Server（ASP.NET Core Minimal API：/api/* + /api/event SSE + /ws）
   Cli / Client / Desktop（消费层；Desktop 仅自绘 UI，不做业务）
   ```

4. **单一持久化真源**：`StructuredDatabase`（SQLite WAL，33 表 + 24 索引 + 80 迁移 ID），新增表走 `DatabaseMigrationRunner` 增量迁移。

5. **桌面端约定不变**：`WindowDecorations.None` 自绘标题栏/菜单、托盘常驻、主题全部受控、`.OCN` 图标、`@onclick` 原生 `<div>` 自定义按钮、遮罩禁用 `@onclick` 关闭。

---

## 3. 能力边界与真实缺口（全量盘点）

此前 `docs/origin-dev-parity.md` 把剩余项概括为 `persistent-pty / push / instance / Snapshot`，属粗粒度。按协议组逐项核对后的**真实缺口总清单**如下。

### 3.1 核心必补（影响端到端对等，19 项）

| # | 缺口 | 上游依据 | 本地现状 |
|---|---|---|---|
| 1 | 多 Location / 多目录架构与管理面 | `location.ts`、`location-{lifecycle,services,service-map}.ts`、`/api/location*` | 仅 `ProjectService.Resolve(directory)` |
| 2 | 集成系统（OAuth/key/external/command/env 连接 + attempt 状态机） | `integration.ts`、`/api/integration/*`（12 端点） | 无 |
| 3 | Form 表服务端与端点 | `form.ts`、`/api/form`、`/api/session/:id/form/*` | 仅 `AcpElicitation`/`QuestionTool` |
| 4 | Command 命令系统（自定义命令注册与解析） | `command.ts`、`/api/command`、`parseArguments` | 仅硬编码斜杠命令目录 |
| 5 | Reference 引用管理 | `reference.ts`、`/api/reference` | 无 |
| 6 | Flag 特性开关 | `flag.ts`、`/api/experimental/flag` | 无 |
| 7 | Voice 语音会话代理 | `voice.ts`、`/api/experimental/voice/*` | 无 |
| 8 | 本地 PTY（非 persistent） | `pty.ts`、`/api/pty/*`（7 端点） | 无（仅 `TerminalRunner` 非 PTY） |
| 9 | Persistent PTY（持久终端 + handoff） | `persistent-pty.ts`、`/api/experimental/persistent-pty/*`（11 端点） | 无 |
| 10 | Push 通知系统（加密盒/消息格式/回复） | `push.ts`、`specs/v2/push.md`、`/api/experimental/push/*` | 无 |
| 11 | Shell 进程服务与命令解析/扫描 | `shell.ts`、`shell/{parse,scan,permissions}*`、`/api/shell*` | 仅 `BashTool` 直接执行 |
| 12 | 完整 Session 端点面与 durable 恢复 | `session.ts`（~40 端点）、`specs/v2/session.md` | 约 15 个端点 |
| 13 | Gateway 模型发现 | `specs/v2/gateway-model-discovery.md` | 无 |
| 14 | Provider Policy Console 策略与 `tool.use`/`mcp.use`/`skill.use` 钩子 | `specs/v2/provider-policy.md`、`managed-policy.ts` | 仅基础语句引擎 |
| 15 | Event 流架构对齐（每连接 4096 dropping queue、15s 心跳、完整事件目录） | `specs/v2/event-stream-architecture.md` | 单 Channel DropOldest + 9 类事件 |
| 16 | 工具契约对齐（三值 `output/content/metadata`、codec、Scope 注册、`execute.after`） | `specs/v2/tools.md` | `ToolResult(Output, IsError)` |
| 17 | 部分覆盖端点补齐（credential/provider/permission/fs/mcp/plugin/skill/worktree/websearch/blob/media/message/debug.location） | 各协议组 | 各有工具/存储，缺 REST 端点 |
| 18 | Server 配对（`/api/pair`、`/auth/connect/:code`）、`rpc`、`migration.v1` | `server.ts`、`rpc.ts`、`migration.ts` | 无 |
| 19 | Catalog 变换生命周期（`Catalog.transform` 重放） | `specs/v2/catalog-config-plugin-lifecycle.md` | 无 |

### 3.2 辅助可选（细节/实验/基础设施，按产品优先级裁剪）

`browser-tunnel`、`formatter`、`file-retention`、`shared-cache`、`repository-cache`、`console-access` 通用访问器、`wellknown`（`/.well-known/opencode`）、`v1/config` 迁移器、`pdf` 密码检测、`modal.com` 模型发现、`location-activity`、`machine` ticket/link、`identities` Not-yet 项（per-consumer scope / 设备授权 / MCP headers / 401 刷新）、**Snapshot（Git 内容寻址树快照，parity 表 🟡）**。

> 说明：Snapshot 虽在 parity 表单独标 🟡，但从依赖拓扑看它是「会话 step 边界 + diff/restore」的增强能力，列入 Phase D 与 Location 架构一并落地。

---

## 4. 依赖拓扑与实现顺序

基于上游源码依赖图（无环），第一版按以下拓扑推进：

```
[已就绪底座] EventBus/KV/Job/Session/VcsPatch/CodeMode/Permission
        │
        ├─► Phase A 契约与端点面补齐（工具三值 / Event 流 / Session 端点 / Policy / Discovery）
        │
        ├─► Phase B 多 Location 架构（Location 管理面 + Command/Form/Reference/Flag + Shell 服务）
        │        │  （Location 是 D/C 的运行前置：Snapshot/FileMutation 由 Instance 图装配）
        │        ├─► Phase C 终端与 PTY（PTY + VT 仿真 → Shell 解析 → persistent-pty + handoff）
        │        ├─► Phase D Snapshot（影子 Git 仓库 + step 边界联动 + diff/restore）
        │        └─► Phase E Push（ECDH/HKDF/AES-GCM + KV + watcher + 端点）
        │
        └─► Phase F Instance / 服务发现（service.json + /api/info capabilities + 端口 + handoff 驱动）
                 │
                 └─► Phase G 外部集成与新兴能力（Integration / Voice / Pair / RPC / Catalog transform / 辅助）

[独立主线] Phase H 插件体系 .NET 原生重设计（见 docs/PLUGIN_DOTNET_DESIGN.md）
        H1 Sdk 契约 → H2 ALC 宿主与权限门 → H3 22 域适配器 + Server/CLI
                     → H4 迁移测试 → H5 清理 Node 语义旧层
        （H1/H2 可立即启动；H3 与 Phase A–G 逐域并行收敛）
```

**关键依赖判定**：
- `Location` 是 `Snapshot` 与 `persistent-pty` 的运行前置（前者由 Location 服务图装配，后者由 Location 级服务发现与 handoff 驱动）；
- `Push` 的端点挂在 `server.experimental` 组，依赖 `Session`/`Job`/`Form`/`Permission` 事件与 `Location` 服务映射；
- `persistent-pty` 的 handoff 依赖 `CodeModeSuspension`（已就绪）；
- `PTY`（本地交互终端）是 `Shell` 服务与 `persistent-pty` 的底座；
- 拓扑无环；`Instance ↔ persistent-pty` 的分层双向（client/cli 调 HTTP 端点，core 不 import 部署层）按 Phase F 对接 Phase C 闭环；
- **Phase H 与 Phase A–G 正交**：H1/H2 仅依赖已就绪底座，H5 完成后彻底切断对 Node/Bun 插件运行时的语义依赖；22 能力域的宿主适配器随 Phase B/E/G 对应服务就绪即接入（未就绪先 stub）。

---

## 5. 第一版分批 Road Map

> 版本号为建议 PATCH 递增序列；`MAJOR.MINOR` 由作者控制。每批均含：Core 实现 + Server 端点 + CLI（如适用）+ xUnit 测试 + 版本/文档同步 + 本地提交（不推送）。

### Phase A — 契约与端点面补齐（v0.4.44 ~ v0.4.46）

| 批次 | 范围 | 关键交付 |
|---|---|---|
| A1 | 工具契约 v2 + Event 流架构 | `ToolResult` 三值 `output/content/metadata`、input/output codec、Scope 化注册与 `execute.after`；`ServerEventBus` 每连接 4096 dropping queue、15s 心跳、`EventCatalog` 完整事件目录 |
| A2 | 完整 Session 端点面 | inbox/form/command/synthetic/shell/compact/wait/log/context/asset/diff/environment/view/interrupt/background/move/agent/model 端点；durable execution claim 启动恢复与 `sessions.log` 回放 |
| A3 | Provider Policy + Gateway Discovery + 部分覆盖端点补齐 | Console 管理策略与 `tool.use`/`mcp.use`/`skill.use` 钩子；`discovery: {format}` 拉取 `/v1/models`；credential/provider/permission/fs/mcp/plugin/skill/worktree/websearch/blob/media/message/debug.location 端点 |

**验收**：43 协议组中「已覆盖」升到 ≥ 20，「部分覆盖」的端点缺口清零至核心面；全量测试通过。

### Phase B — 多 Location 架构（v0.4.47 ~ v0.4.48）

| 批次 | 范围 | 关键交付 |
|---|---|---|
| B1 | Location 管理面 | `Location` / `LocationServiceMap` / `LocationLifecycle` / `LocationActivity` + `/api/location`、`/reload`、`/debug/location`、`/experimental/location/scratch`；端点支持 `location[directory]` 路由 |
| B2 | Command / Form / Reference / Flag / Shell 服务 | `CommandService`+`parseArguments`、`FormService`+`/api/form`、`ReferenceService`+`/api/reference`、`FlagResolve`+`/api/experimental/flag`、`ShellSelect`+命令解析/扫描基础 |

**验收**：`/api/location*` 与 B2 五个协议组端点齐备；为 Phase C/D 提供运行前置。

### Phase C — 终端与 PTY（v0.4.49 ~ v0.4.50）

| 批次 | 范围 | 关键交付 |
|---|---|---|
| C1 | 本地 PTY + 交互式 REPL + Shell 解析 | `Core/Pty/*`（Windows ConPTY / Unix openpty P/Invoke）、VT 解析 + 二维字符网格、原始按键转发与 `ResizePseudoConsole`/`TIOCSWINSZ`；`/api/pty/*` 与 `/api/shell/*`、`shell/parse`+`shell/scan` 权限分析；Desktop 终端支持交互式 REPL（先验证 AwAUI 原始键盘事件） |
| C2 | Persistent PTY + handoff | `Core/PersistentPty/*`（daemon 帧协议、所有权连接、6 态 `DaemonError` 幂等边界）、`PtyTicket`、`ServerHandoff` + `CodeModeTool.suspendAll`/`discardSaved`；`/api/experimental/persistent-pty/*`（11 端点）与 `session terminal` |

**验收**：`vim` / `top` / 交互式 REPL 可用；终端跨 Server 重启 handoff 存活；`pty` 与 `persistent-pty` 两协议组覆盖。

### Phase D — Snapshot Git 内容寻址树快照（v0.4.51）

- `Core/Snapshot/*` + `Core/Git/*`：影子仓库 `<data>/snapshot/<projectID>/<SHA1(worktree)>`、`--git-dir`/`--work-tree` 分离调用、无 refs 的 blob/tree/index 协议、`update-index -z --stdin` + `write-tree`、`pack-objects` 显式 oid；`KeyedMutex` + 临时 index 并发。
- 复用已就绪的 `VcsPatch`（10MB 预算、`chunksByFile`/`emptyPatch`/`countPatch`）。
- step 边界联动：`SessionEvent.Step.Started/Ended` 携带 `snapshot.*` 与 `files()`，`session.diff` 查询；`capture` best-effort 降级。
- 端点与 CLI：`/api/experimental/snapshot/*`、`snapshot capture/diff/restore`。
- parity 表 `Snapshot` 🟡 → ✅。

### Phase E — Push 通知系统（v0.4.52）

- `Core/Push/*`：`crypto.ts`（P-256 ECDH + HKDF-SHA256(salt=deviceID,info=context) + AES-256-GCM，12 字节 nonce、`box=12||ct||tag(16)`）、`list`（KV 四键 + `Semaphore(1)` 串行 + `experimental.push.updated`）、`sender`（2600 UTF-8 字节/200 码点契约裁剪、HTTPS POST/3 次重试/404·410 移除设备）、`watcher`（`permission.asked`/`form.created`/`session.step.started`/`execution.*` 事件驱动与 clear）。
- 复用 `StructuredDatabase.kv`、`JobService.Outstanding`、`PermissionService`/`AcpElicitation`、`WebSocketEventHub.PushMessageFactory`（已对齐 `push.md` envelope）。
- `/api/experimental/push/*`（10 端点），`specs/v2/push.md` 黄金向量互操作测试必过。
- parity 表 `push` ⬜ → ✅。

### Phase F — Instance / 服务发现（v0.4.53）

- 纠正 parity 描述：上游 `instance.ts` 是**按目录隔离的 DI 图编译**（对应 .NET `IServiceScopeFactory`/键控 DI），不是注册中心；"心跳"实为 `service.json` 每 5s 自驱逐轮询。
- `service.json`（0600：`{id,version,url,pid,password?}`）+ `GET /api/info` 增 `capabilities`/`instanceId`/`pid` + 健康探测 `pid` 判据与版本门禁 `decide()`；端口规则（Windows `0x7000` 映射避开 Hyper-V 保留段）。
- C2 服务发现与 Phase C 的 `PtyHandoff`（`OPENCODE_PTY_HANDOFF` 环境变量票据）对接闭环；`opencode service start/restart/status/stop` 落地为真实服务管理。
- parity 表 `instance` ⬜ → ✅。

### Phase G — 外部集成与新兴能力（v0.4.54 ~ v0.4.55）

| 批次 | 范围 | 关键交付 |
|---|---|---|
| G1 | Integration + Voice + Server 配对 | `/api/integration/*`（12 端点、五类连接方式 + attempt 状态机）、`/api/experimental/voice/*`（WebRTC/WebSocket 语音会话代理）、`/api/pair` + `/auth/connect/:code`、`/api/rpc/:rpcID/:method` |
| G2 | Catalog 变换 + 辅助可选 | `Catalog.transform` 重放生命周期、`migration.v1`、wellknown、formatter、file-retention、shared-cache、repository-cache、console-access、v1/config 迁移、identities Not-yet 项 |

**第一版收官判据**：43 个协议组全部达到「已覆盖」或经作者确认「有意裁剪」；9 个 specs/v2 语义对齐；parity 表无 🟡/⬜；全量 xUnit 测试通过；`docs/origin-dev-parity.md` 与 `README.md` 同步为 V1 完成态。

### Phase H — 插件体系 .NET 原生重设计（独立主线，见 `docs/PLUGIN_DOTNET_DESIGN.md`）

> **决策背景**：现有 `OpenCodeNet.Plugin` 忠实移植 `host.ts` 的 Node ESM 入口解析与 Effect-TS/Promise 编程模型，无法脱离 Node/Bun 加载执行真正的插件，与 §2.1「零 Node 运行时依赖」冲突。故**重新基于 .NET 10 原生设计**，以 `AssemblyLoadContext` + 强类型 SDK + 显式权限替代 TS 语义模拟。

| 批次 | 范围 | 关键交付 |
|---|---|---|
| H1 | Sdk 契约程序集 | 新增 `OpenCodeNet.Plugin.Sdk`：插件接口 `IOpenCodeNetPlugin`、`[Plugin]` 特性、22 能力域强类型接口、`PluginPermission`、清单模型与 API 版本门禁；无宿主实现、尽量零项目依赖 |
| H2 | ALC 宿主与权限门 | 重写 `PluginHost`/`PluginRuntime`/`PluginScope`：`PluginLoadContext`（collectible + 依赖白名单）、`PluginDiscovery`（清单校验 + 指纹缓存）、`PluginPermissionGate`（上下文裁剪 fail-closed）、异常隔离与热重载；旧 Node 语义类型标 `[Obsolete]` |
| H3 | 22 域适配器与接入 | `HostAdapterRegistry` 打通 ToolRegistry / ServerEventBus / CommandService / PermissionService / SessionInbox / StructuredDatabase / EgressPolicy；`/api/plugin`（list/reload/inspect/diagnostics）与 `opencode plugin list\|reload\|doctor`；`opencode-net.json` 增 `plugin` 段 |
| H4 | 迁移测试 | `OpenCodeNet.Plugin.Test` 改为真实 fixture 插件程序集测试（加载/卸载/热重载/权限拒绝/异常隔离/API 版本门禁/22 域注入对账）；旧 `host.ts` 语义用例归档后移除 |
| H5 | 清理旧 Node 层 | 移除 `[Obsolete]` 旧类型与 `PluginSources` Node 分支、`PromisePlugin`/`PsychoscriptGuiEntrypoint` 等 Node 专属概念；`PACKAGE_PARITY.md` §2.4 更新为 .NET 原生口径；`OpenCodeNet.PluginBrowser` 成果保持不变 |

**验收**：宿主运行期无任何 Node/Bun 进程依赖；真实 .NET 插件可加载/热重载/卸载；默认最小权限且越权 fail-closed；22 能力域注入对账全通过；`/api/plugin` 与 `opencode plugin` 可用；全量 xUnit 测试通过。

---

## 6. 关键技术决策与风险

| 决策点 | 选型 | 理由 / 风险 |
|---|---|---|
| JS 运行时 | `Jint`（已落地） | 纯托管，零 Node；已验证 |
| 交互式终端 | ConPTY（Win）/ openpty（Unix）P/Invoke + 托管 VT 解析 | 不照搬上游外置 Bun daemon；**前置风险**：需先确认 AwAUI 0.3.5 `<input>` 能否捕获原始 `ConsoleKey`，否则经 `WindowChrome` 的 `WM_KEYDOWN` 钩子转发 |
| Push 加密 | `HKDF.DeriveKey(SHA256, ikm: shared, salt: deviceID, info: context)` | 不可用 `ECDiffieHellman.DeriveKeyFromHash` 替代；公钥 65 字节未压缩点（非 SPKI DER）；必须通过 `push.md` 黄金向量 |
| Snapshot 仓库 | 影子 Git 仓库、无 commit/refs | 不可用 LibGit2Sharp 的 commit 流程；`-z` NUL 输出按字节解析；`restore` 为破坏性操作（checkout 先、删除后） |
| 多 Location 侵入 | 以 `location[directory]` 逐步替换单根 `ServerWorkspace` | 影响面最广，需保证现有单目录端点向后兼容 |
| Event 流 | 每连接独立 dropping queue 替代单全局 Channel | 对齐 `event-stream-architecture.md`，需保持 `/api/event` 现有 `types` 过滤兼容 |
| 插件宿主 | `AssemblyLoadContext`（collectible）+ 强类型 `OpenCodeNet.Plugin.Sdk` + 显式权限门（Phase H） | ALC 是依赖隔离与可卸载机制、**不是安全沙箱**；越权防护靠权限裁剪上下文 + 受限文件/网络适配器 + 用户授权；契约类型必须由宿主与插件共享同一份 Sdk 程序集，避免 ALC 类型冲突 |
| 版本节奏 | 每批一个 PATCH，本地提交不推送 | `MAJOR.MINOR` 与 V1 是否升 `1.0.0` 由作者决定 |

---

## 7. 关联文档

- `docs/PLUGIN_DOTNET_DESIGN.md`：Phase H 插件体系 .NET 原生重设计详稿（SDK/ALC/权限/22 域/迁移）；
- `docs/PACKAGE_PARITY.md`：包级未实现清单（11 个包逐模块状态）；
- `docs/origin-dev-parity.md`：逐项对照表（本文件是设计/排期，parity 是状态快照）；
- `README.md`：能力总览与测试数；
- `.workbuddy/memory/MEMORY.md`：版本与界面约定；
- 上游基线：`opencode-src`（`8d3fd1b49f`）、`specs/v2/*`、`packages/protocol/src/groups/*`。
