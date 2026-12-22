# 框架架构整改计划

**八批架构整改已执行，[最终验收](architecture-batch-08.md)分别给出设计、代码和工程验证结论。** 七轮[架构决策](architecture-review.md)以 2026-12-16 的 `dc46c19` 为[整改前基线](architecture-baseline.md)。10 项 P0、12 项 P1 完成，7 项 P2 中 6 项完成，P2-07 仍有平台证据缺口。

## 如何使用

- P0 处理结果可信度、数据安全及核心边界，P1 完成架构一致性和必要能力，P2 做持续优化。强制程度另查[工程规范](engineering-guidelines.md)。发现更紧迫的已复现问题可提前修复，保留原编号。
- **待复现** 表示有源码路径和失败假设，先写能区分正确与错误行为的反例。**待改** 表示可直接核实的实现差距。**待建** 表示已决定建设的能力。**待评估** 表示先测量或审查。**已修复** 只覆盖该行描述的范围。
- 每行给出主要责任模块、基线证据、关联决策及验收条件。代码位置指基线，移动文件后同步维护。实施人记录修复提交和证据，独立审查者核对反例、受影响调用方及最终验证。未附新结果的条目均未取得本轮通过证据。
- 若复现证明现有实现已经满足约束，保留反例和结论，记录“无需修改”及依据。变更测试预期时附契约差异，不得仅以新结果覆盖旧预期。

## 八批实施顺序

| 批次 | 范围和负责人 | 主要任务 | 批次完成的判断依据 |
| --- | --- | --- | --- |
| 01 | 文档维护者与基线采集者 | P0-01、P1-11 起步 | 恢复索引，确认设计和规范。进入代码阶段前固定版本、平台、已有失败与跳过项。 |
| 02 | 模拟与服务端 | P0-02、P0-03 | 失败注入、缓存隔离、恢复、回算与重连用例通过。 |
| 03 | Unity 宿主与回调所有者 | P0-04、P0-05、P1-08 | 两条宿主路径执行相同序列，覆盖关闭、取消、异步重启和旧回调。 |
| 04 | UnityCore 与应用装配 | P1-01、P1-02、P1-03 | 依赖诊断、反向注册、逆序释放、无可选模块及完整组合均有证据。 |
| 05 | 模板、部署工具与程序集 | P0-10、P1-04～P1-06 | 从空目录创建当前游戏，增装、克隆、恢复依赖、预演升级和冲突回滚均可复验。 |
| 06 | 两款游戏及存档宿主 | P0-06～P0-09、P1-10 | 档案切换、试调隔离、部分成功、目标步与普通 Player 隔离取得证据。 |
| 07 | 公共库及存量代码维护者 | P1-07、P1-12、P2-01～P2-05 | 清理前核对消费者，FSM 单独构建和测试。性能改动有同口径数据。 |
| 08 | 集成与独立审查者 | P1-09、P1-11 收尾，P2-06、P2-07 | 补齐跨模块验证，登记平台缺口和余项，分别给出三个层次的验收结论。 |

批次标明集成顺序。每批先写验证，再改实现，同步相关文档和自动检查。一个批次可拆为多个可构建的合并点。例如第 04 批修改模板启动时就要同步所有调用方，第 05 批再调整程序集。不得把关键验证全部推迟到第 08 批。隔离的 P0 可在其所属批次前先行修复。

## P0 正确性与核心边界

### P0-01 验收索引

**已修复**　[验收总索引](acceptance-index.md)曾混入工具输出，两个不相邻段落被拼接。取 `3154e12` 的 `docs/acceptance-index.md`，以对比 `487f8ce` 的 Windows 段落至“GridGame 联机服务器”标题之前为范围，核对两端后补回完整正文和 8 个小节。旧沙盒已移除的源码、测试和当时的复验步骤链接固定到该提交。保留 `dc46c19` 已有后续记录。只恢复历史证据，不更新旧测试结论。对应 Q42、Q63。

