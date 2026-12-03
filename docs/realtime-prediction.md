# 固定步玩法的客户端预测

联机角色仍由服务端裁定输入和推进 Tick。固定步客户端可以先在自己的临时世界里执行操作，显示即时反馈。收到服务器给自己的观察后，客户端用同一步的观察、已处理请求序号和实际回执重新计算。单机与联机使用同一套玩法规则。

## 新游戏怎么接

使用默认菜单的新工程，在 `Unity/Assets/Multiplayer/RoomApplication.Prediction.cs` 实现下面的可选方法。示例中的 `MyWorld` 是玩法自己的固定步世界。四个函数分别从当前玩家看到的结果恢复世界、提交已有的玩法命令、推进一步、读出可显示的结果。

```csharp
namespace GameRooms
{
    public sealed partial class RoomApplication
    {
        partial void ConfigurePrediction()
        {
            UsePrediction(
                visible => MyWorld.FromVisibleObservation(visible),
                (world, command) => world.Submit(command),
                world => world.Step(),
                world => world.Observe());
        }
    }
}
```

玩法按钮保持调用 `GameSessionView.Submit`。房间负责排队、发送命令和接收确认。等待服务器期间，画面用本机预测的观察更新。服务端事件只在收到对应的权威帧时交给画面。预测世界应实现 `IDisposable`，并包含本次互动可能影响的可见物体，例如球和可移动的箱子。

自定义菜单也可以直接用 `PredictedRoom<TWorld>` 绑定 Unity 的 `JsonRoomSession`。构造时传入三个游戏已有的动作：从本席观察建立可丢弃的世界、执行一种普通游戏命令、推进一固定步。游戏新增命令沿用同一提交入口，无需注册单独的网络消息。房间提供的初始可见观察必须能重建准备预测的部分。服务器应在发送前完成可见性筛选，只发送该席有权取得的数据。

```csharp
// 这三个函数由游戏提供。visible 只包含当前玩家可见的数据。
using var prediction = new PredictedRoom<MyWorld>(
    session, visible => MyWorld.FromVisibleState(visible),
    (world, command) => world.Apply(command), world => world.Step());

// 按钮或输入组件可以连续提交。网络按服务器接受的请求序号发送。
await prediction.SubmitAsync(command);

// 固定时钟给出本地预计显示的 Tick。权威端独立决定实际执行的 Tick。
prediction.Simulation.AdvanceTo(localPresentationTick);
if (prediction.Simulation.World is MyWorld preview) { Draw(preview); }
else { DrawAuthoritativeView(session.Observation); }
```

这里的 `MyWorld` 实现 `IDisposable`。到达相同世界内的新基线时，预测器丢弃旧世界，移除已经处理或被拒绝的输入，再按序重算其余输入。默认最多向前推 24 步，Unity 输入队列最多暂存 16 个推测操作。掉线、退房和更换房间会清空临时世界与队列。

同一房间里，发送下一个操作使用已确认的最大请求序号。例如第 2 条操作的回执先到，而随后送到的画面只处理过第 1 条操作，下一条仍发第 3 号。该画面的预测校正只移除第 1 条。客户端按步呈现可见事件；同一步在成员变化或重连后重发时，只刷新观察。

## PhysicsSandbox 的球和箱子

沙盒对两种推力操作启动预测。一帧带上这一席能看到的全部碰撞物体的位置、旋转、线速度、角速度、活动状态、质量、摩擦与弹性。客户端在临时 Jolt 世界中推进整个可见集合，碰撞带动的箱子与球一起运动。画面把误差平滑收回到新一帧。重开、断线、暂停和恢复从新的权威画面开始。预测对局的碰撞消息不参与服务端规则或存档。

当前示例在 1 至 64 个可见刚体时带上运动数据。更多刚体沿用紧凑显示快照和插值，支持显示 1024 个刚体。新原生桥接通过 `aj_prediction_api` 声明可以从可见运动状态创建临时世界。ABI 4 的原有入口和磁盘存档格式保持兼容，仅有旧原生库的客户端继续使用插值。新沙盒网络字段需要 Unity 客户端和 Worker 一起更新。

