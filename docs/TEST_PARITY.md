# OpenCodeNet ↔ OpenCode `origin/dev` 单元测试对齐清单

> 参考基线：`opencode-src` 分支 `dev`（`8d3fd1b49f`，package.json `2.6.7`）。
> 口径：**`OpenCodeNet.*` 生产项目对应 `OpenCodeNet.*.Test` 测试项目**，逐上游测试文件对齐全部单元测试。
> 编制日期：2026-12-24。当前基线：`v0.4.50`（7 个 `OpenCodeNet.*.Test` 项目 + `OpenCodeNet.Testing` 公共辅助，514 个 xUnit 用例全部通过；T0、T1、T2、T3、T4 完成）。

---

## 1. 口径、映射与现状

### 1.1 上游测试规模

上游 `packages/*/test/**/*.test.ts` 共 **661 个测试文件**，顶层 `it(`/`test(` 精确计数 **2187 个用例**（含 `it.each`/`test.each` 等参数化展开约 2263）。另有 21 个 `packages/*/src/**/*.test.ts` 内联测试（`util/src` 18、`cli/src` 3），全量 `.test.ts` 共 682；本清单以 661 个 `test/` 目录文件为对齐基准：

| 上游包 | 测试文件 | 对应 OpenCodeNet 测试项目 |
|---|---|---|
| `core` | 431 | `OpenCodeNet.Core.Test` |
| `codemode` | 11 | `OpenCodeNet.Core.Test` |
| `util` | 7 | `OpenCodeNet.Core.Test` |
| `simulation` | 9 | `OpenCodeNet.Core.Test` |
| `plugin` | 1 | `OpenCodeNet.Core.Test` |
| `plugin-browser` | 11 | `OpenCodeNet.Core.Test` |
| `server` | 75 | `OpenCodeNet.Server.Test` |
| `cli` | 59 | `OpenCodeNet.Cli.Test` |
| `client` | 28 | `OpenCodeNet.Client.Test` |
| `schema` | 23 | `OpenCodeNet.Persistence.Test` |
| `protocol` | 6 | `OpenCodeNet.Persistence.Test` |

### 1.2 目标测试项目结构（`OpenCodeNet.*.Test`）

7 个生产项目各建一个测试项目，替换现有单一的 `OpenCodeNet.Tests`：

| 生产项目 | 测试项目 | 现有 281 用例归属 | 上游测试文件 |
|---|---|---|---|
| `OpenCodeNet.Core` | `OpenCodeNet.Core.Test` | 工具/循环/会话/CodeMode/权限/Provider/身份/MCP/媒体/Job/Space·Project·VCS/配置策略等 32 文件 | 470 |
| `OpenCodeNet.Server` | `OpenCodeNet.Server.Test` | `AcpAndWebSocketTests`、`AcpPermissionElicitationTests`、`StructuredRuntimeBackendsTests` | 75 |
| `OpenCodeNet.Cli` | `OpenCodeNet.Cli.Test` | `ExtendedCommandsTests`、`ManagementCommandsTests`、`MediaAndMiniTests`、`SlashCommandTests` | 59 |
| `OpenCodeNet.Client` | `OpenCodeNet.Client.Test` | 无（新建） | 28 |
| `OpenCodeNet.Persistence` | `OpenCodeNet.Persistence.Test` | `DatabaseMigrationTests`、`SqliteRunEventStoreTests`、`EventArchiverTests`、`EventSchema*` 等 8 文件 | 29 |
| `OpenCodeNet.Desktop` | `OpenCodeNet.Desktop.Test` | `OpenCodeAccountTests`、`PreferencesTests`、`MarkdownRendererTests`、`DesktopCatalogTests` | 0（上游跳过 Desktop UI） |
| `OpenCodeNet.AwaUI.AntDesign` | `OpenCodeNet.AwaUI.AntDesign.Test` | `AntDesignLibraryTests` | 0（自绘 UI 库） |

