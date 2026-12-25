# OpenCodeNet 插件体系 .NET 原生重设计

> 编制日期：2026-12-25。基线：`v0.4.58`。
> 关联：`docs/ROADMAP.md`（Phase H）、`docs/PACKAGE_PARITY.md` §2.4、`src/OpenCodeNet.Plugin`。
> 状态：**设计稿（待实施）**，对应 ROADMAP Phase H（H1–H5）。

---

## 1. 背景与动机：为什么必须重设计

现有 `OpenCodeNet.Plugin`（7 个源文件、66 项边界用例）是**对上游 `packages/plugin/src/host.ts` 的忠实移植**，其本质上是在 .NET 里模拟一个 Node/Bun 插件宿主：

| 现有实现 | 上游依据 | 根本问题 |
|---|---|---|
| `PluginHost.Resolve` 解析 `.ts/.tsx/.js/.jsx/.mts/.mjs/.cts/.cjs`、`exports` 条件（`import`/`node`/`default`）、自引用包 | `host.ts`、`runtime/import.node.ts` | 解析出来的是 **JS/TS 入口文件路径**，要真正执行仍须 Node/Bun 运行时，与 ROADMAP §2.1「纯 .NET 10 托管、零 Node 运行时依赖」直接冲突 |
| `PsychoscriptGuiEntrypoint` / `LegacyCjsGuiEntrypoint` / contract 2.x native TUI 排除 | `host.ts` GUI/TUI 入口判定 | 服务于 Electron / Solid TUI 宿主，桌面端是自绘 AwAUI，这些分支无运行载体 |
| `PluginAdapter.PromisePlugin` / `AdaptStream` / `StreamSubscriptions`、`PluginModel` Effect 风格 `HookBinder<T>`/`TransformBinder<T>` | `promise/adapter.ts`、`effect/*`（21 文件） | 复刻 Effect-TS / Promise 组合子编程模型，宿主并没有 Effect 运行时，只是闭包注册与异常映射的"空壳语义" |
| `PluginRuntime` / `PluginSources` / `PluginScope` | `runtime.ts` / `source.ts` | 仅做源码指纹、foreign package 拒绝、逆序释放；没有真正加载、隔离、执行任何插件代码 |

结论：现有实现是**"契约骨架 + 路径解析"**，既不能加载真正的 .NET 插件，也不该继续沿着 Node 语义补完（补完等于把 Node 运行时搬进 .NET）。正确方向是**基于 .NET 10 原生能力重新设计插件体系**，让插件成为一等 .NET 公民，与 Jint 沙箱（Code Mode）、`AssemblyLoadContext`、`IServiceScopeFactory` 等托管机制一致。

> 保留价值：`PluginHost` 的"入口解析/失败隔离"思路、`PluginSources` 的源码指纹缓存、`PluginScope` 的逆序释放、22 个能力切面的**领域划分**都仍有参考价值，按新架构重吸收，不推倒领域知识。

---

## 2. 设计目标与原则

1. **零 Node / Bun 依赖**：插件是 .NET 10 程序集（或受控 Roslyn 脚本），宿主用 `AssemblyLoadContext` 加载执行；不再解析/执行 `.js/.ts` 插件入口。
2. **强类型契约优先**：宿主与插件共享一个稳定的 SDK 契约程序集（`OpenCodeNet.Plugin.Sdk`），编译期校验，告别 `Dictionary<string, object?>` 反射式 Hook。
3. **隔离与可卸载**：collectible `AssemblyLoadContext` + 依赖白名单，支持热加载/卸载与版本并存；单个插件异常/崩溃不得影响宿主。
4. **显式权限**：插件在清单中声明能力权限，宿主按权限裁剪注入的上下文；默认最小权限，拒绝越权调用。
5. **复用已就绪底座**：插件宿主只做"编排 + 隔离 + 权限"，业务能力（ToolRegistry、ServerEventBus、CommandService、PermissionService、SessionInbox、StructuredDatabase）由宿主适配器注入，不复制业务逻辑。
6. **增量替换、向后兼容**：新建 `OpenCodeNet.Plugin.Sdk` + 重写 `OpenCodeNet.Plugin` 宿主，旧 Node 语义类型标记 `[Obsolete]` 并在一个版本周期后移除；`OpenCodeNet.PluginBrowser` 的纯协议/状态机成果与本次重设计正交，保留。

