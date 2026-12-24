# OpenCodeNet ↔ OpenCode `origin/dev` 全量对比

参考基线：`opencode-src` 分支 `dev`（`8d3fd1b49f`，package.json 2.6.7，领先原 `my` 分支 207 提交）。
对比日期：2026-12-24。跳过 Desktop UI。

## 图例
- ✅ 已实现（功能等价）
- 🟡 部分实现 / 基础骨架
- ⬜ 未实现

## 1. 工具（`packages/core/src/tool/plugin`，共 30 个）

| 工具 | 状态 | 本地文件 |
|---|---|---|
| read / write / edit / shell / glob / grep | ✅ | `Core/Tools/{Read,Write,Edit,Bash,GlobAndGrep}*.cs` |
| patch | ✅ | `Core/Tools/PatchTool.cs` |
| todo (`todowrite`) | ✅ | `Core/Tools/TodoWriteTool.cs` |
| websearch | ✅ | `Core/Tools/WebSearchTool.cs` |
| webfetch | ✅ | `Core/Tools/WebFetchTool.cs` |
| file-diff | ✅ | `Core/Tools/FileDiffTool.cs` |
| question | ✅ | `Core/Tools/QuestionTool.cs` |
| skill | ✅ | `Core/Tools/SkillTool.cs` |
| session-search | ✅ | `Core/Tools/SessionTools.cs` |
| session-interrupt | ✅ | `Core/Tools/SessionTools.cs` |
| subagent | ✅ | `Core/Tools/SubagentTool.cs`（后台 Job + `<background-result kind="subagent">`、深度限制、follow-up、关闭子代理拒绝、model override） |
| cancel | ✅ | `Core/Tools/BackgroundWorkTool.cs` |
| cd | ✅ | `Core/Tools/EnvironmentTools.cs` |
| classify | ✅ | `Core/Tools/EnvironmentTools.cs` |
| automation | ✅ | `Core/Tools/AutomationTools.cs` |
| artifact | ✅ | `Core/Tools/ArtifactTool.cs` |
| mcp-resource / mcp-events | ✅ | `Core/Tools/McpResourceTools.cs`（`list_mcp_resources`/`read_mcp_resource`/`list_mcp_events`，过滤 `ui://`、skill 地址提示、媒体 data URL、push-only 事件）+ `Core/Mcp/McpClientManager.cs` |
| image-generate / video-generate | ✅ | `Core/Tools/MediaGenerateTools.cs`（`generate_image`/`generate_video` 后台 Job + `<background-result>` 通知）+ `Core/Media/*`（模型解析/MIME 检测/路径规则/OpenAI 兼容生成器） |
| codemode-agents / codemode-worker | ✅ | `Core/Codemode/CodeModeAgents.cs` + `CodeModeWorker.cs` + `CodeModeAgentsHost.cs`（`agent()` durable 子代理、`agent.start()` 可复用 FIFO worker、`llm()` 无状态调用、NJsonSchema Draft 2020-12 校验、`pattern` 仅指引、非对象根 `{ value }` 包装解包、严格选项白名单、`retries` 0–3、usage/quota/rate-limit 熔断、`structured_output` 工具与 `codemodeAgent` 标记）；`Server/ServerCodeModeAgentTurnRunner.cs` + CLI/Server 经 `CodeModeAgentsResolver` 接入 |
| cross-session / machine / opencode / media-model | ✅ | `Core/Tools/CrossSessionAndMachineTools.cs` + `OpenCodeTools.cs`（会话创建/提示/重命名/移动/worktree/models 搜索、machine list/copy/move/forward/unforward）+ `Core/Media/*`；统一经 `ParityToolServices` 注入 |

## 2. Core 模块（`packages/core/src`，共 90+ 顶层项）