> 说明：上游跳过 Desktop UI，但 OpenCodeNet 桌面端有自研测试，须保留并迁移到对应 `OpenCodeNet.*.Test`。`TempDir.cs` 为共享测试辅助，抽到公共测试基础设施或各项目内复制。

### 1.3 状态图例

- ✅ **已对齐**：本地有语义等价的测试覆盖（用例数可少于上游，但核心行为一致）
- 🟡 **部分覆盖**：本地有相关测试，但场景/边界/粒度明显不足
- ⬜ **缺口**：本地无对应测试（含上游能力本身尚未迁移的）

### 1.4 上游文件逐项闭合校验

以 `opencode-src` 实测文件逐项核对，本清单 **661 / 661 全覆盖、零遗漏、零重复**：

| 目标测试项目 | 上游包 | 测试文件 | 顶层 `it(`/`test(` 用例 |
|---|---|---|---|
| `OpenCodeNet.Core.Test` | core + codemode + util + simulation + plugin + plugin-browser | 470 | 1536 |
| `OpenCodeNet.Server.Test` | server | 75 | 23 |
| `OpenCodeNet.Cli.Test` | cli | 59 | 266 |
| `OpenCodeNet.Client.Test` | client | 28 | 244 |
| `OpenCodeNet.Persistence.Test` | schema + protocol | 29 | 118 |
| **合计** | — | **661** | **2187** |

---

## 2. `OpenCodeNet.Core.Test` 对齐清单（上游 470 文件）

### 2.1 核心执行与会话域

| 域 | 文件/用例 | 本地对应 | 状态 | 上游文件清单 |
|---|---|---|---|---|
| session | 62 / 132 | `SessionV2Tests`、`SessionV2InboxRunnerTests`、`SessionRunCoordinatorTests`、`SessionStoreTests` | 🟡 | `session-activation session-archive session-asset session-asset-extract session-background session-checkpoint-transport session-compact session-compaction session-compaction-transport session-context-api session-context-usage session-create session-cwd session-cwd-instructions session-decline-restart session-diff session-environment session-error session-execution session-generate session-inbox-plan session-instructions session-list session-live-text session-live-tool-metadata session-log session-model-request session-model-request-hooks session-model-transport session-model-transport-live session-move session-move-fork session-native session-native-compaction session-owned session-permission-decline session-projector session-prompt session-remove session-remove-permission session-revert session-run-coordinator session-runner session-runner-message session-runner-recorded session-runner-retry session-runner-tool-events session-search session-search-build session-search-index session-shell session-skill session-stats session-step session-step-duplicate-tool-id session-store session-system-prompt session-title session-tool-progress session-usage session-view session-wait` |
| tools | 31 / 83 | `ToolsTests`、`ExtendedToolsTests`、`ParityToolsTests`、`RemainingParityToolsTests` | 🟡 | `tool-automation tool-cancel tool-cd tool-cross-session tool-edit tool-execute tool-image-generate tool-machine tool-media-target-environment tool-model-policy tool-opencode tool-output tool-patch tool-patch-target-environment tool-question tool-read tool-read-filesystem tool-registry tool-schema tool-search tool-search-target-environment tool-session-search tool-shell tool-shell-target-environment tool-skill tool-subagent tool-target-environment tool-todo tool-video-generate tool-websearch tool-write` |
| codemode | 29 / 430 | `CodeModeTests`、`CodeModeAgentsTests`、`CodeModeSuspendResumeTests` | 🟡 | `codemode codemode-agents-e2e codemode-execute-options codemode-handoff-signal codemode-input-blocks codemode-script-diffs codemode/agents codemode/catalog codemode/diffs codemode/durable codemode/execute-durable codemode/fetch codemode/idempotent codemode/instructions codemode/machine-paths codemode/repl codemode/snapshot-file codemode/snapshot-sweep` + `codemode` 包 11 项：`codemode enumeration extensions language-boundary openapi promise scan signature stdlib suspend tool-paths` |
| config | 23 / 94 | `ConfigTests` | 🟡 | `config/agent config/command config/command-subagent config/compaction config/config config/discovery config/entry-observer config/image config/markdown config/model config/normalization config/overlay config/policy config/provider config/provider-options config/reload config/session-search config/shell config/skill config/snapshot config/tool-output config/watch config/websearch` |
| mcp | 20 / 26 | `McpAndPluginTests` | 🟡 | `mcp/app mcp/attach mcp/capability mcp/client mcp/config mcp/events mcp/identity mcp/import-boundary mcp/instructions mcp/lifecycle mcp/list-changed mcp/oauth mcp/pool mcp/quirks mcp/resilience mcp/resilience-cache mcp/skills mcp/socket-client mcp/stdio mcp/tool` |
| subagent | 5 / 0 | `JobAndCompactionTests`、`ParityToolsTests` | 🟡 | `subagent-completion subagent-idle-e2e subagent-join-restart subagent-lifetime subagent-report` |
| jobs | 1 / 0 | `JobAndCompactionTests` | ✅ | `job` |
| bus | 3 / 0 | `AcpAndWebSocketTests`、`EventArchiverTests` | 🟡 | `bus bus-session-routing bus-unpersisted` |
| agent | 1 / 0 | `AgentLoopTests` | 🟡 | `agent` |
| app | 3 / 4 | `CoreServiceTests` | 🟡 | `app boot-work preload` |
| state | 3 / 2 | `EventArchiverTests` | 🟡 | `state state-group state-replay` |