---

## 3. 总体架构

```
┌──────────────────────────────────────────────────────────────┐
│ 插件开发者（第三方 .NET 类库 / 受控脚本）                      │
│   ├── 引用 OpenCodeNet.Plugin.Sdk（仅契约，不含宿主实现）      │
│   ├── 实现 IOpenCodeNetPlugin 或标注 [Plugin]                  │
│   └── 附带 plugin.json 清单（元数据 + 权限 + 兼容版本）        │
└───────────────────────────┬──────────────────────────────────┘
                            │ Assembly.LoadFrom(PluginLoadContext)
┌───────────────────────────▼──────────────────────────────────┐
│ OpenCodeNet.Plugin（宿主，重写）                               │
│   ├─ PluginDiscovery      目录扫描 + 清单校验 + 指纹缓存       │
│   ├─ PluginLoadContext    collectible ALC + 依赖白名单         │
│   ├─ PluginHost           生命周期编排 + 异常隔离 + 热重载     │
│   ├─ PluginPermissionGate 权限校验 + 上下文裁剪                │
│   └─ HostAdapterRegistry  22 能力域的宿主实现注入              │
└───────────────────────────┬──────────────────────────────────┘
                            │ 强类型接口调用（进程内，非 IPC）
┌───────────────────────────▼──────────────────────────────────┐
│ 宿主底座（已就绪）                                             │
│   Core / Protocol / Util / Server / Persistence               │
│   ToolRegistry · ServerEventBus · CommandService ·            │
│   PermissionService · SessionInbox · StructuredDatabase ...   │
└──────────────────────────────────────────────────────────────┘
```

**程序集划分**

| 项目 | 职责 | 依赖 |
|---|---|---|
| `OpenCodeNet.Plugin.Sdk`（新增） | 纯契约：插件接口、特性、22 能力域只读/写入接口、权限枚举、清单模型、API 版本 | 仅 `net10.0` BCL（尽量零项目依赖） |
| `OpenCodeNet.Plugin`（重写） | 宿主：发现/加载/隔离/权限/生命周期/热重载、宿主适配器实现 | `Sdk` + `Core` + `Protocol` + `Util` |
| `OpenCodeNet.Plugin.Test`（重写） | 真实程序集加载、卸载、权限拒绝、异常隔离、热重载、22 域注入测试 | `Plugin` + 测试用 fixture 插件程序集 |

> 为什么 Sdk 独立：插件只需引用极小的契约程序集，避免把整个 `Core` 拖入第三方编译；宿主可在 Sdk 主版本不变的前提下升级实现（语义化版本门禁，见 §6）。

---

## 4. 插件包格式与清单

安装目录约定：`<data>/plugins/<packageID>/`（`<data>` 为现有数据根目录，与 `.opencode-net` 同级），也支持通过配置额外指定目录。

```
<data>/plugins/<packageID>/
├── plugin.json              # 清单（必需）
├── <packageID>.dll          # 主程序集
├── dependencies/            # 私有依赖（可选，仅在白名单外加载）
└── resources/               # 静态资源（可选，通过 IPluginContext.Assets 只读访问）
```

`plugin.json` 示例：

```json
{
  "schemaVersion": 1,
  "id": "acme.review-assistant",
  "name": "Review Assistant",
  "version": "1.2.0",
  "apiVersion": "1.0",
  "entryAssembly": "ReviewAssistant.dll",
  "entryType": "ReviewAssistant.ReviewPlugin",
  "permissions": [
    "tool.register",
    "event.subscribe",
    "storage.scoped",
    "command.register"
  ],
  "minHostVersion": "0.4.59"
}
```

- `id`：反向 DNS 风格唯一标识，作 `PluginLoadContext` 名称与存储命名空间前缀。
- `apiVersion`：SDK 契约版本，宿主启动时按 §6 门禁校验。
- `permissions`：能力权限白名单，默认空（最小权限）。
- `minHostVersion`：宿主最低版本；不匹配时跳过加载并记录警告，不崩溃。

---

## 5. 加载、隔离与热重载

### 5.1 `PluginLoadContext : AssemblyLoadContext(isCollectible: true)`

