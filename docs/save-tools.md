# 存档工具与发行验证

## 发布结构与迁移预检

计分模板的 [V1](../examples/data/save-contracts/score-v1.json) 和 [V2](../examples/data/save-contracts/score-v2.json) 记录已支持的存档结构。发行时用 `recipe.Schema.Snapshot()` 生成新文件，沿用旧文件作为兼容输入。手写标量通过 `SaveCode.Scalar` 描述，特性声明类型用 `SaveCode.Describe<T>()`。两者共用字段和模块格式。

用 `SaveSchema.Capture(registry, descriptions)` 核对模块 ID、版本、归属与注册表，再对每份已发布文件调用 `schema.Compare(json, registry, migration)`。Changes 列出增删、移动、字段类型或约束变化及可能的重命名。Errors 列出缺失的版本提升和未注册的中间步骤。移动归属或增删模块要提升整体结构版本，字段结构变化要提升模块版本。改名提示由游戏作者确认，预检不执行转换。历史档案仍须显式加载并核对业务结果。

运行 `dotnet test tests/AiNative.Save.Tests --filter FullyQualifiedName~SchemaTests`。测试核对当前计分模板与 V2 快照逐字一致，检查 V1 的迁移注册，并用生成类型验证负例。正式 Player 无需加载结构描述。

## 隔离计划、业务操作和差异

在仓库根目录运行 `dotnet run --project examples/AiNative.Examples.Runner -- save demo`，或在模板 Editor 的 Player Saves 窗口使用同一份 JSON。每次只发送一行。

```jsonl
{"op":"schema"}
{"op":"construct","profile":"player","slot":"story","point":"a","field":"score","value":7}
{"op":"preview","profile":"player","steps":[{"slot":"story","point":"b","field":"score","value":12},{"slot":"story","point":"b","operation":"addPoint"}]}
```

第三行应返回基线、计划和逐步变化。把 op 改为 apply，并带上返回的 baseline 字符串。点 B 将以 13 分发布，最高分由计分规则更新。以下命令列出 A 和 B 的可见差异。

```jsonl
{"op":"diff","profile":"player","slot":"story","point":"a","otherSlot":"story","otherPoint":"b"}
```

- construct 仍只用于首次建档。已有档案增加点或修改字段走 preview 和 apply。不存在的档案也可先预演，此时 baseline 是全零 GUID。对已有档案可用 undo 和提交后的 baseline 撤销最近一笔计划。创建新档案不提供整档删除。
- 每组最多 64 步。步骤只能作用于同一个测试档案。按顺序在内存副本上执行并校验，最后重新检查每个点和目标基线，只发布一次。相同输入和相同初始存档可以直接重放。实际业务操作必须由游戏配方显式列出并执行。
- `ISaveRecipe` 通过 Schema 统一提供结构及权限，Inspect 返回用于比较的业务投影。使用档案内唯一的工具字段名。直接编辑支持 Int32、Int64、Boolean 和 String，敏感与未声明字段不进入展示和比较。不可编辑的数据由游戏业务操作决定。集合可按实例 ID 或物品 ID 投影成字典，无序集合先转为键集合，数组仍按顺序比较。changes 用 JSON Pointer 表示路径，对整数数量给出 delta。没有可靠原因时 cause 为 unknown。
- `SavePackage.ExportCurrentAsync` 在隔离副本中逐点迁移并复核。无存档点时单独迁移偏好和共享进度。旧点与新点混合时，直接 Export 会提示具体位置。导入前校验整个目标档案的版本，包括范围外的点和回收站。导入仍需要调用方提供整档业务校验，避免接受缺少共享数据的单点包。

## Q83 双点历史档与中断

[冻结文件](../examples/data/save-history/basic-v1.json) 来自 dc46c194 的文件实现和计分 V1 契约。独立进程按顺序写 story/a 的 7 分和 story/b 的 12 分，每步同步保存最高分与续玩位置后正常关闭。归档逐文件保留原始字节，排除空的进程租约。[独立预期](../examples/data/save-history/expected.json) 包含归档 SHA-256 和两个版本的业务断言。此样本复用旧版契约，不代表从曾经上线的玩家机器采集。

运行 `python scripts/verify_saves.py Full --output TestResults/save-full-history`，使用全新输出目录。Full 和 Release 从两份独立副本启动 Runner，读取并迁移 A，实际推进一次计分模拟，保存并重启验证。再从读取 A 后同一基线分别阻塞于发布前、发布后回执前，由父进程强制终止子进程。两条路径各重启两次，核对提交标识、父链、代次、A、B、最高分和续玩位置。证据在输出目录的 history/history.json。原件始终留在只读输入路径。此实验覆盖进程中断，未模拟设备断电。

Windows 验收 Player 从同一冻结档案和独立预期启动。探针通过真实画布射线命中检测，再向最上层命中的按钮派发模拟指针按下、抬起和点击，核对分数、最高分、保存及重启后的变化。SAVE_HIT 记录每次命中。此路径未驱动物理鼠标。

中断后用提交 ID 核对回执。仅确认未发布时重做一次操作并使用新 ID，已发布时沿用原提交。两条路径都要再次重开，验证 A 为 8、父提交未变且版本只增加一次。