### 2.2 Provider / 模型 / 权限 / 身份域

| 域 | 文件/用例 | 本地对应 | 状态 | 上游文件清单 |
|---|---|---|---|---|
| provider-plugins | 15 / 23 | `ProviderTests` | ⬜ | `plugin/provider/claude-agent/claude/accounts branches probe recorder session sessions status sync tools`、`plugin/provider/claude-agent/language-model/convert error`、`plugin/provider/claude-agent/plugin`、`plugin/provider/claude-agent/sync/sync`、`plugin/provider/claude-agent/tools/tools`、`plugin/provider/claude-agent/websearch` |
| core-dir:plugin | 70 / 16 | `McpAndPluginTests` | ⬜ | `plugin/automation command go-refresh goal goal-watchdog home-memory host-model identity internal-flag mcp-codemode-defaults models-dev module optimize permission-assert plan promise-tool promise-tool-cancel` + 36 个 `plugin/provider-*`（`provider-amazon-bedrock azure bifrost cerebras chatgpt cloudflare-ai-gateway cloudflare-workers-ai databricks digitalocean discovery dynamic gateway gitlab gitlab-oauth google-ai-plan google-vertex kilo kong litellm llmgateway lmstudio nvidia ollama openai openai-context-caps opencode opencode-artifacts opencode-watches openrouter poe portkey sap-ai-core snowflake-cortex vllm xai zenmux`；`provider-github-copilot` 单列于 provider-copilot 行）+ `plugin/push-send session-compact session-form session-instructions session-list session-remove session-update skill supervisor supervisor-reload tool-input-repair tool-input-repair-integration vcs-init verbosity warming websearch worktree` |
| model | 6 / 19 | `ProviderTests`、`ModelErrorTests` | 🟡 | `model model-free model-plugins model-resolver models variant` |
| github-copilot | 1 / 6 | `CopilotCatalogAndUsageLimitsTests` | ✅ | `github-copilot/models` |
| usage | 1 / 0 | `CopilotCatalogAndUsageLimitsTests` | ✅ | `usage-limits` |
| provider | 1 / 9 | `ProviderTests` | ✅ | `provider` |
| catalog | 1 / 0 | `DesktopCatalogTests` | 🟡 | `catalog` |
| permission | 1 / 10 | `PermissionAndMatcherTests`、`PermissionRuleStoreTests` | ✅ | `permission` |
| credential | 2 / 2 | `IdentityAndCopilotTests` | 🟡 | `credential credential-refresh` |
| identity | 2 / 2 | `IdentityAndCopilotTests` | 🟡 | `identity oauth-page` |
| provider-copilot | 1 / 3 | `CopilotCatalogAndUsageLimitsTests` | ✅ | `plugin/provider-github-copilot` |