- **共享（不私有加载）**：`OpenCodeNet.Plugin.Sdk` 及宿主显式列入白名单的程序集（`OpenCodeNet.Core` / `Protocol` / `Util` / BCL）。这保证插件与宿主之间传递的是**同一份契约类型**，避免 `InvalidCastException`。
- **私有加载**：插件目录与 `dependencies/` 下的其余程序集，按 `AssemblyDependencyResolver` 加载，实现依赖版本隔离。
- **禁止**：插件不得覆盖共享程序集；同名冲突时记录诊断并优先宿主版本。
- **卸载**：`Unload()` + 取消所有注册 + 丢弃 ALC 引用 + GC 收敛；用弱引用轮询确认真正卸载，避免句柄/定时器泄漏。

### 5.2 `PluginDiscovery` 与指纹缓存

- 复用 `PluginSources` 的 **SHA-256 源码指纹**思路，对 `plugin.json` + 程序集字节计算指纹；指纹未变则复用缓存的清单与元数据，避免每次启动重复校验。
- 清单校验：必填字段、`id` 唯一性、`apiVersion` 兼容、权限名合法（对照 `PluginPermission` 枚举），任一失败则**隔离该插件**并产出结构化诊断，不影响其他插件。

### 5.3 异常隔离与热重载

- 每个插件的加载 / `Initialize` / `Start` / 事件回调均在 `try/catch` 边界内执行；异常写入 `IPluginDiagnostics` 并把该插件置为 `Faulted`，不向上传播。
- 监听插件目录变更（可复用 `FileSystemWatcher` + 防抖）：指纹变化 → 优雅停旧（`Stop`/`Dispose` + 逆序释放注册）→ 新建 ALC 加载新版本 → 验证成功后切换；失败则回滚旧版本。

---

## 6. 生命周期与版本门禁

```csharp
public interface IOpenCodeNetPlugin
{
    void Initialize(IPluginContext context);   // 只做注册，不做 I/O
    Task StartAsync(CancellationToken ct);      // 启用后台任务
    Task StopAsync(CancellationToken ct);       // 释放后台任务
    void Dispose();                             // 逆序释放所有注册
}
```

状态机：`Discovered → Validated → Loaded → Initialized → Running ⇄ Stopped → Unloading → Unloaded`，异常跃迁到 `Faulted`。

**API 版本门禁**（`PluginApiVersion`）：
- `Sdk` 声明 `CurrentApiVersion`（如 `1.0`）与 `MinimumSupportedApiVersion`；
- 插件 `apiVersion` 主版本必须相等、次版本 ≤ 宿主当前次版本；
- 语义：主版本变更 = 破坏性契约（需重新编译），次版本 = 向后兼容新增，PATCH = 宿主内部实现。

---

## 7. 权限与安全模型

```csharp
[Flags]
public enum PluginPermission
{
    None              = 0,
    ToolRegister      = 1 << 0,   // 注册工具
    EventSubscribe    = 1 << 1,   // 订阅宿主事件
    CommandRegister   = 1 << 2,   // 注册斜杠命令
    SessionRead       = 1 << 3,
    SessionWrite      = 1 << 4,
    StorageScoped     = 1 << 5,   // 仅访问本插件命名空间 KV
    StorageShared     = 1 << 6,   // 访问全局 KV（高权限）
    ProviderHook      = 1 << 7,   // 注册 model/provider 变换
    FsRead            = 1 << 8,
    FsWrite           = 1 << 9,
    NetworkEgress     = 1 << 10,  // 出站网络（复用 EgressPolicy）
    ShellExec         = 1 << 11,  // 进程执行（高危，默认提示授权）
    All               = ...
}
```

- `PluginPermissionGate` 按清单权限**裁剪 `IPluginContext`**：未授予的能力域返回只抛 `PluginPermissionDeniedException` 的受限实现（fail-closed），而非 null，避免插件空引用崩溃。
- 高危权限（`ShellExec` / `StorageShared` / `NetworkEgress`）在加载前由宿主按 `PermissionService` 策略决定是否放行（对应上游 `permission` 切面与用户"总是允许"规则）。
- 出站网络统一走 `EgressPolicy`（与 `OpenCodeNet.PluginBrowser` 共用 SSRF / 管理端口 / DNS rebinding 防护）。
- 文件访问通过宿主提供的受限 `IPluginFileSystem`（根目录限定 + 路径越界防护），不直接暴露 `System.IO` 全权。