| 模块 | 状态 | 说明 |
|---|---|---|
| AgentLoop / Tool / Permission / Session | ✅ | `Core/Loop`, `Core/Tools`, `Core/Permissions`, `Core/Sessions` |
| Model / Provider / Config / Event | ✅ | OpenAI 兼容 + 流式 + 事件溯源 |
| MCP | ✅ | `Core/Mcp`（stdio/HTTP + 工具桥接） |
| Provider Policy | ✅ | `Core/Config/ProviderPolicy.cs`（v2 规格） |
| Skill / Instructions | ✅ | `SkillTool` + `ConfigLoader.LoadInstructions` |
| Blob Store / Artifact / Automation / Worktree | ✅ | `Core/Infrastructure/*` |
| Session runner / inbox / fork / revert | ✅ | `SessionRunCoordinator` + `SessionInbox` + `InstructionAssembler` + `SessionStore`（v2 规格对齐） |
| Snapshot | 🟡 | `Core/Persistence` 快照 + AgentLoop 压缩（Git 内容寻址树快照待补） |
| Job / compaction_jobs | ✅ | `Core/Jobs/{JobModels,JobService,CompactionBackgroundWork}.cs` + `StructuredDatabase` job 表 CRUD（`start/wait/block/background/backgroundAll/cancel/cancelSession/rehydrate/consume/hold/unhold/subagent-report`，Recovery 判别联合、`experimental.job.updated`、`<background-work>` checkpoint、可恢复压缩作业）；Server `/api/experimental/job` + CLI `job list/cancel/rehydrate/compact` |
| Database（Drizzle 迁移） | ✅ | `Persistence/Migrations/schema.gen.sql`（33 表 + 24 索引）+ `DatabaseMigrationRunner` + `StructuredDatabase` |
| OAuth / Credential / Identity | ✅ | 设备码登录 + 刷新 + 企业身份联合（OIDC PKCE/command，specs/v2/identities.md） |
| Code Mode / psychoscript | ✅ | `Core/Codemode/*`（Jint 沙箱）+ `execute` 工具 + CLI/Server 端点 |
| Code Mode 挂起/恢复与 durable/idempotent 工具 | ✅ | `CodeModeSuspension.cs`（Program/SuspendHandle/快照模型）+ `CodeModeRuntime.Program()/Resume()` 确定性重放 + `CodeModeToolDurability`（Plain/Idempotent/Durable 三阶段）+ `CodeModeSnapshotStore`（Deflate/SHA-256 内容寻址、Fork/revert）+ CLI `codemode suspend/resume/snapshots` + Server `/api/codemode/*` |
| Space / Project / VCS 管理面 | ✅ | `Core/Spaces/SpaceStore.cs`（revision/floor/epoch/墓碑、Write 事务、Delta/Snapshot page、BatchSize=500 同步、Attach/Subscribe/Unsubscribe 流订阅与 catch-up、Purge/ResetEpoch）+ `Core/Projects/ProjectService.cs`（git remote/cached/rootCommit/directoryID 身份解析、list/update/activate/sweep）+ `Core/Vcs/{VcsPatch,VcsService}.cs`（DiffPlex unified diff 与 countPatch/splitGitPatch/chunksByFile、info/base/branches/status/diff/initialize、10MB 补丁预算）；Server `/api/experimental/space/*` + `/api/project` + `/api/vcs/*` + `/api/event` stream；CLI `space/project/vcs` |
| persistent-pty / push / instance | 🟡→⬜ | 部分有基础服务，其余未实现 |
| GitHub Copilot / models-dev / variant / usage-limits | ✅ | `Core/Providers/GitHubCopilot.cs` + `CopilotModelCatalog.cs`（/models 路由/变体、Auto 与 /meta tiers、/auto 路由）+ `CopilotRequestPolicy.cs` + `VariantResolver.cs` + `ModelsDevCatalog.cs`（v2/v1 归一化）+ `UsageLimits.cs`（预算与 /zen/go）；CLI `copilot catalog/tiers/auto` / `models-dev` / `usage-limits` 与 Server 端点 |
| ACP 权限 / elicitation 双向语义 | ✅ | `Core/Acp/AcpPermission.cs` + `AcpElicitation.cs` + `AcpDuplexPeer.cs`（session/request_permission、elicitation/create、表单 schema 与凭据保护） |
| Media / media-model / generate | ✅ | `Core/Media/*`（`MediaModel`/`MediaMime`/`MediaPaths`、`OpenAiCompatibleMediaGenerator`、`MediaJobRegistry`）+ `Core/Tools/MediaGenerateTools.cs` + CLI `generate` / Server `/api/generate/*` / Client `GenerateApi` |
| 剩余 parity 工具面（subagent/mcp-resource/mcp-events/cross-session/machine/opencode） | ✅ | `Core/Tools/ParityToolServices.cs` + `SubagentTool.cs` + `McpResourceTools.cs` + `OpenCodeTools.cs` + `CrossSessionAndMachineTools.cs`；`Session.ParentId` 落地结构化存储 |

