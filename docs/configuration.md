# 配置管理

[配置设计与取舍](configuration-proposal.md)记录模块边界。[GridGame 配表](../examples/config/GridGame/schema.json)是可运行的例子。构建工具要求仓库锁定的 .NET SDK 和 Python，Excel 读写依赖只进入构建工具。配置运行库不依赖 Unity、磁盘、网络或模拟内核。

## 从配表到对局

在框架根目录运行以下命令。输出目录用于新增文件，试算时选用尚不存在的路径。

```sh
python3 scripts/game.py config list
python3 scripts/game.py config describe
python3 scripts/game.py config template --out artifacts/tables-copy
python3 scripts/game.py config validate
python3 scripts/game.py config get --table Rules --key '["standard"]'
python3 scripts/game.py config build
python3 scripts/game.py config diff
python3 scripts/game.py config build --target server
python3 scripts/game.py config patch --table Rules --key '["standard"]' --field attackDamage --value 3 --out artifacts/trial-3
```

- `build` 默认输出到 GridGame 的 `Assets/StreamingAssets/Config`，服务端输出到 `artifacts/server-config`。两个示例产物中各有仅含玩法值的 `game.scenario.json`，供现有 Runner 或 Worker 的 `--scenario` 使用。Worker 按原契约检查部署摘要。更换部署场景时同步更新摘要。
- `diff` 对照上次构建和当前源数据。生成新工程或首次使用时先运行 `build`。`patch` 从指定行尝试修改一个普通字段，返回试算路径、旧值、新值和源文件 SHA-256。主键及多行结构调整在原表内处理。
- `export` 使用与 `patch` 相同的表、键、字段和 JSON 值，省略 `--out` 可预览。确认后附加 `--apply --expected 原始文件摘要` 才写回。摘要不匹配时重新预览。写回仅改变编辑源，需重新构建。不要在 Excel 尚未保存时写回。
- `template` 创建六行表头的工作簿，已有工作簿会先复制。第二行用 `#` 开头标识辅助列。导出列禁止公式。缺列、列名重复、类型或约束不符阻止导出，中文名和说明过期只警告。删除、改名或转换类型需手动迁移。
- 查询键为按 schema 主键顺序排列的 JSON 数组。字典示例为 `Dictionary<int,int>`，枚举在顶层 `enums` 中按名称定义。字段的 `ref` 或 `keyRef` 指向目标表的单主键。组合键用于定位一行，`indexes` 声明单列分组。多字段单元格使用 `type: rows` 与 `detail` 指向无文件明细表，第一列主键自动填入父表编号。详见[完整示例与反例](../scripts/test_config.py)。
- `long` 使用规范十进制字符串，Excel 中按文本填写。其他基础值与一维数组按 JSON 形式填写，字符串、枚举单元格直接填文本。用 `nullable` 或 `default` 指定留空语义。原始文件摘要、分组摘要和 [v2 对局配置摘要](framework-v2.md) 各自独立。
- 自有表项目可直接使用 `dotnet run --project src/AiNative.Config.Tool -- build --root 数据目录 --target client --code 路径/Tables.g.cs --out 新目录`。显式输出目录必须是新路径。类型结构变化时提升 `schemaVersion`，重新编译。只改数值不会重写内容相同的生成代码。

## 游戏接入

GridGame 通过 Rules 和 Levels 选择教程关卡的宽高、伤害和行动点，棋子与障碍仍由原 v2 场景提供。客户端的 `boardArt` 与服务端的 `auditTag` 是分端示例字段。[准备 GridGame](unity-play-host.md)时会构建配置并准备运行库。编辑器打开 `AI Native/Config/配置管理` 后，窗口监视源文件，自动校验和构建可关闭。表结构发生变化时手动生成。Play 时把 GridGameBootstrap 拖到对局宿主栏即可重载为下局版本。关闭窗口停止自动检查。

独立计分模板在游戏根目录执行 `python3 Framework/scripts/game.py config init` 即可从原场景导入初始分数。修改 `Config/settings.json` 后运行 `python3 Framework/scripts/game.py config build`。普通加载、命令行和本地 Worker 使用生成的场景。未接入时沿用原路径。升级到已有游戏前先核对自己的装配代码，其他玩法需自行定义表到场景的映射。

游戏仓库提交原表、结构、各端生成的 C# 文件及 Unity 对应的 meta。独立项目在 prepare 时重建运行数据，客户端专用源码放在 Game/Generated，服务端专用源码放在 Server/Generated。两者共用的规则源码仍放在 Game/Rules。使用 `ConfigPlan` 传入清单、目标端、结构版本和所需组名，宿主读取计划中的全部组后调用 `Bind`，再构造生成的 `GameConfigs`。UnityCore 模块另支持加载打包为 TextAsset 的清单与组。

## 局中试调

在 Unity 编辑器进入单机对局后，打开 `AI Native/Config/局中试调`。棋盘拖入 GridGameBootstrap，球赛拖入 SandboxFrontend。正式 Player 和联机房间均未接入调参窗口。无头 Agent 使用[批量试调或逐行请求](agent-play.md#从同一局面试调)。

1. 在希望重复的操作前按「保存当前位置并暂停」。队列内仍有输入时，先让对局完成当前步。试调过程不丢弃命令，也不会自行推进。
2. 手动输入 GridGame 攻击伤害 `attackDamage` 或 PhysicsSandbox 每批掉落上限 `maxDropBatch`。棋盘还可在配置管理窗口重载 Excel 构建好的下局版本，再按「检查已重载的下局配置」查看本局使用的玩法字段差异。若同时改变行动点等字段，该版本整批只能在新局生效。
3. 按「从检查点试调」，用 Unity 工具栏取消暂停。新值从后续攻击或下一批掉落生效。「回到试调前」会恢复原值、位置、生命、随机状态、步号和输入计数，再次暂停。可从同一位置换一组数值比较。
4. 在结束记录、重开对局或退出 Play 前按「导出差异与分段回放」。同一构建和运行环境下用「复验导出的记录」检查。试调不会修改已加载的下局配置或 Excel，写回流程仍需单独确认。

[MatchTrials](../src/AiNative.Hosting/MatchTrials.cs) 只接收游戏明确声明的试调字段。它先校验完整候选配置，用旧状态恢复一个独立实例，再重新捕获、恢复并对照状态、运行计数与观察。通过后宿主才接管并重建表现队列。模拟内核和正式 v2 协议保持原样。

调试记录使用 `trialVersion = 1`，包含原始 `checkpoint` 和有序的 `segments`。每段标记 baseline、trial 或 return，记录起点 Tick、字段前后值、配置摘要、终点状态摘要和单独的 v2 replay。replay 自带起点快照及完整命令。即时试玩时只追加输入与步进，导出时从每段起点重演，核对终点后生成完整回放。长时间球赛的回放包含每一步的物理状态，适合截取短段对比。不同配置之间比较生命、胜负或物体数等指标，各自分段在原环境中复验。

## 验收

```sh
python3 scripts/test_config.py -v
python3 scripts/test_agent_play.py -v
python3 scripts/unity_physics.py verify --output TestResults/config-physics
python3 scripts/unity_grid.py verify --output TestResults/config-grid
```

2026-12-13，macOS ARM64 的 `52aa125` 完成 9 项配置测试。独立计分模板启用联机和配表，把初值改成 10 后进行完整 verify，点击一次得到 11。Unity 6000.3.23f1 的 2 项 PlayMode 检查和 3 个跨宿主检查点通过，macOS IL2CPP 构建通过本机签名校验。Windows 图形执行机待配置。
