# OpenCodeNet Schema 治理规范

本文定义 `schemas/run-events.json` 作为事件契约单一事实源时的开发规范。

## 1. 单一事实源

所有运行事件的 schema 都定义在：

```text
schemas/run-events.json
```

禁止在 C# / TypeScript / Python 中手写重复的事件结构。各语言产物必须通过生成器生成：

```text
schemas/generated/EventContracts.g.cs
schemas/generated/events.ts
schemas/generated/events.py
```

## 2. 字段类型映射

类型映射统一由 `Persistence/SchemaTypeMap.cs` 定义。

| canonical | C# | TypeScript | Python |
| --- | --- | --- | --- |
| `string` | `string` | `string` | `str` |
| `int` | `int` | `number` | `int` |
| `long` | `long` | `number` | `int` |
| `bool` | `bool` | `boolean` | `bool` |
| `datetime` | `DateTimeOffset` | `string` | `str` |

规则：

- TypeScript / Python 的 `datetime` 使用 ISO 8601 字符串表示。
- 可选字段在 C# 使用 `?`，TypeScript 使用 `| undefined`，Python 使用 `Optional[T]`。
- 未知类型统一回退到 `string` / `str`。

## 3. Validator 语义

validator 只检查 `requiredFields` 中列出的字段。

- 缺失必填字段必须产生错误。
- 可选字段缺失不得产生错误。
- 字段存在但类型错误暂不由生成 validator 检查，由运行时反序列化或业务层负责。
- C# / TypeScript / Python 的 validator 行为必须一致。

跨语言一致性由夹具驱动：

```text
schemas/fixtures/validator-cases.json
```

测试会实际执行生成的 TypeScript / Python validator，并与 C# `EventSchemaRegistry.Validate` 的结果逐项对比。

## 4. 版本与 upcaster

事件结构变化必须新增版本，不直接修改旧版本语义。

```text
type + version 唯一确定一个 payload schema
```

旧版本事件通过 upcaster 升迁到当前版本：

- `EventUpcaster.cs` 手写注册函数。
- 生成代码中的 `GeneratedUpcasters` 提供骨架。
- schema 使用 `upcastToVersion` 与 `upcastDefaults` 描述升迁规则。

新增事件版本时必须：

1. 在 schema 中保留旧版本。
2. 新增当前版本定义。
3. 提供 upcaster。
4. 更新 `EventSchemaRegistry` 与生成代码。
5. 运行 `codegen schema --lang all --check`。

## 5. 破坏性变更判定

以下变更视为破坏性：

- 删除事件类型或版本。
- 删除字段。
- 删除必填字段。
- 新增必填字段。
- 字段类型变化。
- 可选字段改为必填。
- upcast 目标发生变化。

以下变更视为非破坏性：

- 新增事件。
- 新增可选字段。
- 修改描述文本。

检查命令：

```bash
dotnet run --project src/OpenCodeNet.Cli -- codegen check --baseline <old-schema.json>
```

## 6. 生成与检查流程

生成所有语言：

```bash
dotnet run --project src/OpenCodeNet.Cli -- codegen schema --lang all
```

检查生成代码是否过期：

```bash
dotnet run --project src/OpenCodeNet.Cli -- codegen schema --lang all --check
```

只生成单一语言：

```bash
dotnet run --project src/OpenCodeNet.Cli -- codegen schema --lang ts
dotnet run --project src/OpenCodeNet.Cli -- codegen schema --lang py
dotnet run --project src/OpenCodeNet.Cli -- codegen schema --lang cs
```

生成 C# 主工程契约：

```bash
dotnet run --project src/OpenCodeNet.Cli -- codegen events
```

## 7. 生命周期

事件生命周期：

```text
写入 run_events
→ 归档到 run_events_archive
→ 投影为 run_snapshots
→ 删除已压缩的归档事件
→ ReplayAsync 从 snapshot + 后续事件恢复状态
```

相关命令：

```bash
dotnet run --project src/OpenCodeNet.Cli -- debug archive --session desktop --keep 100
dotnet run --project src/OpenCodeNet.Cli -- debug compact --session desktop --keep 100
```

## 8. 提交要求

每次修改 schema 或生成器后：

1. 运行 `codegen schema --lang all`
2. 运行 `codegen schema --lang all --check`
3. 运行 `dotnet test`
4. 本地 Git commit 保存

除非用户明确要求，否则不要 push。
