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
| subagent | 🟡 | `Core/Tools/SubagentTool.cs` |
| cancel | ✅ | `Core/Tools/BackgroundWorkTool.cs` |
| cd | ✅ | `Core/Tools/EnvironmentTools.cs` |
| classify | ✅ | `Core/Tools/EnvironmentTools.cs` |
| automation | ✅ | `Core/Tools/AutomationTools.cs` |
| artifact | ✅ | `Core/Tools/ArtifactTool.cs` |
| mcp-resource / mcp-events | 🟡 | `Core/Mcp/McpClientManager.cs` |
| image-generate / video-generate | ⬜ | 需外部媒体模型 API |
| codemode-agents / codemode-worker | ⬜ | 需 Code Mode 沙箱（psychoscript） |
| cross-session / machine / opencode / media-model | ⬜ | 多实例/管理面，依赖完整 Server |

## 2. Core 模块（`packages/core/src`，共 90+ 顶层项）

| 模块 | 状态 | 说明 |
|---|---|---|
| AgentLoop / Tool / Permission / Session | ✅ | `Core/Loop`, `Core/Tools`, `Core/Permissions`, `Core/Sessions` |
| Model / Provider / Config / Event | ✅ | OpenAI 兼容 + 流式 + 事件溯源 |
| MCP | ✅ | `Core/Mcp`（stdio/HTTP + 工具桥接） |
| Provider Policy | ✅ | `Core/Config/ProviderPolicy.cs`（v2 规格） |
| Skill / Instructions | ✅ | `SkillTool` + `ConfigLoader.LoadInstructions` |
| Blob Store / Artifact / Automation / Worktree | ✅ | `Core/Infrastructure/*` |
| Session runner / inbox / fork / revert | 🟡 | `SessionRunCoordinator` + `SessionStore` 基础实现 |
| Snapshot / compaction_jobs | 🟡 | `Core/Persistence` 快照 + AgentLoop 压缩 |
| Database（Drizzle 107 文件） | 🟡 | SQLite 事件存储替代，非结构化表 |
| OAuth / Credential / Identity | 🟡 | 设备码登录 + 刷新；无企业身份联合 |
| Code Mode / psychoscript | ⬜ | 未实现 |
| Job / persistent-pty / push / space / project / vcs | 🟡→⬜ | 部分有基础服务，其余未实现 |
| GitHub Copilot / models-dev / variant / usage-limits | ⬜ | 特定供应商/高级特性 |

## 3. CLI 命令（`commands.ts`，共 39 个）

| 命令 | 状态 |
|---|---|
| run / serve / api / codegen / permission / session / config / auth / mcp / plugin / automation / worktree / debug / models / agents / status / paths / stats | ✅ |
| upgrade / uninstall / acp / pair / service / machine / reload / restart / start / stop / mini / login / logout / add / remove / list / get / set / unset / switch / export / import / check / delete | 🟡→⬜ 部分由 `api`/`ExtendedCommands` 覆盖，其余未实现 |

## 4. Server / Client / Persistence

| 能力 | 状态 |
|---|---|
| HTTP Server + SSE + 会话运行/搜索/fork/revert/mcp/instructions/policy/automation/worktree 端点 | ✅ `Server/` |
| Client SDK | ✅ `Client/OpenCodeClient.cs` |
| SQLite 事件溯源 / 归档 / 快照 / schema 生成 / 多语言契约 | ✅ `Persistence/` |
| OpenAPI 完整端点 / ACP / WebSocket / 多进程恢复 | 🟡 核心端点已实现，ACP/WebSocket 未实现 |

## 5. 优先级建议（下一批）
1. 剩余本地可实现的工具（session_*、subagent、cancel、cd、classify、automation、artifact）
2. 会话 inbox / 执行 runner 对齐 v2 规格
3. Server 端点补齐（session 管理、config、mcp、plugin、automation）
4. CLI 管理命令（service / upgrade / pair / acp）