### 2.3 存储 / 文件系统 / VCS / 管理面域

| 域 | 文件/用例 | 本地对应 | 状态 | 上游文件清单 |
|---|---|---|---|---|
| database | 10 / 59 | `DatabaseMigrationTests`、`StructuredRuntimeBackendsTests`、`SqliteRunEventStoreTests` | 🟡 | `database database-drizzle database-drizzle-transaction database-migration database-snapshot kv sqlite-bundle sqlite-interrupt sqlite-node sqlite-workerd` |
| filesystem | 10 / 29 | `ToolsTests`（read/write/edit/glob/grep） | 🟡 | `file-access file-access-path file-mutation file-write filesystem/file-watch filesystem/filesystem filesystem/location-watcher-policy filesystem/search filesystem/watcher ripgrep` |
| vcs | 4 / 44 | `SpaceProjectVcsTests` | ✅ | `git patch vcs vcs-hg` |
| space | 1 / 0 | `SpaceProjectVcsTests` | ✅ | `space` |
| project | 3 / 0 | `SpaceProjectVcsTests` | ✅ | `project project-activate project-icon` |
| worktree | 1 / 0 | `InfrastructureTests` | 🟡 | `worktree` |
| workspace | 1 / 0 | `InfrastructureTests` | 🟡 | `workspace` |
| blob | 1 / 0 | `InfrastructureTests` | 🟡 | `blob-store` |
| artifact | 1 / 0 | `ExtendedToolsTests` | 🟡 | `artifact` |
| automation | 3 / 1 | `InfrastructureTests` | 🟡 | `automation automation-event automation-shell` |
| repository | 2 / 6 | 无 | ⬜ | `repository repository-cache` |
| shared | 2 / 2 | 无 | ⬜ | `shared-cache shared-schema` |
| instance | 1 / 0 | 无 | ⬜ | `instance-vanilla` |
| location | 8 / 2 | 无 | ⬜ | `location location-activity location-filesystem location-host location-layer location-missing-project location-retain location-services` |
| machine | 11 / 43 | 无（工具侧有部分） | ⬜ | `machine machine-frames machine-instructions machine-join machine-link machine-mux machine-noise machine-noise-workerd machine-path machine-x25519 machines` |
| reference | 2 / 0 | 无 | ⬜ | `reference reference-instructions` |
| form | 3 / 0 | `AcpPermissionElicitationTests` | 🟡 | `form formatter formatter-target-environment` |
| command | 1 / 0 | `SlashCommandTests` | 🟡 | `command` |
| flag | 1 / 7 | 无 | ⬜ | `flag` |

### 2.4 终端 / 通知 / 媒体 / 其它域

