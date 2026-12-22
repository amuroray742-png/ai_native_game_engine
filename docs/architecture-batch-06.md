# 第 06 批 · 两款游戏和存档宿主

2026-12-17 在 macOS arm64 上完成 [P0-06～P0-09 和 P1-10](architecture-remediation.md#八批实施顺序)。试调分支不能覆盖正式进度，棋盘读档把对局安装与续玩位置分开报告，球赛按实际目标步判断跳跃。普通 GridGame Player 已通过四种启动参数组合的实机检查。

[机器记录与代码指纹](evidence/architecture-batch-06/2026-12-17-dc46c19-osx-arm64.json) · [第五批基线](architecture-batch-05.md) · [存档约束](save.md)

## 先写反例

从第五批验证树 `787a5262327719da2cae8b88c7d7f459e2595497` 出发，先保留测试差异 `red-final.patch`，再修改运行时代码。后续反例来自独立审查和实际运行，分别保留失败记录。

| 原始记录 | 观察到的行为 |
| --- | --- |
| `logs/red-jump.log` | 目标 300、301、302 中仅 301 失败。权威能跳，Runner 未提供对应动作。 |
| `red-grid-all.xml` | 5 项中 4 项失败。试调保存成功，旧档案回调覆盖了新档案的按键，续玩位置失败或结果未知时已安装的对局也被报告为失败。 |
| `red-arena-all.xml`、`red-target.xml` | 5 项中 4 项失败，包括实验局可存档和本地提前拒绝跳跃。首个远端夹具把预期的 301 排到了 298。改为先预测到 300，确认实际目标为 301 后仍显示剩余 1 秒。 |
| `red-audit.log`、`review-red-audit.log` | 普通 Player 编译结果包含测试和语言参数。再次检查程序集清单，又发现联机验收程序集混入。 |
| `review-red-grid.xml`、`retry-red.xml`、`departure-red.xml` | 存储已发布后抛错使安装结果丢失。首次写入和显式重试都可能与下一次读档交错，离开场景又无法核对原提交。 |
| `review-red-arena.xml` | 待处理的设备跳跃能跨过试调边界。预测推进但没有新快照时，跳跃按钮仍被禁用。 |
| `player/regular.log`、`profile-red.xml` | 首次启动实际 Player 时默认档案返回 `Closed`。在菜单测试中复现默认档案为空。 |

## 试调与进度

**P0-06**　[TrialControls](../packages/com.ainative.unity/Runtime/TrialControls.cs)分别跟踪当前局和检查点的实验来源。试调期间禁止普通保存。结束记录后，来自实验配置 B 的状态仍然受限。在 B 上重新建立检查点并恢复该检查点也不能解除限制。回到经校验的正式配置 A 和对应状态并结束记录，或重新正式开局后，才可写入正式进度。

[球赛本地宿主](../examples/unity/PhysicsSandbox/Assets/Play/LocalArenaMatch.cs)同步替换实例和配置。保存与试调均检查尚未消费的跳跃，检查本身不推进模拟或排空输入。[球赛反例](../examples/unity/PhysicsSandbox/Assets/PlayTests/ArenaReplayTests.cs)覆盖 B 的记录验证、重复试调及回到 A 后快照逐字节一致。[菜单测试](../examples/unity/PhysicsSandbox/Assets/PlayTests/SandboxMenuTests.cs)核对真实档案。棋盘也要求回合与表现队列结清。两款游戏当前的进度写入入口均执行相应检查。

## 读档与续玩

**P0-07**　[LoadTurnAsync](../examples/unity/GridGame/Assets/Play/GridTurnSave.cs)的返回值由 `Task<SaveStatus>` 改为 `Task<GridTurnLoad>`。[调用说明](../examples/unity/GridGame/README.md)和[测试](../examples/unity/GridGame/Assets/PlayTests/GridPlayTests.cs)同步更新。

| 结果 | 调用方操作 |
| --- | --- |
| `Installed` 为假 | 根据 `LoadStatus` 处理失败，保留原局。`ContinueStatus` 为空。 |
| 已安装，`ContinueStatus` 为 `Success` | 使用已经安装的对局，无需再次进入。 |
| 已安装，续玩位置写入失败 | 单独提示续玩位置未更新。使用原结果的 `RetryContinueAsync()` 重试，禁止重复安装。 |
| 已安装，`OutcomeUnknown` | 保存 `UnconfirmedCommit`。重试时先查原提交，仍未知就保留标识。已发布后抛出的存储异常保存在 `ContinueError`。 |

核对原提交时，即使场景已退出仍允许查询。仅查明原提交不存在、候选仍有效且当前局与档案未变时，才允许重新提交。保存、首次读档及续玩重试共用互斥。[档案切换](../examples/unity/GridGame/Assets/Play/GridProfiles.cs)等待旧偏好写入，切换期间阻止导航，屏蔽旧会话的语言与改键回调。当前棋盘没有永久奖励发放流程，本轮验证了对局实例未重复安装。

## 跳跃目标步

**P0-08**　[ArenaRules.JumpReady](../examples/AiNative.PhysicsSandbox/ArenaRules.cs)只比较目标步与下次允许跳跃的步数。第 1 步起跳后，第 300 步仍在冷却，第 301 步可跳，若未再次起跳则第 302 步也可跳。[权威和 Runner 对照](../tests/AiNative.Tests/ArenaStateBoundaryTests.cs)覆盖三个边界。

- 权威采用正在结算的步数。本地、Runner 和机器人采用下一步。机器人仍每 12 步做一次决策，并考虑对手距离。
- [联机输入](../examples/unity/PhysicsSandbox/Assets/Play/SandboxRemoteSession.cs)取实际预留目标，提交前复核输入帧。预测、倒计时和按钮随目标变化更新。[联机反例](../examples/unity/PhysicsSandbox/Assets/PlayTests/ArenaPredictionPlayTests.cs)覆盖没有新快照时的按钮刷新。
- 首次球赛全量回归在 `LocalBotsUseTheSameInputsWhenCatchUpCrossesADecision` 失败。用同一模拟、种子 42、静止玩家和两条 Jolt 工作线程分别运行两版机器人。席位 1 的第二次起跳从第 493 步提前到合法的第 481 步，胜负从第 10,283 步变为第 43,708 步，两次均由席位 0 获胜。详见 `logs/bot-fifth.log` 和 `logs/bot-sixth.log`。
- 原回归在第 36,000 步停止等待。将测试防死循环上限调到 54,000 步，保留相同输入、逐步与补步对照、胜负和停止步断言，追加冷却边界起跳和终局玩家状态对照。游戏没有新增限时规则。此处的胜负步数只描述本次探针。

## 正式 Player 隔离

**P0-09**　普通棋盘使用 `grid-game` 与 `GridGame`，普通球赛使用 `physics-sandbox` 与 `PhysicsSandbox`。验收构建分别使用带 `-acceptance` 后缀的目录和带 `.Acceptance` 后缀的偏好标识。棋盘的 `-runTests` 仅在 Editor 选择测试目录，`-languageProbe` 仅在验收构建影响默认开档。[联机验收程序集](../packages/com.ainative.unity.multiplayer/Acceptance/AiNative.Unity.Multiplayer.Acceptance.asmdef)只在 Editor、验收或房间专用测试条件下编译。

1. [棋盘验证脚本](../scripts/unity_grid.py)调用 [GridPlayerAudit](../examples/unity/GridGame/Assets/Play/Editor/GridPlayerAudit.cs)分别编译 StandaloneOSX 普通和验收脚本，检查程序集集合及参数、目录和偏好标识。通用游戏标识也含 `grid-game`，因此目录隔离进一步用实际落盘验证。
2. 实际 Player 的首次失败暴露了未激活根对象就开档的问题。[启动顺序](../examples/unity/GridGame/Assets/Play/GridUiApplication.cs)改为先激活再开档。[菜单回归](../examples/unity/GridGame/Assets/PlayTests/GridMenuTests.cs)通过后重新构建普通 macOS arm64 IL2CPP Player，检查链接后程序集和生成的 C++，未发现相应测试或验收入口。
3. 为避免使用已有玩家数据，只在构建副本中设置 `AiNativeBatchSix/GridSixVXJPNG`。按实际 bundle id 定位 macOS 数据目录。在四个独立用户目录分别无附加参数、带 `-runTests`、带 `-languageProbe read`、同时带两者启动，均生成 `saves/grid-game/profile-default/head-0` 和 `head-1`。无图形运行，确认落盘后停止进程，未验证自然退出和交互对局。验收版本只编译脚本，未运行验收 Player。

## 对照第五批

**P1-10**　[棋盘](../examples/unity/GridGame/README.md)承担回合、档案和真实双网关验证。[球赛](../examples/unity/PhysicsSandbox/README.md)承担固定步、物理和预测验证。[模板](game-tools.md)覆盖最小组合。更新棋盘和[球赛脚本](../scripts/verify_unity_physics.py)的必测项，核对两批 TRX 和 NUnit 的完整测试名、结果与重复次数。服务端路由用例仅规范化运行时生成的 UUID。

| 项目 | 第五批 | 第六批 |
| --- | --- | --- |
| .NET Debug | 34 个项目，879 通过 | 34 个项目，0 警告、0 错误。879 项全部保留，新增 3 项，共 882 项通过。 |
| 架构及 Python | 133 项 | 架构脚本通过，11 组 133 项通过。格式检查 387 个文件无需改动，仍有相同的 14 条元数据引用诊断。 |
| v2 与原生桥 | 115 个进程 | 每项退出结果一致，包含预期失败。原生状态截断及变异各验证 1,422 个偏移。 |
| 服务与存档 | 6 个服务角色，53 个样本 | 6 个角色就绪且正常关闭，9 个关键场景通过，球赛空房间冒烟通过。Full 级存档 53 项通过。重复执行的服务端 433 项与存档 30 项不重复计入 .NET 总数。 |
| 棋盘单机 | 每组 23 通过，1 跳过 | 每组 34 通过，仅跳过需网关的用例。进出 Play 2 项通过，四条轨迹各比较 16 个检查点，故意篡改仍被拒绝。 |
| 棋盘双网关 | 每组 24 通过 | 每组 35 通过，含单机跳过项。进出 Play 2 项通过。双方各恢复一次，每组 16 帧、13 个 Worker 检查点。 |
| 球赛 | 每组 Play 96、退出 28 | 每组 Play 103、退出 28 通过。匀速、追赶、从 90 和 91 恢复分别核对 245、245、153 和 150 个检查点。 |
| 生成工程 | 8 种组合，230 个检查点 | 四种模板各跑单机、联机配置，每种 2 项通过。每种模式按模板分别比较 3、11、56、45 个检查点，回放和 Server 演示终态一致。综合工程 5 项，增装存档后两组各 5 项通过。 |

两款游戏的每组分别指开启、关闭域重载。此前两次并发验证在关重载时出现触摸和重连输入失败，日志记录 `focus=False`。另一次单机验证在开重载时未选中预期单位。保留这些失败记录，未改动触摸和重连断言。最终使用 `accepted/grid-online` 的完整联机结果，单机串行重跑见 `accepted/grid-serial`，球赛串行重跑见 `accepted/physics-serial`。尚不能只凭这些记录断定焦点是唯一原因。

## 版本和证据范围

本地原始记录位于 `TestResults/remediation-06-dc46c19-20261217-1141/`。使用 Apple M4 Pro、Unity 6000.3.23f1、Unity CLI 1.3.0 和 .NET SDK 10.0.202。工作区基准提交为 `dc46c19`，验证使用临时副本。各阶段快照及相邻差异见机器记录。

- `combos` 用于最终生成矩阵及模板工具，`final` 用于 v2、服务、存档与首轮测试，`verified` 用于最后一轮 TRX 和格式检查。最初生成工程时，临时仓库的本地来源路径不符合模板要求。改用仓库原始来源标识后，在本机重新生成并验证全部组合。
- `accepted` 的棋盘验证树为 `c4ef9bc59e614292f78236a49259f8c5a81d7429`。其后只调整了球赛终局回归测试。最终验证树为 `b6ff5b12eb00f135324f0813e960371c70070f25`，重跑构建、架构检查和球赛验证。`host/sixth.patch` 相对第五批，`host/code.patch` 相对 `dc46c19`，分别用临时 Git 索引还原相同的最终树。机器记录核对了 28 个本批代码及脚本路径，叙述性文档另行检查。
- 初次编译误用了不可见的成员，首轮格式检查也发现了空白问题，修正后重新验证。原始非零退出保留在机器记录中。`checksums.sha256` 覆盖本地归档中除工作副本和清单自身外的普通文件。
- 未验证 Windows、Linux、移动端、球赛实际 Player、生成工程真实双客户端、专项 Demo 或远端 CI。第五批 AssetsDemo 的 27 项已知 EditMode 失败仍单独跟踪。存档 Full 检查不含发布平台证据，本轮不作发布验收结论。
