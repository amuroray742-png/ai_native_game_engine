# 玩家存档使用与验证

[功能设计](save-proposal.md)和[交付计划](save-review.md)描述目标。本文按批次记录代码入口与复验方式，未实测的平台不作发布承诺。

## 13～28 交付和复验入口

| 批次 | 内容 | 复验入口 |
| --- | --- | --- |
| 13～15 | 打开档案、分层迁移、回收站恢复与最终校验 | [存档单测](../tests/AiNative.Save.Tests) |
| 16、17、19 | 三代恢复、备份、跨进程回执和空间预算 | [本地提交与恢复](save-storage.md) |
| 18、20～22 | 保存队列、UnityCore、独立冒险和切局保护 | 本页的关档流程与 Basic 验收 |
| 23 | GridGame 切档、棋盘存读、失败重试与安全离场 | [回合与偏好](#08-gridgame-回合与偏好) |
| 24 | 球赛保存、精确续玩、重新开球和失败保护 | [球赛与挑战模板](#09-球赛与挑战模板) |
| 25～26 | 已发布结构对比、多点操作计划、字段差异与跨版本包 | [结构和工具](save-tools.md) |
| 27～28 | 双点旧档、强杀重试、普通包与验收包隔离、按目标平台判定 | [回归入口](#12-回归与发布报告)与[发布证据](save-tools.md#分平台发布判定) |

下文保留 01～12 的使用入口和早期实测数据。带有提交号的旧记录只说明对应版本的结果。当前版本应在新的输出目录运行验收并核对报告内的提交号。

## 13 兼容性准入

打开档案时核对整体、各点和已注册模块的版本。遇到未来版本返回 `Incompatible` 且不返回可写会话，包括尝试单独修改共享数据的旧客户端。只有 `NotFound` 允许自动创建。旧档未升级时拒绝直接新建点。首次提升档案结构时文件存储先保护原件。

## 14 档案与点分别迁移

用 `RestructureProfile` 转换共享数据和偏好，每个档案结构版本只执行一次。`PrepareProfileAsync` 可以单独准备没有进度点的档案，候选的 `Migrated` 为真时提交 `Accept()`。普通读档也先准备档案，再运行所选点的 `Restructure`。点级步骤不能直接改共享数据，跨点补偿须通过 `CompensateOnce` 使用稳定领取标识。档案级校验使用 `validateProfile`。来源档案或目标注册表有共享数据或偏好时，每个版本都要给出档案步骤。仅点结构变化时显式注册 `KeepProfile(from)`，仅档案结构变化且仍有点数据时注册 `KeepPoints(from)`。删除档案数据且没有新增档案键时，必须通过显式档案校验。具体的必填字段、余额守恒和引用由游戏校验器验证。当前版本遇到未注册或归属不符的模块会拒绝打开。旧点和回收站按各自版本判断，迁移后的当前层不能残留旧模块。

[计分模板 V3](../templates/features/save/Unity/Assets/PlayerSave/ScoreProgress.cs) 给旧玩家一次升级补偿。V1 或 V2 档案升级时建立零余额，首次提交旧点迁移时通过 `CompensateOnce("legacy-bonus", …)` 同时增加 10 枚金币和一次入账，写入 `@awards/legacy-bonus`。同档案另一个旧点使用相同标识。新建 V3 档案没有升级补偿，未建立的钱包按零显示在工具中。`LoadCandidate.Has(module)` 与 `Get` 使用相同的注册和作用域检查，允许工具区分缺省与已写入的零值。工具只读展示 `coins` 与 `grants`，可能包含候选值。普通包菜单显示已提交的值。这里的发奖仅指本地档案内的金币入账，不涵盖外部服务、独立副本或恢复到领取前的历史版本。

新建档案在首次提交中写入当前 `@schema`。历史无版本档只有显示名或完全为空时按新档处理，有进度、共享值或偏好时从 V1 迁移。改名不能触发老玩家补偿。除结构版本外，框架元数据目前只支持版本 1，发现未来版本时拒绝打开并保留原档。

若 V2 已错误提升版本且仍含 `oldbalance`，应发布 V3，在 1→2 和 2→3 档案步骤中都使用 `d.RenameProfileModule(oldBalance, balance)`。只存在旧值时原值转入新模块，只存在新值或都没有时保持原状。两者并存返回 `Invalid`，保留原档，需依据游戏流水另行裁定。先在副本预演，再经正常迁移提交保护原件。[文件存储回归](../tests/AiNative.Save.Tests/StorageTests.cs)覆盖四种组合及重开。

## 15 恢复与最终验证

回收、还原和到期清理不能混入普通修改、续玩指针或迁移。先单独恢复，再通过迁移候选修改。候选提交前以实际最终数据再次执行档案、点级业务校验，避免预演之后的修改破坏领取记录和余额约束。校验函数需只读、可重复执行。

## 18 未完成写入与换局

每个已接收请求在会话内按顺序编号。失败时保留目标、操作和采集版本。只有后续同目标、持久化强度不低于原请求的一笔成功提交覆盖全部内容时才解除该失败。旧回执、另一存档点的共享数据和续玩位置、单独清理回收站都不能代替失败的事务。`DiscardFailed(point)` 在队列空闲且没有待核对提交时明确放弃该目标的失败，之后才标记的新变化仍须保存。即使没有提前标记变化，`DirtyKeys` 和 `FlushAsync` 仍报告未写完的内容。冲突时在安全边界重新采集，不重放旧镜像。安装候选前先等待 `IsCurrentAsync()` 复查磁盘基线，返回主线程再核对本局身份。切换档案可在 `CloseAsync` 的 `beforeClose` 中同步安装候选，抛出异常会保留旧会话。

## 20 主动退出与切档

在 Unity 主线程订阅 `SaveBeforeExit`，由玩法在安全边界导出最后变化。主动离场可先调用 `FlushBeforeExitAsync`，失败时保留现场。支持取消退出的 Player 使用 `Application.wantsToQuit` 等待采集和落盘，失败发出 `ExitBlocked`，玩家明确放弃才能调用 `DiscardAndQuit`。平台强制终止、Editor 停止和系统挂起仍依靠已发布进度。定时与失焦通知合并，最小间隔一秒。开档期间或实时输入尚未消费时，通知保留到可以采集时。`HasPendingLocalInput` 只读取队列状态。开档提交结果未明时，先重试同一档案，核对前禁止放弃退出和切档。没有当前档案时仍会询问退出回调，等待期间若服务、档案或订阅者变化，本次退出失败。

切档使用 `OpenAsync` 的 prepare 异步准备数据，在旧会话完成写入后调用 install 同步安装。失败由玩法撤回界面修改，旧会话仍可用。同 ID 重试也要检查注册表与验证器。普通档案无法打开时可先检查恢复来源，玩家确认回退影响后才使用 `RestoreConfirmedAsync`。

## 21 档案与冒险目录

`ListProfilesAsync` 只读已发布清单和标题、时间及版本元数据。能列出不等于正文可加载。旧档缺少时间时保留空值。稳定档案标识和 `RenameAsync` 的显示名分开。`NewSlot` 创建新的冒险身份，首次成功保存后可在目录中找到。读档使用 `SelectSlot` 建立新的会话身份。`NextAuto` 默认轮换三个点。整槽 `RecycleAsync` 一次移走该槽各点并清理指向它的续玩位置，保留其他冒险和共享成果。

## 22 模板中的存取与恢复

每局使用独立的冒险槽。已有存档时，空闲的新局在玩家输入前不会自动抢走续玩位置。手动 A、B 及三个轮换自动点保留在各自冒险中。Browse saves 循环查看，Load selected 加载当前选择。New game、读档、返回联机菜单前若有变化，选择保存、放弃或取消。保存失败可以重试，位置写入失败只重试位置。若 A 保存失败，读取 B 前先补存 A 的完整正文和共享进度，再确认 B 的续玩位置。两次成功后可正常退出。较早回执和较低持久化等级都不能清除新失败。跳过位置不会放弃变更过的摘要。若其他会话已经保存，选择 Skip position 可保留本局，读取最新档案后改用新槽，磁盘中的续玩位置不变。`SkipPositionAsync` 在有其他写入失败、脏标记或未核对回执时拒绝操作。`ReplaceLocal` 返回 true 后候选才由宿主负责释放。准备失败保留原局，旧局释放或首次呈现失败会清空局引用并提供 New game 重建入口。主动退出失败将停留在游戏中，待核对时不能放弃退出。文件损坏或旧数据不符合当前游戏规则时，可以浏览通过预演的恢复点。整档回退需要再次确认。只有回收站损坏时，Rescue copy 会分页列出舍弃项，经确认后写入新的 rescue- 档案，原件保留。重启后若原档仍损坏，可用 Open copy 打开救援档。手动和自动都使用普通一致性提交，不承诺设备断电后持久化。

## 01 档案与内存存储

游戏显式声明模块的稳定标识、数据版本和归属。普通 JSON 支持公开字段与属性。裁剪环境优先使用显式编解码器。标识使用小写 ASCII 字母、数字、短横线和下划线，最长 80 字符。下列示例从空内存创建档案，已有档案用 `OpenProfileAsync`，只在明确返回 `NotFound` 时创建。

```csharp
var score = SaveModule<int>.Json("score", 1, SaveScope.Point, value => value >= 0);
var registry = new SaveRegistry(score);
var store = new MemorySaveStore();
var opened = await ProfileSession.CreateProfileAsync(store, registry, "player");
if (opened.Session is ProfileSession session)
{
    var point = new SavePoint("adventure", "manual");
    session.MarkChanged(point, score);
    SaveChange change = session.Begin(point).Set(score, 7).Describe("7").ContinueHere();
    SaveResult result = await session.CommitAsync(change);
    // 仅在 result.Succeeded 时确认这次保存。冲突时从最新档案重新采集。
    await session.CloseAsync();
}
```

在玩法所有者允许的时机调用 Set，编码结果独立于原对象。修改进度时重新提供摘要，省略则清空旧摘要。关联的共享模块在同一 change 上 Set。不同结构版本必须先迁移。内存存储在实例释放后丢失，不提供强持久化。

运行 `dotnet test tests/AiNative.Save.Tests` 验证核心行为。运行 `python scripts/check_architecture.py` 验证声明依赖。

## 02 文件存储

将内存实例换为 `new FileSaveStore(root)`，每个游戏显式选择自己的根目录。每次提交独占该档案的文件租约，核对父提交和序号，按 SHA-256 复用内容，校验清单后交替替换 head-0 与 head-1。读取时持共享租约并复制数据。只读本机文件系统，依赖同一目录内原子替换与文件共享锁，未验证网络盘。强持久化请求在写入前被拒绝。

`SaveBlock.SameContent(int version, ReadOnlySpan<byte> bytes)` 比较版本和完整正文，不保留传入缓冲。文件存储在一次父代校验中按版本和摘要分组，逐键比较，归还租用的缓冲前清空内容。已删除或版本、长度不匹配的块仍须通过父代摘要校验。写完候选后重新打开每个不同的正文文件并完整复验。重开档案时仅在本次读取内共享同版本、同摘要的不可变块。macOS 走系统 CommonCrypto，其他平台沿用 .NET SHA-256，文件格式和提交点不变。

`StorageTests.KillWriterAndReopen` 在发布前后分别阻塞子进程，验证竞争写入失败，再由父进程强制结束子进程并重新打开。该用例不模拟设备断电。

## 03 迁移与配置校验

以 `new SaveRegistry(2, score, wallet)` 声明结构版本，使用相同目标版本的 `MigrationPlan`。每个 Restructure 步骤负责一次结构升级，声明要读取、移除和写入的模块。Upgrade 每次只提高一个模块版本。转换后统一校验当前点、共享模块和游戏提供的引用约束。迁移后的点摘要由 `MigrationPlan` 的可选 `describePoint` 规则从校验通过的只读候选重建。没有规则时清空旧值，`PointSummary.HasText` 为假，菜单显示未提供摘要。`Describe`、迁移重建、包导出和导入统一按 UTF-8 编码计算，上限为 `PointSummary.MaxUtf8Bytes`（4096 字节）。

`PrepareLoadAsync` 只在副本上执行。游戏准备资源后调用候选的 IsCurrentAsync 核对磁盘，再用 IsCurrent 复核内存，成功安装后通过 Accept 生成待提交变化。旧版不能写入曾被更高结构版本更新的档案。补偿使用稳定的业务标识和 CompensateOnce。批量处理不同点时，每次从最新提交重新准备。参见[跨点补偿及跳版本测试](../tests/AiNative.Save.Tests/MigrationTests.cs)。

## 04 恢复和空间管理

文件实现默认沿已发布的清单保留最近三代。损坏或成对的提交入口缺失时阻止写入，调用 InspectRecovery 查看可验证的进度。展示时间、进度和共享成果回退影响，经玩家确认才调用 RestoreConfirmed。确认时再次核对入口，恢复发布新提交并隔离受损原件。恢复后重新打开档案。

迁移提交前保存独立副本，也可显式 CreateBackup。Collect 只回收超出三代、无引用的内容与废弃临时文件，损坏的历史会阻止清理。备份和隔离目录独立保留，需计入磁盘预算。管理操作遇到访问失败可能抛出文件异常，宿主须提示并停止清理。逻辑删除通过 Recycle 暂存，默认七天，RestoreRecycled 按到期时间找回，可通过 PurgeExpired 显式清理到期项，常规写入也会按维护周期检查。

## 05 排队与结果核对

手动 CommitAsync 和 RequestAutoSave 共用每个会话的串行队列，最多等待 16 项。自动请求先检查 Accepted，再等待 Completion。只有相同基线、目标和覆盖范围的等待中自动请求可以合并，Merged 的 CommitId 指向替代请求。前一项写入已改变基线时返回 Conflict，宿主须重新采集。手动保存、永久奖励使用 CommitAsync。

待确认时禁止提交和清理，先 ResolveCommitAsync 核对原标识。通过 DirtyKeys、LastStatus、LastSavedUtc、ConsecutiveFailures 和 QueueDepth 提示玩家。主动离开前导出变化并等待 CloseAsync。失败后可重试，玩家确认放弃后才传 discardUnsaved，结果未明时仍需核对。超时由调用方的取消令牌控制，发布后不报告取消。

## 06 模板应用入口

生成工程在场景启动时显式调用 `GameApplication.Open`，首个视图负责触发一次应用启动。增装存档引入 `GameApplication.Save.cs`，其 `ConfigureSave` 注册服务并保存视图挂接入口。场景重载复用应用服务，每个视图只挂接一次菜单。联机模式通过 `ConfigureRooms` 装配房间入口。常规 `prepare` 恢复声明依赖与生成物，旧物理加载器迁移由[显式升级](game-tools.md#准备与源码所有权)处理。从游戏根目录使用目标版本框架的 scripts/game.py upgrade 先查看预演（旧版脚本无法识别新入口），只有明确应用时才迁移可识别的旧入口，遇到定制入口保留源文件并提示差异。

## 07 UnityCore.Save 与 Basic

通过 `python scripts/game.py create <空目录> --save --non-interactive` 创建游戏。后装使用游戏根目录下的 `python Framework/scripts/game.py add save`。GameApplication 装配应用级 SaveService，存储位于 persistentDataPath 下的 saves，Editor 使用独立的 saves-dev。服务负责定时、暂停和失焦通知，并在支持拦截退出的平台等待宿主完成退出前采集。GameSessionView 用对局代次及操作版本隔离迟到的加载。计分模板提供两个手动点、三个轮换自动点、继续与重试按钮。启动后未发生变化的初始局不触发自动保存。开档失败时显示 Temporary game，可以继续游玩。Retry 会重新打开原档并为临时局单独保存，重开时可以选择保存、放弃或取消。退出被拦截后可取消退出、重试保存或明确放弃。实时局在终局停止时清掉不能再推进的积压时间，尚未处理的输入仍会阻止存档和切局。

`GameSessionView.CanSaveLocal` 要求本地会话健康、未在加载、没有待处理输入或整步积压。手动和自动保存、申请读档暂停共用该条件。读档确认期间允许为即将离开的对局保存保护副本，仍须满足故障、输入和积压检查。已结束的对局清空未用的步数。模拟或观察失败后须另开健康对局，单纯呈现异常保留已提交的修订号。见[宿主验证](architecture-batch-03.md#共享固定步驱动)。

`verify_save_player.py` 会在隔离的 Editor 中占用档案租约并检查重开、失焦补存和原档保留。Windows 验收 Player 在重启验证后再次持有该租约，实际请求退出、取消并重试，归档增加 `locked.log`。旧归档不包含该项证据。

Windows 运行 `python scripts/verify_save_player.py C:/temp/UniqueSaveTest`，目录及项目名必须全新。验收版从冻结的双点 V1 样本启动，使用 EventSystem 射线检测和指针事件加载 A、加一分并保存。重开后从 8 分继续，读取 B 仍为 12 分。普通版另行启动，验证首次建档和程序集隔离。两者的检查都不包括实体鼠标点击。

本地验收记录为 2026-12-16，Windows x64，Unity 6000.3.23f1，提交 `bbaac85`。上述 IL2CPP 专用 Player 两个进程的标记均通过。早期 `874c74f` 模板另跑了两个原有 PlayMode 用例，未据此宣称双 Domain Reload 或移动端通过。

### 当前边界与验证

- 已安装候选对局后，更新最近续玩位置失败须单独提示。结果未知时先核对原提交，不能重复安装。相关反例见[第 06 批](architecture-batch-06.md#读档与续玩)。
- 试调分支只能导出实验记录。普通进度须等恢复已校验的正式状态或正式开局后再写。球赛试调替换时的配置关联见 [P0-06](architecture-remediation.md#p0-06-试调与存档)。
- 专项构建证据按被测版本和模板解释。两款示例各自核对普通 Player 的启动参数、存储目录和偏好归属，见 [P0-09](architecture-remediation.md#p0-09-正式-player-隔离)。

## 08 GridGame 回合与偏好

在主菜单调用 GridUiApplication.SwitchPlayerAsync 切换档案。默认档首次导入启动时读取的旧语言和改键，导入标记、语言、绑定一起提交。其他档案从游戏默认值开始。切换期间暂停菜单导航，旧语言和改键回调只能投递到创建时的会话。原模块负责验证设置并可在未接入存档的游戏中继续使用 PlayerPrefs。

`GridGameBootstrap.SaveTurnAsync` 仅保存已稳定的正式回合。`LoadTurnAsync` 核对档案、会话、配置和构建环境，通过 `StateCodec.Restore` 验证后交给棋盘预装流程。返回类型由 `SaveStatus` 改为 `GridTurnLoad`，调用方保留这份结果直到续玩步骤结束。

| 结果 | 调用方处理 |
| --- | --- |
| `Installed == false` | 读取 `LoadStatus` 报告失败。候选验证未通过时仍保留原局，`ContinueStatus` 为空。 |
| 已安装且 `ContinueStatus == Success` | 对局和续玩位置都已就绪。 |
| 已安装且 `ContinueStatus == OutcomeUnknown` | 显示已读档、续玩位置待确认。保留 `UnconfirmedCommit`，存储抛错时可查看 `ContinueError`。调用原结果的 `RetryContinueAsync()` 先查原提交。 |
| 已安装且续玩位置写入失败 | 显示已读档、续玩位置待更新。用同一方法重试。若基线已变或对局已替换，返回 `Conflict`，不覆盖较新的位置。 |

保存、读档和显式重试按宿主互斥。确认成功不再写入。只有核对出原提交确实未发布且原会话、对局和基线仍有效时才允许重写。退出场景后仍可核对未知结果。不得为重试再次安装、发奖或发送进入事件。棋盘示例目前没有永久奖励。

此处保存 v2 精确快照，不能跨不兼容的玩法版本恢复。运行 `python scripts/unity_grid.py verify --output TestResults/grid-save`，使用新输出目录。

GridGame 的终局重开与自动返回共用离场保存。调用 Restart 后等待 SaveBusy 解除，并核对 TurnStatus。提交失败保留当前棋盘，允许重试或明确放弃。结果未明时先核对原提交。

GridGame 在 Windows Editor 6000.3.23f1 上按上述命令复验 `9bf3074`。两种 Domain Reload 各通过 23 个 PlayMode 用例，联网网关用例各跳过 1 个。两项编辑器循环通过，四组速度与重载组合均匹配 CLI 的 16 个检查点。图形输入用例依赖窗口焦点，验收时应独占交互桌面。

## 09 球赛与挑战模板

PhysicsSandbox 本地球赛由 `SandboxFrontend.SaveMatchAsync` 保存。试调期间和结束记录后仍属实验的分支均返回 `Busy`。在当前试调中切回原正式检查点并结束记录，或重新正式开局，才可保存。重新从实验局建立检查点仍保留实验标记。跳跃仍暂存、设备缓冲未清、已提交命令未执行、非终局积压整步或模拟故障时返回 Busy，不在暂停期间补步。返回本地菜单后 ResumeMatchAsync 核对模式、导航代次、配置和物理环境，先准备世界与显示。传入 restartAtKickoff 为 true 表示明确选择用原种子重新开球，之前的对局进度不会保留。终局没有待处理输入时可以保存，不再等待已经停止的物理步。启动期间档案被占用可在租约释放后重试打开原档。联机不可用这条路径读写比赛。

为 turn-based、realtime 和 realtime-physics 创建项目时都可以加 `--save`。前两种仅在兼容构建恢复模拟，后者明确显示 Restart，保存的是关卡起点。模板场景重载时沿用相同模块，候选局也要启用本地轮流操作。旧版自定义 ChallengeScreen 需把本地设置移到 ConfigureLocal。普通 prepare 不覆盖游戏代码。

Windows Editor 6000.3.23f1 在 `9fa988d` 所含球赛代码上运行 `python scripts/unity_physics.py verify`，两种 Domain Reload 分别通过 63 项 PlayMode、28 项退出检查，八组 CLI 比对通过。回合制项目同版本运行两项 PlayMode 通过，包括保存后重载场景并由第二席继续。

## 10 生成代码与存档包

游戏在独立数据类型上声明 SaveContract 和 SaveField，未标记属性忽略。工具调用 `SaveCode.Generate<T>()` 取得 Description 和 Source。生成的 C# 随游戏编译，通过 Create 注册游戏校验。首版支持公开的非泛型类型、公开可读写的 int、long、bool 和非空 string 属性。数值上下限参与校验。FormerName 只提示历史名称，改名仍需显式迁移。对照[声明](../tests/scaffold/SaveSample.cs)、[生成物](../tests/scaffold/SaveSampleCodec.cs)及[编译与导入测试](../tests/AiNative.Save.Tests/PackageTests.cs)。

SavePackage.Export 可按档案、槽、点导出，排除回收站。整档包包含游戏数据，应按原档保护。Diagnostics 仅含修订号、块数与总字节数。Preview 仅接受当前结构和注册模块，检查游戏、摘要、键范围及游戏传入的整体校验。摘要用于检查传输损坏，无法证明来源。包上限 32 MiB，含编码开销。

默认对新档案 Apply。已有目标需要明确确认，文件存储在发布前备份，再次核对基线。向有旧版档案数据的目标按点或槽导入前，先完成档案迁移，避免跳过补偿。按点或槽替换只覆盖对应范围，保留共享进度，移除已失效的续玩位置。若新档缺少所需共享数据，游戏校验应拒绝导入。AI 和自动化使用宿主指定的隔离目录，工具库不自行查找玩家文件。

## 11 Editor 和命令行工具

Basic 模板的 `Tools > AI Native > Player Saves` 使用 saves-test/game，独立于 saves-dev 和正式 saves。先执行预填的 construct，再用 Fields、List player 查看。Play from requested test point 从请求中提取 profile、slot 和 point，先验证，下一次进场时只加载一次。若安装联机菜单，先在菜单点击 Single。恢复按钮只对测试 player 的最近独立备份生效。

在仓库根目录执行 `dotnet run --project examples/AiNative.Examples.Runner -- save demo`，每次输入一行 JSON。demo 是测试标识，落盘到 TestResults/save-tools/demo。Runner 启动命令创建真实计分模拟并返回初始观察值。命令失败查看每行的 ok 和 code。第一个存档用以下请求构造。

```jsonl
{"op":"construct","profile":"player","slot":"story","point":"a","field":"score","value":7}
{"op":"preview","profile":"player","slot":"story","point":"a","field":"score","value":9}
{"op":"start","profile":"player","slot":"story","point":"a"}
```

将 preview 改成 apply 并加入返回的 baseline 字符串才会提交。仅迁移时省略 field 和 value。undo 需要 profile 与最近一次提交后的 baseline，同一操作实例支持撤销一次。copy 使用 profile、target，目标必须不存在。inspect 和 validate 使用 profile、slot、point，diff 另给 otherSlot、otherPoint。迁移在候选副本执行，不确认推测的变化原因。敏感和未知字段不输出，派生的 best 只随游戏规则变化。当前内置配方仅演示 Basic 的整数字段，其他游戏自行实现 ISaveRecipe。

`python scripts/verify_save_player.py <新目录>` 会在隔离工程中验证开关 Domain Reload、构建普通与验收 Windows IL2CPP，并核对托管程序集和生成的 C++。测试脚本和启动参数不随普通发行工程安装。编解码器生成源码的验证在模板脚本中显式接入。

## 12 回归与发布报告

在仓库根目录使用独立的新输出目录。Quick 和 Full 遇到失败返回 1。Release 在检查成功但平台证据不足时返回 2。下列路径仅为本地示例。

```powershell
python scripts/verify_saves.py Quick --output TestResults/save-quick
python scripts/verify_saves.py Full --seed 42 --output TestResults/save-full
python scripts/verify_save_player.py C:/temp/SaveWindowsUnique --archive TestResults/save-player
python scripts/verify_saves.py Release --player-project TestResults/save-player --output TestResults/save-release
```

Quick 包括架构检查、排除 `StorageTests` 后的存档测试（部分仍会使用临时目录和文件存储）和[七个固定样本](../examples/data/save-cases.jsonl)。Full 另用冻结的 V1 档案执行两份独立升级、三次强杀、回执核对和有条件重试，确认只加一次分。历史验收 Runner 保存原操作的基线，在档案内随加分提交原操作回执。首次重做在发布后再次强杀，重复使用原操作号也不会再加分。正式游戏需要用自己的业务操作标识及流水实现同一约束。Full 同时运行文件存储、杀进程、升级保护、回收、低空间和写盘报满注入测试，加入 14 个两两组合和 32 个固定种子变异。Gameplay 实际推进模拟，Constructed 直接构造历史字段，不证明可通过实玩达到。Invalid 明确标记违反的条件和拒绝结果。每行记录输入、期望、实际及原档是否保持。预期由样本指定。

取证文件为 report.json、cases.jsonl 和测试结果。报告包含提交、种子、宿主、跳过项和未验证项。样本执行失败时保存 `failed.jsonl`，按 `reproduce` 参数执行。构建、单元测试或平台证据失败时查看报告与对应日志。仅 Quick 接受局部重放。也可把单条原始样本送给 Examples.Runner 的 save-batch 命令。单独将旧档的预期 7 改为 8 后已验证首次失败与重放逐字节一致。

[Player 取证](../scripts/verify_save_player.py)与[归档复核](../scripts/verify_saves.py)共用检查。验证 Editor 两种启动用例、普通版和验收版程序集清单、升级与重启结果、计时日志顺序及指标。归档还要核对 `timing.json` 与原始日志、框架版本。分配计数不可用时记为未验证。详见[第 08 批平台证据](architecture-batch-08.md#平台证据与未解决项)。

### Windows 双点升级和普通包启动

2026-12-16 在 Windows x64、Unity 6000.3.23f1 使用提交 `a6c8750` 生成独立项目。Editor 两种 Domain Reload 都从 23 分启动，取消读档保留当前 24 分，选择保存再读档时重新打开磁盘确认手动点 23 分、自动副本 24 分。普通 IL2CPP 包单独启动，首次建档清单和内容摘要通过核对。验收包通过真实菜单射线检测和模拟指针输入从冻结 V1 样本加载 A 的 7 分，加一分保存，重启继续到 8 分。B 和最高分均为 12 分。归档和原始项目的判定结果一致。

约 1 MiB，十个模块，每组 200 次。下表时间为毫秒，写入量为整组的内容字节计数。两组队列峰值均为 1。

| 方式 | 采集 P95 | 应用 P95 | 端到端 P50 / P95 / P99 | 写入字节 | 采样托管峰值字节 |
| --- | ---: | ---: | --- | ---: | ---: |
| 完整 | 0.918 | 0.837 | 45.08 / 83.38 / 90.12 | 210175312 | 6705152 |
| 单模块变化 | 0.190 | 0.750 | 40.92 / 70.41 / 74.01 | 21430912 | 7598080 |

采集分配计数不可用，仍需对应构建的分配跟踪。采样托管峰值与分配量是不同指标。基线未覆盖真实磁盘耗尽和设备挂起或终止，不作为发布批准。每次合并改变提交号后须按新版本重新取证。

### Windows 首轮基线

2026-12-16，Windows x64，Unity 6000.3.23f1，IL2CPP，提交 `6d18f0a`。开关 Domain Reload 均从隔离测试点启动到 23 分。普通和验收构建核对托管程序集与生成的 C++，排除工具和编辑器程序集，仅验收版包含驱动。旧版 7 分读入后加分保存，第二次启动继续到 8 分，另一存档点和共享最高分保持 12。

十个模块各 104858 字节，同一台机器，每组预热 10 次、串行记录 200 次，关闭截图及压缩。下表耗时单位为毫秒，依次为 P50、P95、P99。

| 场景 | 主线程采集 | 提交端到端 | 主线程解码应用 | 逻辑写入字节 | 读档期间采样托管内存峰值 |
| --- | --- | --- | --- | --- | --- |
| 全部模块 | 0.46 / 0.80 / 2.06 | 47.49 / 60.39 / 63.10 | 0.42 / 0.75 / 1.34 | 210080112 | 7241728 |
| 单模块变化 | 0.08 / 0.18 / 0.21 | 42.96 / 71.14 / 75.66 | 0.48 / 0.91 / 1.35 | 21335712 | 6307840 |

采集计至调用提交前，端到端从开始采集计至提交返回。应用测量读取并核对十个模块，不含场景和资源重建。逻辑写入量按新增不可变内容及替换的提交记录折算。两组队列采样峰值均为 1。托管分配计数器全零，报告记为不可用。增量节约了写入量，此次端到端 P95 较高，仍需分析校验与存储延迟。上述数字仅作观察。

### 发布边界

首轮基线缺少实际磁盘耗尽、目标设备挂起和终止的证据。当前 Release 按所选目标分别检查这些项目，强持久化声明还需受控断电验证。强持久化请求继续返回 UnsupportedDurability。报告明确保留这些缺项，尚不能据此批准商业发行。Windows 专项验收使用[现有授权工作流](../.github/workflows/unity.yml)的 Player 开关，托管无头 CI 只运行 Full。

## 游戏提交校验与偏好回执

可通过 `SaveRegistry(版本, 校验委托, 模块...)` 校验即将提交的完整镜像。计分模板对所有活动点检查最高分，普通写入和只写共享模块也要通过。低层存储仅负责完整性及原子发布。

GridGame 首次导入用 `TryReadLegacy` 区分无值、合法和损坏。解析失败不标记导入完成，修正来源后可在菜单重试。`GameInput.SavePreferences()` 返回 `Task<bool>`，`RememberBindings` 委托也须返回真实写入结果。切换或服务不可用时返回失败。布局变化使用 `InstallProfile` 先准备新设备，再接管输入，安装失败保留之前的配置。