| 域 | 文件/用例 | 本地对应 | 状态 | 上游文件清单 |
|---|---|---|---|---|
| shell-scan | 14 / 83 | `Core/Shell/ShellScan.cs` + `ShellScanTests` 51 | 🟡 | `shell-scan/adversarial arithmetic bash-safety bash-syntax closure compound-parity generated oracle parity-regressions powershell-runtime powershell-safety powershell-syntax redirect scan` |
| shell | 12 / 39 | `Core/Shell/ShellParse.cs` + `ShellParseTests` 13、`BashToolBoundaryTests` 10 | 🟡 | `shell shell-cleanup shell-daemon shell-lifetime shell-parse shell-parse-compatibility shell-parse-parity shell-parse-syntax shell-remote shell-restart shell-result shell-retention` |
| pty | 5 / 5 | `Core/Shell/PtyProtocol.cs` + `PtyProtocolTests` 3 | 🟡 | `pty/info-schema pty/protocol pty/pty-session pty/pty-windows pty/ticket` |
| persistent-pty | 2 / 0 | 无 | ⬜ | `persistent-pty-daemon persistent-pty-session` |
| push | 3 / 0 | 无 | ⬜ | `push-list push-sender push-watcher` |
| media | 6 / 19 | `MediaAndMiniTests` | 🟡 | `image-photon image-resizer media-limit mime pdf video-generation` |
| generate | 1 / 0 | `MediaAndMiniTests` | 🟡 | `generate` |
| instructions | 4 / 5 | `ConfigTests` | 🟡 | `instruction-discovery instruction-state instructions/builtins instructions/index` |
| skill | 3 / 3 | `ExtendedToolsTests` | 🟡 | `skill skill-discovery skill/instructions` |
| voice | 1 / 0 | 无 | ⬜ | `voice` |
| websearch | 1 / 0 | `ExtendedToolsTests` | 🟡 | `websearch` |
| event | 1 / 1 | `EventArchiverTests` | 🟡 | `event-logger` |
| logging | 1 / 2 | 无 | ⬜ | `logging` |
| environment | 2 / 2 | `ExtendedToolsTests` | 🟡 | `environment environments` |
| effect | 9 / 25 | 无（.NET 无 Effect/DI 图抽象） | ⬜ | `effect-app-node-platform effect-simplification-types effect/cross-spawn-spawner effect/keyed-mutex effect/layer-node/compile-child effect/layer-node/layer-node effect/layer-node/layer-node-types effect/layer-node/node-build effect/observability` |
| simulation | 9 / 50 | 无（本地用 `fake-openai-server.py`） | ⬜ | `actions control-server frontend-server manifest network openai protocol recording simulated-provider` |
| util | 14 / 53 | 无（本地有 `TempDir` 辅助） | ⬜ | `glob global global-roots media observability-otlp private-executable qr session-title-fallback util/effect-flock util/error-summary util/flock util/fs-util util/git-executable util/which` |
| core-other | 12 / 24 | 无 | ⬜ | `aisdk aisdk-native browser-attach browser-idle durable-tool-restart integration integration-refresh opencode-api-skill rpc-handler-errors snapshot storage-failure worker-client` |
| core-dir:modal | 1 / 3 | 无 | ⬜ | `modal/models` |
| core-dir:process | 1 / 0 | 无 | ⬜ | `process/process` |
| core-dir:tool | 1 / 1 | `ToolsTests` | 🟡 | `tool/file-diff` |
| plugin-core | 3 / 0 | `McpAndPluginTests` | 🟡 | `plugin plugin-failure` + `plugin` 包 `host` |
| plugin-browser | 11 / — | 无 | ⬜ | `connection egress-connect egress-policy machine preview-path rpc stream-tunnel tools tunnel tunnel-machine wildcard` |
| npm | 2 / 24 | 无 | ⬜ | `npm npm-config` |
| security | 1 / 1 | 无 | ⬜ | `network-guard` |
| v1 | 1 / 26 | 无 | ⬜ | `v1-migration` |
| wellknown | 1 / 0 | 无 | ⬜ | `wellknown` |

---

## 3. `OpenCodeNet.Server.Test` 对齐清单（上游 75 文件）

本地现有 `AcpAndWebSocketTests`、`AcpPermissionElicitationTests`、`StructuredRuntimeBackendsTests` 覆盖少数端点。