### P0-02 房间提交与故障

**已修复**　基线逐席覆盖观察，第二席故障会混入新旧步。[HostedRoomState](../src/AiNative.Server.Rooms/HostedRoomState.cs) 现先校验整步，保存最后可信 Tick。房主手动开局也会预检新回执。[反例和验证结果](architecture-batch-02.md#房间提交与故障)对应 Q14～Q16、Q23、Q53。

1. 在 [HostedRoomTests](../tests/AiNative.Server.Tests/Game/HostedRoomCommitTests.cs) 建立两席不同观察，同一步各提交一条命令，注入第二席 `ObserveFor` 或事件编码失败。分别核对房间状态、两端收到的结果、关闭摘要与重连记录。
2. 先暂存完整投影及回执再统一发布。结果未明时回 `Error / OutcomeUnknown`，同时报告房间故障。不得虚构 `consumed=false`，不得发布半步事件。归档使用同一最后可信 Tick 和各席自己的观察，故障实例停止推进。
3. 反向验证[投递](../src/AiNative.Server.Rooms/RoomDelivery.cs)失败但[回执](../src/AiNative.Server.Rooms/SeatCommandHistory.cs)已确认。重绑后以相同序号和正文重发，返回原回执，推进次数和事件投递次数不增加。正常规则拒绝仍可消费序号。

### P0-03 消息隔离与恢复

**已修复**　[模拟队列](../src/AiNative.Core/SimulationRuntime.cs) 明确独占转交约定，[房间快照](../src/AiNative.Server.Rooms/HostedRoomState.cs) 封装名单。球赛补齐离线一致性检查，回算轨迹由房间确认后送往异步写入器。[反例和无需修改的路径](architecture-batch-02.md#消息隔离与恢复)对应 Q13、Q16、Q17。

- 提交后修改调用者仍持有的可变输入，尝试更改返回的名单、旧观察、检查点及回执，再查询、重放和重发。验证权威状态、历史帧、其他席位与缓存均不受影响。允许不可变值或有约定的独占转移，不要求每步深拷贝。
- 在 [StateCodec](../src/AiNative.Hosting/StateCodec.cs) 和 [ArenaModule](../examples/AiNative.PhysicsSandbox.Hosting/ArenaModule.cs) 分别测试篡改运行计数、Tick、随机状态、时间与内部状态。读取、离线比较及恢复按各自契约拒绝矛盾数据。保留跨环境比较，精确恢复仍校验环境。失败释放候选，旧局不变。重复释放安全，释放后不得捕获新快照。
- 给[回算](../src/AiNative.Server.Rooms/FixedStepRollback.cs)及[球赛诊断写入](../examples/server/GridGame/AiNative.Examples.GameServer/Program.cs)注入慢写和失败，确认回算不重复产生外部效果，诊断不阻塞房间线程、不改写已确认结果。

### P0-04 共享固定步驱动

**已修复**　[GameSessionView](../packages/com.ainative.unity/Runtime/GameSessionView.cs) 和 [PlayHost](../packages/com.ainative.unity/Runtime/PlayHost.cs) 共用内部 [FixedStepDriver](../packages/com.ainative.unity/Runtime/FixedStepDriver.cs)，保留手动回合和各自观察适配。[同序列对照与异常边界](architecture-batch-03.md#共享固定步驱动)对应 Q8、Q12、Q14。

用同一串零步、长帧、暂停、恢复输入分别跑两条路径。单个渲染帧最多四步，递归请求不得再次获得额度，积压不丢失。切局或关闭使旧批次失效。模拟故障后禁止推进和保存。呈现失败停止该批次并明确报告，已提交步不回滚。保留上游读档暂停、代次和修订检查。

### P0-05 关闭中的回调

**已修复**　[Core 停驱动](../packages/com.ainative.unitycore/Runtime/Core.cs#L254)时立即清空注册，阻止[旧回调快照](../packages/com.ainative.unitycore/Runtime/TimeMachine/CallbackGroup.cs#L101)继续派发。池逐个核对组件回调后的有效性。[异步关闭与租用反例](architecture-batch-03.md#关闭中的回调)对应 Q27、Q46。

首个 Update 或 Timer 回调发起关闭，故意挂起模块收尾。后续普通回调必须为零，资源清理仍执行。覆盖新增、注销、替换、重复关闭和重启。另在 [AssetPool](../packages/com.ainative.unitycore.assets/Runtime/AssetPool.cs#L92) 测试首个组件取消租用或归还时关闭池，无效对象不能继续发布，必要释放不遗漏。

### P0-06 试调与存档

**已修复**　[试调控制](../packages/com.ainative.unity/Runtime/TrialControls.cs)保留分支来源，[球赛](../examples/unity/PhysicsSandbox/Assets/Play/LocalArenaMatch.cs)同步替换实例和配置。两款游戏都拒绝把实验局写入正式进度。对应 Q17、Q52。见[试调与进度](architecture-batch-06.md#试调与进度)。

用配置 A 开局，从检查点试调 `maxDropBatch` 得到 B，先在试调中、再在结束记录后尝试普通保存。两次都不得改变玩家进度，实验记录按 B 复验。恢复经校验的 A 或重新正式开局后允许保存。对照 GridGame 和自动保存路径，捕获不得推进、排空输入或混用配置摘要。

### P0-07 已安装对局与续玩位置

**已修复**　[GridTurnLoad](../examples/unity/GridGame/Assets/Play/GridTurnSave.cs)分别报告对局安装和续玩位置提交，共用操作互斥。[档案](../examples/unity/GridGame/Assets/Play/GridProfiles.cs)隔离旧回调。对应 Q18、Q53。见[读档与续玩](architecture-batch-06.md#读档与续玩)。

在安装成功后注入写入失败和结果未知。分别报告已读档、续玩位置待更新或待确认。仅重试未完成的提交，未知时先核对原标识。对局替换、奖励和进入事件均只发生一次。候选校验失败须保留原局。补测切换档案时语言、改键和旧异步操作的隔离。

### P0-08 跳跃目标步

**已修复**　[纯规则查询](../examples/AiNative.PhysicsSandbox/ArenaRules.cs)按目标步判定冷却，本地输入、联机、预测、电脑与 Runner 共用。对应 Q50。见[跳跃目标步](architecture-batch-06.md#跳跃目标步)。

第 1 步跳跃，冷却 300 步。目标 300 不可跳，301 和 302 在未再次起跳时可跳。权威、预测、输入预判、机器人合法性和 Runner 共享纯判断。联机使用实际目标步。录制与回放一致，不强制机器人每次可跳就跳。

### P0-09 正式 Player 隔离

**已修复**　[开档策略](../examples/unity/GridGame/Assets/Play/GridProfiles.cs)将目录选择限制到 Editor 测试，语言探针只在验收构建中影响默认档案。对应 Q39、Q51。见[正式 Player 隔离](architecture-batch-06.md#正式-player-隔离)。

将测试目录和探针入口限定到相应测试构建。普通 Player 带与不带上述参数都使用正常档案及偏好路径，验收 Player 可独立取证。核实程序集清单及生成代码，参考[存档验收脚本](../scripts/verify_save_player.py#L9)。保持未接入 Save 的游戏可用。

### P0-10 模板规则隔离

**已修复**　[Game.Rules](../templates/singleplayer/Rules/Game.Rules.csproj) 只编译同一份玩法源码。[Game.Hosting](../templates/singleplayer/Hosting/Game.Hosting.csproj) 负责 [ScoreModule](../templates/singleplayer/Unity/Assets/Game/Hosting/ScoreModule.cs) 等适配。实时物理规则通过接口使用宿主提供的工厂。对应 Q9、Q32、Q34。

[第 05 批验证](architecture-batch-05.md#模板规则隔离)覆盖基础、回合、实时、实时物理四种模板的单机与联机工程。核对同序列 Runner 与 Unity 检查点、服务端入口、增装和升级回滚。依赖反例见[测试](../scripts/test_check_architecture.py)。

## P1 架构一致性

| 编号与状态 | 基线位置和取舍 | 修改与验收条件 |
| --- | --- | --- |
| P1-01 已修复 | [ModuleManager](../packages/com.ainative.unitycore/Runtime/ModuleManager.cs) 按实际提供的服务解析依赖。Q44 | [依赖校验与稳定排序](architecture-batch-04.md#服务依赖)覆盖反向注册、多接口、缺失、闭环、注册回滚、并发失败与 UI 解绑时资源可用。 |
| P1-02 已修复 | [GameApplication](../templates/singleplayer/Unity/Assets/Game/GameApplication.cs) 显式装配。Q4～Q7、Q35 | [场景与应用重入](architecture-batch-04.md#应用装配)覆盖单机、联机菜单、后装存档和两种域重载。移除 `GameSessionView.Opening` 及模板静态装配事件。 |
| P1-03 已修复 | [InputModule](../packages/com.ainative.unitycore.input/Runtime/UnityCore/InputModule.cs) 与 [LanguageModule](../packages/com.ainative.unity.localization/Runtime/UnityCore/LanguageModule.cs) 按需接入。Q43、Q51 | [独立使用与档案切换](architecture-batch-04.md#输入与语言)覆盖最小安装、重启、旧监听失效与玩家偏好隔离。 |
| P1-04 已修复 | [联机程序集](../packages/com.ainative.unity.multiplayer/Runtime/AiNative.Unity.Multiplayer.asmdef) 限制预编译引用并显式列出协议、Protobuf、Hosting 和 JSON。Q33～Q34 | [最小安装与反例](architecture-batch-05.md#联机依赖与友元)覆盖逐项漏引、移除 Protobuf 后实际编译失败以及恢复后 Player 程序集依赖图。 |
| P1-05 已修复 | [回合适配](../src/AiNative.Server.Rooms/TurnRoomGame.cs)和[球赛检查点](../examples/AiNative.PhysicsSandbox/ArenaCheckpoint.cs)取代生产友元。UnityCore 跨包测试只通过[生命周期测试支持](../packages/com.ainative.unitycore/TestSupport/PlaySession.cs)模拟进入、退出。Q19、Q56 | [调用方与可见性](architecture-batch-05.md#联机依赖与友元)覆盖房间线程、快照混用、实际宿主及程序集隔离。 |
| P1-06 已修复 | [共享插件校验](../scripts/unity_plugins.py)由棋盘、球赛及独立游戏调用。各宿主保留部署清单。Q37～Q38 | [部署反例](architecture-batch-05.md#插件部署)覆盖错位、重命名、摘要、导入限制、未知文件保护、回滚重试和桌面桥隔离。 |
| P1-07 已修复 | 删除无消费者的旧静态池与注释实现，保留 AssetPool。旧加载器迁移移到[显式升级](../scripts/game_upgrade.py)，[常规准备](../scripts/game.py)恢复依赖及生成物。Q36、Q48、Q57～Q58 | [旧池与工程迁移](architecture-batch-07.md#旧池与工程迁移)核对类型和 GUID、删 DLL 后重复准备、跨版本预演与应用、定制内容、配置回滚和重试。 |
| P1-08 已修复 | [RoleHost](../src/AiNative.Server/Lifecycle/RoleHost.cs)、[NetworkModule](../packages/com.ainative.unitycore.network/Runtime/NetworkModule.cs) 和游戏应用。Q24～Q27 | [启动、关闭与状态报告故障](architecture-batch-03.md#异步任务与故障证据)分别保留。取消 DNS、正常断开及开档期间解绑的现有运行时通过反例，无需修改。 |
| P1-09 已完成 | [项目与模板声明](../scripts/check_architecture.py)、[Unity 依赖图与构建边界](../scripts/check_unity_references.py)。Q19、Q34、Q37、Q40 | [正反例](../scripts/test_check_architecture.py)覆盖直接引用、受限包、友元、名称和 GUID、安装来源、环路及编译条件。[双编译](../scripts/verify_demo_players.py)验证 Demo 的 Player 脚本。工作流已更新，[实际范围](architecture-batch-08.md#依赖和构建隔离)按本地执行记录认定。 |
| P1-10 已修复 | [棋盘](../examples/unity/GridGame/README.md)、[球赛](../examples/unity/PhysicsSandbox/README.md)、[独立游戏](game-tools.md)。Q59～Q60 | [宿主与模板](architecture-batch-06.md#对照第五批)验证回合与重连、固定步与预测、四种模板的单机和联机配置，更新脚本必测项及验收程序集条件。 |
| P1-11 已完成 | [设计](ai-native-game-engine-design.md)、[规范](engineering-guidelines.md)、[仓库入口](../AGENTS.md)、[路线图](roadmap.md)和[版本索引](acceptance-index.md)。Q42、Q63～Q64 | [最终复核](architecture-batch-08.md#决策复核)区分已实施边界、本地结果与历史材料，核对 65 项决策、29 个编号、链接和历史证据。 |
| P1-12 已完成 | [可选状态机](../src/AiNative.Fsm/StateMachine.cs)和[独立示例](../examples/AiNative.Fsm.Sample/Program.cs)。Q49.1～Q49.5 | [状态机验证](architecture-batch-07.md#可选状态机)覆盖显式驱动、转换、重入、故障和无副作用恢复。球赛保留现有交接算法。 |

## P2 持续改进

| 编号与状态 | 范围与依据 | 完成条件 |
| --- | --- | --- |
| P2-01 已修复 | [DeviceInput](../packages/com.ainative.unitycore.input/Runtime/DeviceInput.cs) 由 `SampleTime` 显式采样，`Now` 仅读取。Q21 | [输入验证](architecture-batch-07.md#输入与回调)覆盖时钟回退、指针回调推进时间和两种重载模式。 |
| P2-02 已修复 | [格式配置](../.editorconfig)分范围启用多行块，展开[房间流程](../src/AiNative.Server.Rooms/HostedRoomState.cs)。Q20 | [对照](architecture-batch-07.md#房间回执与代码格式)记录全局试验与最终只读检查。 |
| P2-03 已修复 | [房间回执](../src/AiNative.Server.Rooms/RoomCommandReply.cs)通过工厂构造，保留各类拒绝、回放和送达语义。Q22～Q23 | [构造与乱序反例](architecture-batch-07.md#房间回执与代码格式)覆盖非法组合与后发先到的成功、拒绝回执。 |
| P2-04 已修复 | [CallbackGroup](../packages/com.ainative.unitycore/Runtime/TimeMachine/CallbackGroup.cs) 缓存有序批次，变更时失效。Q28 | [同环境测量](architecture-batch-07.md#输入与回调)覆盖分配、顺序、注销、替换和重入。 |
| P2-05 已完成 | [公共能力索引](public-capabilities.md)列出最小接入、成功、失败、释放和复验入口。Q60 | [索引检查](../scripts/test_check_architecture.py)覆盖 17 个包，新增 [3C 最小消费者](../packages/com.ainative.unitycore.3c/Tests/FirstPersonTests.cs)。 |
| P2-06 已完成 | [模块依赖报告](unitycore-lifecycle.md#查看模块依赖)按注册编号指出服务提供者、依赖关系和启动位置。Q44 | [同名模块反例](../packages/com.ainative.unitycore/Tests/PlayMode/CoreLifecycleTests.cs)覆盖未完成校验、同一模块提供两项服务、稳定排序及重新注册。 |
| P2-07 部分完成 | [平台与发布证据](architecture-batch-08.md#平台证据与未解决项)和[存档报告](save.md#12-回归与发布报告)。Q41、Q65 | 本机连续存储复验和发布报告反例已完成。后续[AssetsDemo 第二轮稳定性复验](assets-shader-auto-collection.md#第二轮工程稳定性复验)覆盖 macOS 冷导入、生产资源释放和强退。[第三轮 macOS Player 预验收](assets-metal-player.md)补充普通版、专项版与内存对照。[第四轮资源回收](assets-metal-reclamation.md)复现并修正隔离测试的终结时序，补查 Shader 依赖。[第五轮原生内存专项](assets-metal-native.md)通过四组合并包严格匹配及累计两小时压力，观察到工作线程自动释放池中的对象持续增长。[第六轮补丁对照](assets-metal-reuse.md)在同一台 M4 Pro 上完成四组连续两小时长测。持有首批次时数组数稳定，31f1 重载仍有少量增长，9f1 预检失败。[工程已升级到 6000.3.31f1](unity-6000.3.31f1.md)，跨设备内存验证和发布预算仍待补齐。[主线合入后的 Mac 复验](p2-07-macos.md)覆盖独立 APFS 卷耗尽和进程恢复。[Mac 普通包复验](save-awards-macos.md)已覆盖满盘、强退和实际睡眠恢复后的奖励核对。[Mac 一小时长测](save-soak-macos.md)覆盖单进程 64 点默认周期维护。[周期尖峰复验](save-spikes-macos.md)中，优化后整体发布 P95 为 42.78 毫秒，后台负载下仍有周期性慢发布。[Mac 可控压力对照](save-pressure-macos.md)验证合成后台任务设为 Utility 可减轻尖峰。[同提交 Windows 图形验收](p2-07-windows.md)覆盖双域重载、D3D11 严格匹配、IL2CPP Player、联机重连和存档基线。Windows 存档设备记录、其他发行目标、断电、外部争用下的存档长尾及更长时间的内存趋势仍需取证。 |

## 验证记录

每项追加一条记录，包含任务号、被测提交或工作区指纹、环境、失败输入与原结果、修复后结果、实际命令及证据路径、独立审查结论和未覆盖项。未运行、跳过、失败、通过分别登记。

- **文档基线**　`dc46c19` 已含存档十二批交付、[无头回归](../.github/workflows/build.yml)和[条件式 Player 专验](../.github/workflows/unity.yml)。工作流配置不证明本轮已执行。P0-01 用历史片段比对，P1-11 在首批只做文档检查，第八批对照实际实现复核。
- **第 01 批运行基线**　2026-12-16 在 macOS arm64 干净检出 `dc46c19`。构建零警告、零错误，.NET 846 项通过，零失败、零跳过。格式检查另有 14 条项目引用诊断。原生、脚手架、存档、服务器与 Editor 的结果、跳过项和复现条件见[实测记录](architecture-baseline.md)。此次未改实现，P0-02、P0-03 仍待反例验证。
- **第 02 批代码整改**　[本机回归及独立审查](architecture-batch-02.md)覆盖 P0-02、P0-03。原 846 项 .NET 测试全部保留，新增 30 项。证据按临时检出的代码树及文件指纹定位。
- **第 03 批代码整改**　[反例、同口径对照及独立审查](architecture-batch-03.md)覆盖 P0-04、P0-05、P1-08。原 876 项 .NET 测试全部保留，新增 2 项。AssetsDemo 扩展 EditMode 验证有 27 项在两批均失败，留作平台复验。
- **第 04 批代码整改**　[反例、独立审查与第三批对照](architecture-batch-04.md)覆盖 P1-01～P1-03。全部 878 项 .NET 用例保留，Python 119 项通过，球赛每组新增 11 项。AssetsDemo 仍有相同的 27 项 EditMode 失败。
- **第 05 批代码整改**　[反例、独立审查与第四批对照](architecture-batch-05.md)覆盖 P0-10、P1-04～P1-06。新增球赛检查点反例，独立游戏分别验证四种模板的单机和联机组合。
- **第 06 批代码整改**　[反例、独立审查与第五批对照](architecture-batch-06.md)覆盖 P0-06～P0-09、P1-10。
- **第 07 批代码整改**　[反例、独立审查与第六批对照](architecture-batch-07.md)覆盖 P1-07、P1-12、P2-01～P2-05。
- **第 08 批和最终验收**　[依赖边界、模块诊断与平台证据](architecture-batch-08.md)覆盖 P1-09、P1-11、P2-06 和 P2-07。
- **增量验证**　按[测试分层](engineering-guidelines.md#验证分层)选择。规则和协议改动覆盖相关宿主，部署及模板改动覆盖干净环境，Unity 关键行为保留实际 Editor 或 Player 证据。审查改变实现后重跑受影响项。

### 各批验证入口

下表供后续批次选取。与第 01 批对照时记录命令参数、平台及未通过的具体用例，保留修复前后的报告。

| 批次 | 入口与关注项 |
| --- | --- |
| 02 | [无头工作流](../.github/workflows/build.yml)中的锁定恢复、构建及测试。[宿主异常](../tests/AiNative.Tests/HostFailureTests.cs)、[通用房间](../tests/AiNative.Server.Tests/Game/HostedRoomTests.cs)和 [v2 真实进程](../scripts/verify_v2.py)分别验证错误路径与正常对照。 |
| 03～04 | [生命周期验证](unitycore-lifecycle.md#验证入口与责任)、[UI 解绑](../packages/com.ainative.unitycore.ui/Tests/PlayMode/UIOwnershipTests.cs#L147)和[两种重载模式](../examples/unity/PhysicsSandbox/README.md#验证)。反转注册顺序并注入初始化、关闭故障。 |
| 05 | [依赖规则](../scripts/test_check_architecture.py)、[基础生成](../scripts/test_new_game.py)、[功能组合](../scripts/test_game_features.py)、[定制与回滚](../scripts/test_game_tools.py)和[独立 Editor](../scripts/verify_game_editor.py)。以实际生成的工程为准。 |
| 06 | [棋盘](../scripts/unity_grid.py)、[球赛](../scripts/unity_physics.py)、[存档进程](../scripts/verify_saves.py)和[存档 Player](../scripts/verify_save_player.py)。运行模板专项后仍须分别验证两款游戏。 |
| 07 | [FSM 用例](../tests/AiNative.Fsm.Tests/StateMachineTests.cs)、[预测画面交接](../examples/unity/PhysicsSandbox/Assets/PlayTests/ArenaPredictionPlayTests.cs#L727)、[输入](../scripts/verify_unity_input.py)和[公共包示例](public-capabilities.md)。变更回调实现时复核[稳定批次与重入](../packages/com.ainative.unitycore/Tests/EditMode/TimeMachineTests.cs)。 |
| 08 | [声明检查](../scripts/check_architecture.py)、[反例](../scripts/test_check_architecture.py)、[Demo 双编译](../scripts/verify_demo_players.py)及[发布报告反例](../scripts/test_save_evidence.py)。按[验收总索引](acceptance-index.md)记录平台缺口。 |

## 退出条件

| 层次 | 判定 | 本轮状态 |
| --- | --- | --- |
| 架构设计 | 七轮取舍清楚，现状与目标分离，规范、整改位置和验收条件可查 | 通过。已核对七轮取舍、实现、约束与证据 |
| 代码整改 | 已确认 P0 与全部 P1 完成或有独立核查证明无需修改，P2 余项登记 | 通过。P0、P1 全部完成，P2-07 保留未验证项 |
| 工程验证 | 受影响的 .NET、Unity、模板、协议、回放和发布平台均有对应版本的结果与独立审查记录 | 部分通过。第八批本机回归已记录，图形专项与跨平台发布验收未通过 |
