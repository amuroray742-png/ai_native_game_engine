# 玩家存档使用与验证

[功能设计](save-proposal.md)和[交付计划](save-review.md)描述目标。本文按批次记录代码入口与复验方式，未实测的平台不作发布承诺。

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

`StorageTests.KillWriterAndReopen` 在发布前后分别阻塞子进程，验证竞争写入失败，再由父进程强制结束子进程并重新打开。该用例不模拟设备断电。

## 03 迁移与配置校验

以 `new SaveRegistry(2, score, wallet)` 声明结构版本，使用相同目标版本的 `MigrationPlan`。每个 Restructure 步骤负责一次结构升级，声明要读取、移除和写入的模块。Upgrade 每次只提高一个模块版本。转换后统一校验当前点、共享模块和游戏提供的引用约束。旧摘要在迁移后清空，由游戏重新提供。

`PrepareLoadAsync` 只在副本上执行。游戏准备资源后再核对候选的 IsCurrent，成功安装后通过 Accept 生成待提交变化。旧版不能写入曾被更高结构版本更新的档案。补偿使用稳定的业务标识和 CompensateOnce。批量处理不同点时，每次从最新提交重新准备。参见[跨点补偿及跳版本测试](../tests/AiNative.Save.Tests/MigrationTests.cs)。

## 04 恢复和空间管理

文件实现默认沿已发布的清单保留最近三代。损坏或成对的提交入口缺失时阻止写入，调用 InspectRecovery 查看可验证的进度。展示时间、进度和共享成果回退影响，经玩家确认才调用 RestoreConfirmed。确认时再次核对入口，恢复发布新提交并隔离受损原件。恢复后重新打开档案。

迁移提交前保存独立副本，也可显式 CreateBackup。Collect 只回收超出三代、无引用的内容与废弃临时文件，损坏的历史会阻止清理。备份和隔离目录独立保留，需计入磁盘预算。管理操作遇到访问失败可能抛出文件异常，宿主须提示并停止清理。逻辑删除通过 Recycle 暂存，默认七天，RestoreRecycled 按到期时间找回，PurgeExpired 显式清理到期项。

## 05 排队与结果核对

手动 CommitAsync 和 RequestAutoSave 共用每个会话的串行队列，最多等待 16 项。自动请求先检查 Accepted，再等待 Completion。只有相同基线、目标和覆盖范围的等待中自动请求可以合并，Merged 的 CommitId 指向替代请求。前一项写入已改变基线时返回 Conflict，宿主须重新采集。手动保存、永久奖励使用 CommitAsync。

待确认时禁止提交和清理，先 ResolveCommitAsync 核对原标识。通过 DirtyKeys、LastStatus、LastSavedUtc、ConsecutiveFailures 和 QueueDepth 提示玩家。主动离开前导出变化并等待 CloseAsync。失败后可重试，玩家确认放弃后才传 discardUnsaved，结果未明时仍需核对。超时由调用方的取消令牌控制，发布后不报告取消。

## 06 模板应用入口

