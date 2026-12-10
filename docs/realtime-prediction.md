# 固定步玩法的客户端预测

联机角色仍由服务端裁定输入和推进 Tick。固定步客户端可以先在自己的临时世界里执行操作，显示即时反馈。收到服务器对该席位的观察后，客户端更新权威基线和输入确认记录。球赛会与本地保存的同一步状态核对，匹配时继续使用已有预测，发生分歧时从权威基线重放。单机与联机使用同一套玩法规则。

固定步客户端用 Hosting 的 `SnapshotClock` 记录权威步、快照到达时间和玩法步频。球赛用同一单调时钟记录收包时间，另外用 `InputTargetClock` 给输入分配目标步。服务器如何处理超过一帧才到达的输入，见[固定步房间的服务端回算设计](server-rollback.md)。

## 新游戏怎么接

PhysicsSandbox 球赛把屏幕摇杆和 WASD 采样到同一水平向量，力度和方向改变时就发包，持续输入默认每 6 步补发一次。桌面客户端可从权威快照的摇杆状态继续预测，松手后停止施力。只剩一人时等待服务器结算，回算恢复其他玩家后继续比赛。缺少本地物理后端的客户端用服务器画面插值。[球赛试玩](../examples/unity/PhysicsSandbox/README.md#联机球赛)

本地预测由每个客户端单独控制。接入预测的模板游戏可在局中调用 `RoomApplication.SetPredictionEnabled(false)` 关闭，再传 `true` 开启。使用 `PredictedRoom` 或直接使用 `RealtimePrediction` 时调用预测器的 `SetEnabled`。关闭会释放本地预测世界，网络照常发送，已发和排队的输入保留原序号。重新开启后，从最近的权威观察重建，只回放尚未体现在该观察里的输入。服务端的回算窗口可以独立开关。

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

## 球赛输入

### 持续按键怎样补发

每个本地玩家用一份 [ButtonInputSender](../src/AiNative.Hosting/ButtonInputSender.cs)。宿主在可发送时直接读取设备上仍按住的键，把它们和本次采样新触发的点击分别传给 `TrySample`。按下和松开立即生成完整输入帧。持续按住时，从上一次发送起每隔 6 个模拟步再发一份当前状态，60 Hz 下间隔为 100 毫秒。构造参数 `resendIntervalSteps` 接受正整数。球赛的 `SandboxFrontend` 也可在 Inspector 设置该间隔。掉帧或网络发送窗口满后，在恢复发送时采样当前状态。

完全松开后，继续按上述间隔发全零帧，直到服务器接受本轮松手的任意一份全零帧。把每笔回执的请求序号和是否成功传给 `Confirm`，包括网关拒绝。旧一轮的确认不会停止新一轮补发。失去连接用 `Resynchronize()` 作废旧回执并安排恢复时重采。切换世界或房间已清空输入时用 `Reset()`。

跳跃只写入按下时的采样。按 W 时点了一次跳跃，下一份定期包只含移动。只有单次点击的玩法可以保持空闲静默。后续采样能纠正漏发的松手。原始松手帧没有送达时，服务器只能按后续样本的目标步停止移动输入。[公共组件回归](../tests/AiNative.Tests/ButtonInputSenderTests.cs) · [球赛接入](../examples/unity/PhysicsSandbox/Assets/Play/SandboxRemoteSession.cs)

## 四人球赛按目标步预测

Windows 球赛客户端让首次预测、收到快照后的重放和服务端准时执行共用命令的目标步。自己的球提前模拟，其他未受本机碰撞影响的物体沿快照插值显示，因此同一画面可以包含两个物理时间。[球赛会话](../examples/unity/PhysicsSandbox/Assets/Play/SandboxRemoteSession.cs)

### 框架依据

- Unity Netcode for Entities 1.9 的本机预测时间通常与输入时间一致，其他物体可以沿延后的时间播放快照。它把命令提前送达的余量做成参数，默认 2 步。Unity 公式里的起点是服务端当前步的估计值；本项目从已收快照出发，还要估计快照到达客户端的用时。[时间线](https://docs.unity3d.com/Packages/com.unity.netcode@1.9/manual/interpolation.html) · [预测与余量](https://docs.unity3d.com/Packages/com.unity.netcode@1.9/manual/intro-to-prediction.html)
- Photon Fusion 2 在客户端预测、服务端执行和客户端重放时读取相应物理步的输入。快照到达后，以权威状态为起点重放到本地预测步。远端物体可以插值显示。[输入的采集与使用](https://doc.photonengine.com/fusion/v2/manual/input/player-input) · [预测与校正](https://doc.photonengine.com/fusion/v2/concepts-and-patterns/network-simulation-loop)

### 球赛接入

1. 球赛首次收到权威状态后，从这个物理步开始计时。从最新快照出发，期望领先量由往返耗时换算的步数和输入余量决定。时钟随现实时间连续推进，追赶时最多快 10%，领先过多时最多慢 10%；领先稳定后恢复 60 Hz。输入写在尚未模拟的目标步，之前已经发出的输入顺序保持递增。Jolt 每步始终推进 1/60 秒。30 FPS 的画面可以一次执行两个正常物理步；120 FPS 的画面可能只读取上一步的结果。[输入时钟](../src/AiNative.Hosting/InputTargetClock.cs)
2. 客户端保存最近 61 个预测步的可见刚体和玩家状态。快照到达时在同一物理步核对刚体编号、定义、活动标志、位姿、线速度、角速度，以及席位、球号、生命、摇杆和跳跃冷却。位置容差为 1 毫米，线速度为 0.001 米/秒。匹配时更新权威基线和输入确认水位，继续使用现有 Jolt 世界；有分歧或缺少该步记录时，从快照恢复并按原目标步重放。新物体、重生或速度改变都能触发校正。已过去的跳跃不会移到新步重复执行。空闲前推与输入补发各自计时，全松开确认后仍会停发。[同一步比较](../examples/unity/PhysicsSandbox/Assets/Play/SandboxPredictedBodies.cs)
3. 画面有两条时间线。本机球和当前通过动态接触连在一起的球、箱子用预测位置。其余物体在已收快照之间连续插值，默认留 100 毫秒缓冲；停止收包时最多播到最新快照。分离时记下该物体的预测帧和网络播放帧之间的差距。此后按连续递增的物理帧号采样轨迹，逐渐减速再恢复，直到并入网络播放。已收到的帧优先用权威历史，尚未收到的帧用本机预测历史。重新接触从上一画面的位置和旋转接回预测；权威快照修订了同一步时，单独平滑实际误差。Jolt 继续按固定步长推进。[球赛画面播放](../examples/unity/PhysicsSandbox/Assets/Play/ArenaPlayback.cs)
4. 客户端组件 `SandboxFrontend` 上可以调整 `Input Slack Steps`（默认 2 步）、`Network Playback Delay`（秒）和 `Minimum Separation Playback Speed`（默认 0.5 倍网络播放速度）。设分离时两条时间线相差 D 步、最低速度为 m，过渡持续 1.5 × D / (1 − m) 个网络播放步。以平滑曲线逐渐消除帧差，开始与结束均为正常播放速度。60 Hz 下相差 8 步时默认过渡约 0.4 秒，缓冲暂停时过渡也暂停。每次画面刷新最多执行 60 个物理步，合法命令的目标步最多领先已收快照 60 步；输入已排队时仍按时钟到点执行。

### 对照验收

Windows 四客户端对照固定房间种子和按键脚本，每个席位在相同的快照步阈值触发 20 次跳跃。每次操作仍经过正常的输入时钟，依据现场收包时间预约目标步。两席本机直连，一席上行 60 ms、下行 80 ms，一席下行 350 ms 并按相同序列增减 30 ms。记录输入采样到画面出现至少 1 厘米上升的耗时、每次起跳的预测位置与服务端同一步位置的距离，以及每画面帧预测花费的时间。另取场上恰有 60 个中立物的样本，单独比较客户端开销。[四客户端驱动](../examples/unity/PhysicsSandbox/Assets/Play/ArenaPredictionBenchmark.cs) · [对照统计](../scripts/server/compare_arena_prediction.py)

PlayMode 边界用例单独比较目标在快照之后第 55、60 步时的客户端与同一步服务端参考模拟，并检查后续快照不会让旧跳跃再次施力。Android 本地预测留待下一阶段，需要随包交付 ARM64 Jolt 并在真机验收。[预测用例](../examples/unity/PhysicsSandbox/Assets/PlayTests/ArenaPredictionPlayTests.cs)

调速版的 `bench-席位.csv` 额外记录每个画面帧的正常前推步数、已预测步的重复执行次数、两类计算各自的耗时，以及匹配和重设基线的快照数。一次画面刷新可以同时包含补算和前推。输入采样发生在两个逻辑步之间时，还可能先渲染上一物理步，再在目标步起跳。`predicted_jump` 单独记录 Jolt 实际收到跳跃冲量的本地物理步，供逐次核对命令与服务端的目标步。

## 验证

Unity PlayMode 覆盖输入延迟、转向与跳跃打包、松手补发、临时胜负被修订、同一步校正，以及碰撞分离后的播放。服务端用相同初态对比准时与迟到输入的完整快照。真实 Windows Player 的四客户端跳跃和双客户端碰撞是独立检查。[Unity 预测用例](../examples/unity/PhysicsSandbox/Assets/PlayTests/ArenaPredictionPlayTests.cs) · [服务端球赛用例](../tests/AiNative.Server.Tests/Game/ArenaRoomGameTests.cs) · [Player 验收命令](../examples/unity/PhysicsSandbox/README.md#验证)

2026-12-03 的双 Mac 客户端推球数据属于当时的自由沙盒版本。[历史预测验收](evidence/physics-sandbox-macos/20261203/realtime-prediction.json)