球可以在同一步撞动多个箱子。箱子还可以将力传给下一个箱子。只要接触发生在本次本地预测覆盖的物理步内，A 就能在收到包含这次碰撞的服务器快照之前看到相应箱子移动。

### 晚到的推球怎样补算

在 Unity 点推球时，客户端用最近收到的服务器步数和此后经过的时间估算推球步，立即记录到 `push_tick`。连续点击需要排队时，每次点击保留自己的推球步。

服务器按每秒 60 步推进，可将推球提前到原定下一步之前最多 24 步（400 毫秒）。超过窗口的输入从窗口内最早可用的那一步执行。未来步从下一步执行。没有填写 `push_tick` 的推球沿用下一步执行。房间每 6 步保留一次完整物理检查点，恢复到目标步之前，按物理步重放双方的推球。同一步的推球沿用服务器接收顺序。重算包含所有刚体和碰撞，完成后一次替换到新的当前步。其他玩家可能因此看到一次位置校正。

暂停、重新开始、断线冻结和控制面中断都会清空旧历史。增删刚体结算后也从新边界开始计算，避免让推球跨过物体的创建或移除。成功回执里的步数表示服务器已经重算到的当前步。客户端在收到含本次结果的服务器快照时，把画面从正在显示的位置过渡到权威位置。历史重算不会再次发送之前操作的回执。

例如 A 连点两次向右推，第二次还在网络队列里，服务器就发来了包含第一次推球的快照。只要刚体集合相同，客户端在这段短暂的重叠期间继续画出两次推力产生的运动。新快照能延长本地时钟，预留的额外历史最多 24 步，暂存的推球最多 16 次。达到边界时，客户端使用已有的确认进度重新对齐。

## 验证

`SandboxPredictionTests` 让两名客户端基于同一步发出不同推力，在收到 Worker 回报前先画出球和相邻箱子，再校正到同一步，继续推进并核对位置、旋转和速度。覆盖一个箱子、四箱连锁和 64 个刚体的场景。测试输出给出两笔输入实际落在哪一步、首次确认前移动的箱子数、最大误差、重算时间和快照大小。

Unity PlayMode 的 `SandboxPredictionPlayTests` 核对真实物体的 Transform、连续输入、拒绝后的恢复，以及同一套临时世界在通用 JSON 房间里的调用。Apple Silicon 上还可以用 `python3 scripts/server/verify_physics_clients.py --prediction` 构建两个 IL2CPP 客户端实例，连接真实 Gateway。脚本把每个发往服务器的请求延迟 350 毫秒，核对两个客户端收到权威回执前的实际画面和同一服务器步的最终结果，保存在本次报告的 `prediction-A.json`、`prediction-B.json` 中。

`SandboxRollbackTests` 对比迟到推球与按时推球的完整世界帧，覆盖 350 毫秒延迟、超过补偿窗口、两人输入先后颠倒、移除物体和断线冻结。PlayMode 还分别摆出两个互不接触的并排箱子和三个串联箱子，检查接触对象及客户端画面位移，并单独检查无碰撞的球能持续向右通过回执和快照切换。

2026-12-03 在 Apple M4 Pro 上对两个独立 Mac 客户端同时推同一颗球做了验证。A 推球后 108.29 毫秒看到箱子移动，391.79 毫秒收到回执。B 在 16.58 毫秒看到球上移，408.32 毫秒收到回执。两端最终在 Tick 225 读到相同的球和箱子状态，画面与该帧位置的误差均为零。64 个可见刚体的测试帧含 TCP 长度共 5579 字节，1024 个刚体使用紧凑快照共 50316 字节。[当次机器、程序指纹、逐玩家时间及碰撞测试数值](evidence/physics-sandbox-macos/20261203/realtime-prediction.json)