| 域 | 文件/用例 | 本地对应 | 状态 | 上游文件清单 |
|---|---|---|---|---|
| session 端点 | 13 / — | `AcpAndWebSocketTests`（部分） | 🟡 | `session-admit-location session-asset session-create session-delete-interactions session-diff session-form session-import session-instances session-move-interactions session-permission-list session-shell session-unarchive session-update` |
| 权限 / 配置 / 基础 | 20 / — | `AcpPermissionElicitationTests`、`StructuredRuntimeBackendsTests` | 🟡 | `artifact auth automation config cors defect-response etag event-feed fetch fetch-option handler-policy heap-dump options permission-duplicate-id permission-saved process provider request-site request-tracing schema-error` |
| job / space / vcs / mcp / skill / fs / model | 13 / — | `StructuredRuntimeBackendsTests` | 🟡 | `fs job mcp-route media message model scratch skill space space-store usage vcs worktree` |
| codemode / generate | 4 / — | `CodeModeTests`（跨项目） | 🟡 | `codemode-api generate video-generate video-restart` |
| 终端 / PTY / Push | 7 / — | 无 | ⬜ | `persistent-pty persistent-pty-handoff pty-socket pty-socket.property pty-transport push-routes shell-machine-cwd` |
| Integration / Voice / Flag | 5 / — | 无 | ⬜ | `flag flag-channel integration-oauth integration-policy voice` |
| machine / workerd / browser / 远程 | 11 / — | 无 | ⬜ | `browser-tunnel client-mcp machine-iroh machine-link machine-routes machine-workspace-routes remote-access rpc-handler-errors workerd workerd-machine-link sse-failure` |
| 服务状态 | 2 / — | `AcpAndWebSocketTests` | 🟡 | `server-info service-status` |

> 注：上游 `server` 75 文件的顶层 `it(`/`test(` 用例数为 23（多数为 Effect 层的组合测试，`it` 宏展开另计），实际断言密度需逐文件移植时核对。

---

## 4. `OpenCodeNet.Cli.Test` 对齐清单（上游 59 文件）

本地现有 `ExtendedCommandsTests`、`ManagementCommandsTests`、`MediaAndMiniTests`、`SlashCommandTests`。

| 域 | 文件/用例 | 本地对应 | 状态 | 上游文件清单 |
|---|---|---|---|---|
| ACP 子命令 | 17 / 70 | `AcpAndWebSocketTests`（部分，跨项目） | 🟡 | `acp/additional-directories additional-directories.subprocess catalog compaction completed-diffs config-option content elicitation error lifecycle.subprocess permission prompt prompt-content.subprocess replay session translate turn` |
| 命令 / 认证 / 服务 | 24 / — | `ExtendedCommandsTests`、`ManagementCommandsTests` | 🟡 | `app-archive auth auth-form auth-login-choices config cors default-directory env flag import-boundaries import-export login-alias machine mcp-auth-choices pair-remote-consent plugin-add prompt-open-url retained-image serve-port server-connection service service-config service-lifecycle session-target shutdown-deadline standalone stats` |
| mini / 运行 | 5 / — | `MediaAndMiniTests` | 🟡 | `mini mini-config mini-host run/archived run/noninteractive run/process` |
| 调试 / 升级 / 其它 | 13 / — | `ManagementCommandsTests`（部分） | ⬜ | `cpu-profile debug-config debug-heap-dump debug-paths node-assets updater-install upgrade vite-refresh web-ui` |

---

## 5. `OpenCodeNet.Client.Test` 对齐清单（上游 28 文件，全缺口）

本地 `OpenCodeClient.cs` 仅实现 SDK，无专门测试。

| 域 | 文件/用例 | 本地对应 | 状态 | 上游文件清单 |
|---|---|---|---|---|
| 服务发现 / 决策 | 6 / — | 无 | ⬜ | `service service-contender-pool service-decision service-fallback service-reconnect deprecated-aliases` |
| Solid 响应式 | 11 / — | 无 | ⬜ | `solid-compaction solid-connection solid-data solid-eviction solid-flag solid-inbox-race solid-job solid-pending-status solid-pty solid-pty-protocol solid-refresh solid-usage` |
| 契约 / 事件 / 其它 | 11 / — | 无 | ⬜ | `contract-identity effect import-boundaries mcp media promise promise-service session-parent-create shared-events worktree` |