## 3. CLI 命令（`commands.ts`，共 39 个）

| 命令 | 状态 |
|---|---|
| run / serve / api / codegen / permission / session / config / auth / mcp / plugin / automation / worktree / debug / models / agents / status / paths / stats | ✅ |
| service / reload / upgrade / uninstall / pair / acp / machine / auth / mcp / plugin（含 add/remove/list/logout/check） | ✅ `Cli/Commands/ManagementCommands.cs` + `ExtendedCommands.cs` |
| mini（极简交互界面） | ✅ `Cli/Commands/MiniCommand.cs`（TTY/参数校验、管道与 `--prompt` 合并、会话目标解析与历史回放、极简 REPL 与斜杠命令） |
| generate（image/video/models/jobs） | ✅ `Cli/Commands/GenerateCommand.cs`（媒体生成与后台 Job 管理） |
| job / space / project / vcs | ✅ `Cli/Commands/JobCommand.cs` + `SpaceProjectVcsCommand.cs`（后台作业、命名空间同步、项目身份与 VCS 管理面） |

## 4. Server / Client / Persistence

| 能力 | 状态 |
|---|---|
| HTTP Server + SSE + 会话运行/搜索/fork/revert/mcp/instructions/policy/automation/worktree/codemode/generate/job/space/project/vcs 端点 | ✅ `Server/` |
| Client SDK | ✅ `Client/OpenCodeClient.cs` |
| SQLite 事件溯源 / 归档 / 快照 / schema 生成 / 多语言契约 | ✅ `Persistence/` |
| OpenAPI 完整端点 / ACP / WebSocket / 多进程恢复 | ✅ `Core/Acp/*` + `Server/WebSocketEventHub.cs` + `Persistence/` |

## 5. 已完成批次与下一批

已完成：剩余本地工具、会话 inbox / 执行 runner 对齐 v2 规格、Server 管理端点、CLI 管理命令、Code Mode / psychoscript 沙箱、Drizzle 结构化数据库迁移、ACP / WebSocket / 企业身份联合 / GitHub Copilot、运行时组件切换为 StructuredDatabase 后端、ACP 权限/elicitation 双向语义与 Copilot models-dev/variant/usage-limits 细项、Code Mode 持久化挂起/恢复与 durable/idempotent 工具阶段、媒体生成工具（image-generate / video-generate）与 `mini` 命令、剩余 parity 工具面（subagent 后台化、mcp-resource/events、cross-session、machine、opencode 管理面）、Code Mode agents / worker / llm 全局扩展（`agent()`/`agent.start()`/`llm()`、JSON Schema 校验、`structured_output`、limit 熔断）、Job / compaction_jobs 管理面（JobService 状态机与恢复、Recovery 判别联合、`<background-work>` 压缩 checkpoint、Server `/api/experimental/job`、CLI `job`）、Space / Project / VCS 管理面（SpaceStore 命名空间同步与流订阅、ProjectService 项目身份解析、VcsPatch/VcsService DiffPlex 补丁与 git 管理面、Server `/api/experimental/space/*` + `/api/project` + `/api/vcs/*`、CLI `space/project/vcs`）。

剩余项（🟡/⬜）：`persistent-pty / push / instance`（多实例/管理面基础设施）、`Snapshot`（Git 内容寻址树快照）。

> 注意：本表按模块粗粒度对照；「第一版完整迁移全部能力」的逐协议组（43 组）/ 逐规格（9 份 `specs/v2`）真实缺口与分批排期，见 [设计总览与第一版 Road Map](ROADMAP.md)。
