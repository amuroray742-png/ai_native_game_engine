# 存档工具与发行验证

## 发布结构与迁移预检

计分模板的 [V1](../examples/data/save-contracts/score-v1.json) 和 [V2](../examples/data/save-contracts/score-v2.json) 记录已支持的存档结构。发行时用 `recipe.Schema.Snapshot()` 生成新文件，沿用旧文件作为兼容输入。手写标量通过 `SaveCode.Scalar` 描述，特性声明类型用 `SaveCode.Describe<T>()`。两者共用字段和模块格式。

用 `SaveSchema.Capture(registry, descriptions)` 核对模块 ID、版本、归属与注册表，再对每份已发布文件调用 `schema.Compare(json, registry, migration)`。Changes 列出增删、移动、字段类型或约束变化及可能的重命名。Errors 列出缺失的版本提升和未注册的中间步骤。移动归属或增删模块要提升整体结构版本，字段结构变化要提升模块版本。改名提示由游戏作者确认，预检不执行转换。历史档案仍须显式加载并核对业务结果。

运行 `dotnet test tests/AiNative.Save.Tests --filter FullyQualifiedName~SchemaTests`。测试核对当前计分模板与 V2 快照逐字一致，检查 V1 的迁移注册，并用生成类型验证负例。正式 Player 无需加载结构描述。