---

## 6. `OpenCodeNet.Persistence.Test` 对齐清单（上游 schema 23 + protocol 6 = 29 文件）

本地现有 `DatabaseMigrationTests`、`SqliteRunEventStoreTests`、`EventArchiverTests`、`EventSchemaGeneratorTests`、`EventSchemaRegistryTests`、`EventUpcasterTests`、`SchemaCompatibilityAnalyzerTests`、`SchemaTypeMapTests`、`ValidatorConsistencyTests`。

| 域 | 文件/用例 | 本地对应 | 状态 | 上游文件清单 |
|---|---|---|---|---|
| schema 契约 | 23 / 101 | `EventSchema*` 等 | 🟡 | `agent automation compatibility config contract-hygiene credential-legacy event event-manifest go-refusal identifier legacy-event mcp model schema session-cursor session-error session-legacy session-terminal token-usage v1-isolation vcs workspace-id worktree` |
| protocol | 6 / 17 | `EventSchemaRegistryTests`、`ValidatorConsistencyTests` | 🟡 | `event experimental-identifiers openapi-parameters openapi-patterns openapi-stabilize session-cursor` |

---

## 7. `OpenCodeNet.Desktop.Test` 与 `OpenCodeNet.AwaUI.AntDesign.Test`（本地特有）

上游跳过 Desktop UI，以下本地测试直接迁移保留：

| 测试项目 | 现有文件 | 用例 |
|---|---|---|
| `OpenCodeNet.Desktop.Test` | `OpenCodeAccountTests`、`PreferencesTests`、`MarkdownRendererTests`、`DesktopCatalogTests` | 29 |
| `OpenCodeNet.AwaUI.AntDesign.Test` | `AntDesignLibraryTests` | 6 |

---

## 8. 分批落地计划（先清单，后分批）

与 `docs/ROADMAP.md` 的 Phase 对齐，测试对齐按 T1~T8 分批推进；每批含「测试项目骨架 + 对应单元测试 + 全量通过 + 版本/文档同步 + 本地提交（不推送）」。