> 说明：collectible ALC 提供**依赖隔离与可卸载**，不是安全沙箱；真正的越权防护依赖「权限裁剪的上下文 + 受限文件/网络适配器 + 用户授权」。若未来需要强隔离，可把 `IPluginContext` 换成进程内 gRPC/IPC 边界（SDK 接口保持不变），属后续可选演进。

---

## 8. 22 能力切面原生化映射

上游 22 个能力切面（`effect/*` + `promise/*`）在 .NET 下收敛为 `IPluginContext` 上的强类型域接口，由宿主适配器实现，按权限裁剪：

| 切面 | .NET 域接口（Sdk） | 宿主适配器来源 | 所需权限 |
|---|---|---|---|
| `tool` | `IToolRegistration.Register(ToolSpec, Func<...>)` | `Core/Tools/ToolRegistry` | `ToolRegister` |
| `command` | `ICommandRegistration.Register(CommandSpec)` | `CommandService`（Phase B2） | `CommandRegister` |
| `event` | `IEventSubscription.Subscribe<TEvent>(...)` | `ServerEventBus` / `EventCatalog` | `EventSubscribe` |
| `session` | `ISessionAccess` (read/steer/subscribe) | `SessionStore` / `SessionInbox` | `SessionRead/Write` |
| `storage` | `IPluginStorage` (scoped KV) | `StructuredDatabase.kv` | `StorageScoped/Shared` |
| `permission` | `IPermissionHook` (allow/ask/deny 变换) | `PermissionService` | `ProviderHook` |
| `provider` / `model` | `IProviderTransform` / `IModelTransform` | `Core/Providers` | `ProviderHook` |
| `agent` | `IAgentRegistration` | `Core/Agents` | `ToolRegister` |
| `mcp` | `IMcpRegistration` | `Core/Mcp` | `ToolRegister` |
| `skill` | `ISkillRegistration` | `Core/Skills` | `ToolRegister` |
| `integration` | `IIntegrationRegistration` | `IntegrationService`（Phase G1） | `ProviderHook` |
| `push` | `IPushRegistration` | `PushService`（Phase E） | `EventSubscribe` |
| `reference` | `IReferenceRegistration` | `ReferenceService`（Phase B2） | `CommandRegister` |
| `rpc` | `IRpcRegistration` | `ProtocolApi` / Server | `CommandRegister` |
| `shell` | `IShellTransform` | `ShellScan`/`ShellParse` + `ShellExec` 权限 | `ShellExec` |
| `vcs` | `IVcsAccess` | `VcsService`/`VcsPatch` | `FsRead` |
| `worktree` | `IWorktreeDomain` | 现有 `WorktreeDomain` | `FsRead/Write` |
| `websearch` | `IWebSearchHook` | `WebFetch`/`WebSearch` | `NetworkEgress` |
| `artifact` | `IArtifactAccess` | `Core/Artifact` | `StorageScoped` |
| `registration` | `IRegistrationScope`（`IDisposable` 逆序释放） | 宿主 `PluginScope` | —（内建） |
| `plugin` | `IPluginLifecycleHooks` | `PluginHost` | —（内建） |
| `diagnostics` | `IPluginDiagnostics`（日志/指标/结构化错误） | `Observability` | —（内建） |

> 相比现有 `HookBinder<TSpec>` 的 `Func<object?, object?>` 弱类型闭包，新模型每个域都是编译期强类型接口；链式 transform 以 `IReadOnlyList` 顺序执行并支持短路与错误传播。

---

## 9. 与现有宿主底座的集成

- **Server**：`/api/plugin` 组端点由 `PluginHost` 提供 `list` / `reload` / `inspect` / `diagnostics`（对应 `EndpointCatalog` 中 `plugin` 组已登记的端点），不再依赖 Node 插件运行时。
- **CLI**：`opencode plugin list|reload|doctor`（对齐上游 `commands/plugin`），`doctor` 输出清单校验、权限、API 版本与加载失败诊断。
- **配置**：`opencode-net.json` 增 `plugin` 段（`directories`、`disabled[]`、`allowPermissions[]`），由 `ConfigLoader` 加载，向前兼容。
- **Desktop**：插件管理的只读视图（已启用插件、权限、诊断），沿用自绘 AwAUI 约定，不做插件的 UI 渲染宿主（TUI/Solid 渲染层明确裁剪）。
- **Code Mode**：插件注册的工具/VCS/WebSearch 能力经 `ToolRegistry` 自动进入 Code Mode 目录与 BM25 索引，与 Jint 沙箱正交。