生成工程在场景启动时显式调用 `GameApplication.Open`，首个视图负责触发一次应用启动。增装存档引入 `GameApplication.Save.cs`，其 `ConfigureSave` 注册服务并保存视图挂接入口。场景重载复用应用服务，每个视图只挂接一次菜单。联机模式通过 `ConfigureRooms` 装配房间入口。常规 `prepare` 恢复声明依赖与生成物，旧物理加载器迁移由[显式升级](game-tools.md#准备与源码所有权)处理。从游戏根目录使用目标版本框架的 scripts/game.py upgrade 先查看预演（旧版脚本无法识别新入口），只有明确应用时才迁移可识别的旧入口，遇到定制入口保留源文件并提示差异。

## 07 UnityCore.Save 与 Basic

通过 `python scripts/game.py create <空目录> --save --non-interactive` 创建游戏。后装使用游戏根目录下的 `python Framework/scripts/game.py add save`。GameApplication 装配应用级 SaveService，存储位于 persistentDataPath 下的 saves，Editor 使用独立的 saves-dev。服务只提出定时、暂停或失焦请求，由宿主在安全边界导出。GameSessionView 用对局代次及操作版本隔离迟到的加载。计分模板提供两个手动点、独立自动点、继续与重试按钮。启动后未发生变化的初始局不触发自动保存。

`GameSessionView.CanSaveLocal` 要求本地会话健康、未在加载、没有待处理输入或整步积压。手动保存、自动保存、关卡配置保存、快照捕获和申请读档暂停共用该条件。已结束的对局清空未用的步数。模拟或观察失败后须另开健康对局，单纯呈现异常保留已提交的修订号。见[宿主验证](architecture-batch-03.md#共享固定步驱动)。

Windows 运行 `python scripts/verify_save_player.py C:/temp/UniqueSaveTest`，目录及项目名必须全新。脚本只在独立验收工程中加入测试驱动，构建 Windows x64 IL2CPP，首次启动构造旧版 7、12 分存档，调用真实菜单加载 A 并加分保存。再次启动从 8 分继续，读 B 仍为 12 分。两个进程分别输出 SAVE_OK upgrade 和 SAVE_OK restart。仅调用按钮与断言文字，布局与实体点击需另验。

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

GridGame 在 Windows Editor 6000.3.23f1 上按上述命令复验 `9bf3074`。两种 Domain Reload 各通过 23 个 PlayMode 用例，联网网关用例各跳过 1 个。两项编辑器循环通过，四组速度与重载组合均匹配 CLI 的 16 个检查点。图形输入用例依赖窗口焦点，验收时应独占交互桌面。

## 09 球赛与挑战模板

PhysicsSandbox 本地球赛由 `SandboxFrontend.SaveMatchAsync` 保存。试调期间和结束记录后仍属实验的分支均返回 `Busy`。在当前试调中切回原正式检查点并结束记录，或重新正式开局，才可保存。重新从实验局建立检查点仍保留实验标记。跳跃仍暂存、设备缓冲未清、已提交命令未执行、积压整步或模拟故障时返回 Busy，不在暂停期间补步。返回本地菜单后 ResumeMatchAsync 核对模式、导航代次、配置和物理环境，先准备世界与显示。传入 restartAtKickoff 为 true 表示明确选择用原种子重新开球，之前的对局进度不会保留。联机不可用这条路径读写比赛。

为 turn-based、realtime 和 realtime-physics 创建项目时都可以加 `--save`。前两种仅在兼容构建恢复模拟，后者明确显示 Restart，保存的是关卡起点。模板场景重载时沿用相同模块，候选局也要启用本地轮流操作。旧版自定义 ChallengeScreen 需把本地设置移到 ConfigureLocal。普通 prepare 不覆盖游戏代码。

Windows Editor 6000.3.23f1 在 `9fa988d` 所含球赛代码上运行 `python scripts/unity_physics.py verify`，两种 Domain Reload 分别通过 63 项 PlayMode、28 项退出检查，八组 CLI 比对通过。回合制项目同版本运行两项 PlayMode 通过，包括保存后重载场景并由第二席继续。

## 10 生成代码与存档包

游戏在独立数据类型上声明 SaveContract 和 SaveField，未标记属性忽略。工具调用 `SaveCode.Generate<T>()` 取得 Description 和 Source。生成的 C# 随游戏编译，通过 Create 注册游戏校验。首版支持公开的非泛型类型、公开可读写的 int、long、bool 和非空 string 属性。数值上下限参与校验。FormerName 只提示历史名称，改名仍需显式迁移。对照[声明](../tests/scaffold/SaveSample.cs)、[生成物](../tests/scaffold/SaveSampleCodec.cs)及[编译与导入测试](../tests/AiNative.Save.Tests/PackageTests.cs)。

SavePackage.Export 可按档案、槽、点导出，排除回收站。整档包包含游戏数据，应按原档保护。Diagnostics 仅含修订号、块数与总字节数。Preview 仅接受当前结构和注册模块，检查游戏、摘要、键范围及游戏传入的整体校验。摘要用于检查传输损坏，无法证明来源。包上限 32 MiB，含编码开销。

默认对新档案 Apply。已有目标需要明确确认，文件存储在发布前备份，再次核对基线。按点或槽替换只覆盖对应范围，保留共享进度，移除已失效的续玩位置。若新档缺少所需共享数据，游戏校验应拒绝导入。AI 和自动化使用宿主指定的隔离目录，工具库不自行查找玩家文件。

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

Quick 包括架构检查、排除 `StorageTests` 后的存档测试（部分仍会使用临时目录和文件存储）和[七个固定样本](../examples/data/save-cases.jsonl)。Full 同时运行文件存储、杀进程、升级保护、回收、低空间和写盘报满注入测试，加入 14 个两两组合和 32 个固定种子变异。Gameplay 实际推进模拟，Constructed 直接构造历史字段，不证明可通过实玩达到。Invalid 明确标记违反的条件和拒绝结果。每行记录输入、期望、实际及原档是否保持。预期由样本指定。

取证文件为 report.json、cases.jsonl 和测试结果。报告包含提交、种子、宿主、跳过项和未验证项。样本执行失败时保存 `failed.jsonl`，按 `reproduce` 参数执行。构建、单元测试或平台证据失败时查看报告与对应日志。仅 Quick 接受局部重放。也可把单条原始样本送给 Examples.Runner 的 save-batch 命令。单独将旧档的预期 7 改为 8 后已验证首次失败与重放逐字节一致。

[Player 取证](../scripts/verify_save_player.py)与[归档复核](../scripts/verify_saves.py)共用检查。验证 Editor 两种启动用例、普通版和验收版程序集清单、升级与重启结果、计时日志顺序及指标。归档还要核对 `timing.json` 与原始日志、框架版本。分配计数不可用时记为未验证。详见[第 08 批平台证据](architecture-batch-08.md#平台证据与未解决项)。

### Windows 首轮基线

2026-12-16，Windows x64，Unity 6000.3.23f1，IL2CPP，提交 `6d18f0a`。开关 Domain Reload 均从隔离测试点启动到 23 分。普通和验收构建核对托管程序集与生成的 C++，排除工具和编辑器程序集，仅验收版包含驱动。旧版 7 分读入后加分保存，第二次启动继续到 8 分，另一存档点和共享最高分保持 12。

十个模块各 104858 字节，同一台机器，每组预热 10 次、串行记录 200 次，关闭截图及压缩。下表耗时单位为毫秒，依次为 P50、P95、P99。

| 场景 | 主线程采集 | 提交端到端 | 主线程解码应用 | 逻辑写入字节 | 读档期间采样托管内存峰值 |
| --- | --- | --- | --- | --- | --- |
| 全部模块 | 0.46 / 0.80 / 2.06 | 47.49 / 60.39 / 63.10 | 0.42 / 0.75 / 1.34 | 210080112 | 7241728 |
| 单模块变化 | 0.08 / 0.18 / 0.21 | 42.96 / 71.14 / 75.66 | 0.48 / 0.91 / 1.35 | 21335712 | 6307840 |

采集计至调用提交前，端到端从开始采集计至提交返回。应用测量读取并核对十个模块，不含场景和资源重建。逻辑写入量按新增不可变内容及替换的提交记录折算。两组队列采样峰值均为 1。托管分配计数器全零，报告记为不可用。增量节约了写入量，此次端到端 P95 较高，仍需分析校验与存储延迟。上述数字仅作观察。

### 发布边界

当前 Release 仍缺少真实磁盘耗尽、受控断电、目标设备挂起和终止、移动真机及其他桌面 Player 的证据。强持久化请求继续返回 UnsupportedDurability。报告明确保留这些缺项，尚不能据此批准商业发行。Windows 专项验收使用[现有授权工作流](../.github/workflows/unity.yml)的 Player 开关，托管无头 CI 只运行 Full。