| 批次 | 目标测试项目 / 域 | 上游文件 | 依赖能力（ROADMAP） | 说明 |
|---|---|---|---|---|
| **T0** ✅ | 7 个 `OpenCodeNet.*.Test` 项目骨架 + 现有 281 用例归属迁移 | — | — | 已完成（v0.4.44）：拆分单一 `OpenCodeNet.Tests`，抽 `OpenCodeNet.Testing` 公共辅助，281 用例 100% 归位并通过（Core 133 / Cli 62 / Desktop 33 / Persistence 28 / Server 18 / AwaUI.AntDesign 6 / Client 0） |
| **T1** ✅ | `Core.Test` 已对齐/部分域补强：session / tools / codemode / config / permission / provider / vcs / space / project / job | ~210 | 底座（已有） | 已完成（三子批累计 +86 用例：281→367，覆盖九大已实现核心域边界）：v0.4.45 首子批 +43（`ConfigLoaderBoundaryTests` 9、`SearchAndPatchToolsBoundaryTests` 9、`SessionInboxBoundaryTests` 7、`PermissionRuleStoreBoundaryTests` 6、`SpaceStoreBoundaryTests` 12，修复 `SpaceStore.Subscribe` 可空 Cursor 与 `ParseCursor` null 保护）；v0.4.46 第二子批 +33（`ProviderPolicyBoundaryTests` 15、`SessionStoreBoundaryTests` 13、`SessionRunCoordinatorBoundaryTests` 5，修复 `ProviderPolicy.LoadFromJson` 非对象根容错）；v0.4.47 第三子批 +10（`OpenAiCompatibleModelBoundaryTests` 10，鉴权刷新/确定性错误码/重试/SSE 容错）。注：codemode/vcs/project/job 等已有专门测试文件覆盖 |
| **T2** ✅ | `Persistence.Test` + `Server.Test` 已覆盖端点域 | ~110 | Phase A | 已完成（v0.4.48，+16 用例：367→383）：`ServerApp.BuildApp` 工厂 + `ServerHttpEndpointsTests` 9（真实 Kestrel 端点面与 SSE 精确投递）、`StructuredDatabaseBoundaryTests` 7（事务/CRUD/序列/Job/指令/级联） |
| **T3** ✅ | `Cli.Test` + `Desktop.Test` + `AwaUI.AntDesign.Test` | ~60 | Phase A | 已完成（v0.4.49，+54 用例：383→437）：`Cli.Test` +36（Extended/Management/Enterprise·CodeMode/Generate 全命令边界，修复 `GenerateCommand` 未知 job `--wait` 未捕获异常）、`Desktop.Test` +13（主题色板/供应商目录/自绘菜单/窗体命中测试/UiText 中英键集/设置与版本单一来源）、`AwaUI.AntDesign.Test` +5（主题辅助/X 内容块/CSS 契约） |
| **T4** ✅ | `Core.Test` 终端域：shell / shell-scan / pty / persistent-pty | ~36 | Phase B/C | 已完成（v0.4.50，+77 用例：437→514）：新增 `Core/Shell/ShellScan.cs`（可移植 shell 静态扫描，fail-closed 权限安全）、`ShellParse.cs`（权限前缀与静态 cd 目录提取）、`PtyProtocol.cs`（PTY websocket 纯线协议，0x00 游标帧/有界重放/非法 UTF-8 丢弃）；新增 `ShellScanTests` 51、`ShellParseTests` 13、`BashToolBoundaryTests` 10（参数校验/退出码 stderr/超时/取消/工作目录/输出截断）、`PtyProtocolTests` 3。pty 宿主（ConPTY/openpty）与 persistent-pty 属 Phase C 未实现能力，仅覆盖纯协议契约 |
| **T5** | `Core.Test` + `Server.Test` 管理面与通知域：location / machine / form / command / reference / flag / push / integration / voice / reference | ~70 | Phase B/C/E/G | 多 Location、Push、集成等新增能力测试 |
| **T6** | `Core.Test` Snapshot / 存储增强域：database / snapshot / storage / state / repository / shared / effect / simulation | ~55 | Phase D | 影子 Git 仓库与持久化增强测试 |
| **T7** | `Client.Test` 全量 + `Core.Test` 剩余边缘域（util / npm / v1 / plugin 生态 / provider-plugins / 辅助） | ~120 | 全部 | 收官，清零 ⬜/🟡 |

**收官判据**：661 个上游测试文件在 `docs/TEST_PARITY.md` 中全部标记 ✅ 或经作者确认「有意裁剪」；7 个 `OpenCodeNet.*.Test` 项目全量通过；`README.md` 测试数同步。

---

## 9. 执行约定

1. 测试项目命名统一为 `OpenCodeNet.<Project>.Test`，与 `src/OpenCodeNet.<Project>` 一一对应；
2. 共享辅助（`TempDir`、假模型服务、fixture）抽到 `tests/OpenCodeNet.Testing/` 公共项目，各测试项目引用；
3. 测试保持离线可跑（不依赖真实 API Key / 网络），上游 `simulation` 类测试用本地 `fake-openai-server.py` 或内存 stub 对齐；
4. 已知偶发项 `MultiProcessStressTests.ThreeProcesses_ExecuteEachRequestExactlyOnce` 单独重跑验证；
5. 每批只递增 PATCH、本地提交不推送，遵循 `.workbuddy/memory/MEMORY.md` 的版本规则。

---

## 关联文档

- `docs/ROADMAP.md`：第一版完整迁移的功能分批与依赖拓扑（本清单的 T1~T7 与其 Phase 对齐）；
- `docs/origin-dev-parity.md`：功能逐项对照表；
- `README.md`：能力总览与测试数。