---

## 10. 迁移与兼容策略

| 阶段 | 动作 |
|---|---|
| H1 | 新增 `OpenCodeNet.Plugin.Sdk`，定义契约；`Plugin` 宿主保留旧实现，实测新 Sdk 编译通过 |
| H2 | 重写 `PluginHost`/`PluginRuntime`/`PluginScope` 为 ALC 加载器 + 权限门；旧 Node 解析类型标 `[Obsolete("由 Phase H .NET 原生宿主替代")]` |
| H3 | 完成 22 能力域宿主适配器（依赖的 Phase B/G 域若未就绪则提供 stub + 明确诊断），打通 Server/CLI 端点 |
| H4 | 迁移 `OpenCodeNet.Plugin.Test` 为真实 fixture 插件程序集测试；旧 `host.ts` 语义用例归档至 `docs/PLUGIN_LEGACY_NOTES.md` 后移除 |
| H5 | 移除 `[Obsolete]` 旧类型与 `PluginSources` Node 分支；`PACKAGE_PARITY.md` §2.4 更新为 .NET 原生口径；清理 `PromisePlugin`/`PsychoscriptGuiEntrypoint` 等 Node 专属概念 |

**与 `plugin-browser` 的关系**：`OpenCodeNet.PluginBrowser` 的 44 RPC 操作、出站安全、流多路复用运行时与"插件宿主形态"正交（它实现的是浏览器隧道协议，不是 TS 插件加载器），本次重设计不改动其成果；仅 `index.ts` 的 `Plugin.define` 入口由新 `.NET` 插件入口替代。

---

## 11. 测试与验收

- **真实程序集加载**：编译 fixture 插件 `.dll`，由 `PluginLoadContext` 加载、调用 `Initialize/Start/Stop/Dispose`，验证契约类型同一性（无 ALC 类型冲突）。
- **卸载与热重载**：`Unload()` 后弱引用归零；修改 fixture 指纹后热重载成功，坏版本回滚。
- **权限门**：清单声明 `StorageScoped` 时访问 `StorageShared` 抛 `PluginPermissionDeniedException`；默认空权限下所有域 fail-closed。
- **异常隔离**：某插件 `Initialize` 抛异常不影响其他插件与宿主；状态跃迁 `Faulted` 且诊断可读。
- **API 版本门禁**：主版本不匹配拒绝加载；次版本 ≤ 当前允许加载；`minHostVersion` 不满足跳过。
- **22 域注入**：每个域至少一项"已授权可调用 + 未授权被拒"对账测试。
- **验收判据**：测试全通过、0 警告 0 错误；宿主运行期无任何 Node/Bun 进程依赖；`/api/plugin` 与 `opencode plugin` 可用；`PACKAGE_PARITY.md` §2.4 从"TS 语义移植"更新为".NET 原生插件体系"。

---

## 12. 与 Phase A–G 的依赖拓扑

```
[已就绪底座] Core / Protocol / Util / Server / Persistence
        │
        ├─► Phase A 契约与端点面补齐 ──┐
        ├─► Phase B 多 Location ───────┤
        │                              ├─► Phase H 插件体系 .NET 原生重设计
        │                              │     H1 Sdk 契约 → H2 ALC 宿主与权限门
        │                              │     → H3 22 域适配器 + Server/CLI
        │                              │     → H4 迁移测试 → H5 清理旧 Node 层
        └─► Phase G 外部集成 ──────────┘
                                       │
                                       └─► 插件成为所有能力域的宿主扩展点
                                           （Command/Form/Integration/Provider 等可经插件注册）
```

- **前置**：H1（Sdk 契约）无依赖，可立即启动；H2 依赖 `Core`/`Protocol`/`Util`（已就绪）；H3 的 `command`/`reference`/`flag`/`integration`/`push` 等域适配器依赖 Phase B/E/G 对应服务，可采用"服务就绪即接入、未就绪先 stub"，因此 H3 与 Phase A–G 可并行推进。
- **位置建议**：H1–H2 优先于 Phase A 完成（尽早切断 Node 语义包袱），H3–H5 随 Phase A–G 逐域收敛。
- **版本建议**：每批一个 PATCH（沿用项目版本规则，前两位 `MAJOR.MINOR` 由作者控制）；H5 完成且第一版收官后是否升 `1.0.0` 由作者决定。
