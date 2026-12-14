# Input 开发与验收

[首版范围](input-proposal.md) · [配置示例](input-authoring.md) · [分批交付和验收条件](input-review.md)

## 纯 C# 接入

引用 [AiNative.Input](../src/AiNative.Input/AiNative.Input.csproj)。每个本地玩家在同一线程上独立装配和采样。动作标识可共享，定义与绑定在首次写入前完成。以下示例演示设备或本机测试传入一次短按。

```csharp
var jump = new ButtonAction("jump");
using var player = new PlayerInputState();
player.Define(jump, "Gameplay");
InputBinding space = player.Bind(jump, "jump.key");
space.Set(true, 0.01);
space.Set(false, 0.02);
InputFrame frame = player.Sample(0.03);
if (player.Buffer.TryConsume(jump, out Press press))
{
    RequestJump(press.Sequence);
}
```

- 时间单位为秒，所有来源共用宿主提供的非递减单调时钟。按下、释放和取消分别计数。按键查询无副作用。帧到下一次采样或玩家释放前有效，长期保留需 `Capture()`。
- 方向用 `VectorAction` 和 `System.Numerics.Vector2`。力度或优先级相同时按注册顺序。相对输入设为 `MergeMode.Delta`。帧值只反映本次采样，跨零步累积由 `Buffer.ConsumeDelta` 取走。
- `TryConsume` 取走一次请求，返回用于追踪的序号。游戏把意图转换为命令，由宿主提交。每个已完成的逻辑步调用 `Buffer.EndStep()` 一次。没有推进时不调用。默认请求保留到第一次步末，提前输入可指定有效秒数或步数，到达上限即过期。
- `SetContext("ExitConfirm", "Gameplay", 10, false)` 返回可释放的规则。优先级相同采用最后声明者。按钮屏蔽后要先松开，轴可选择 `ResumeMode.OnNextValue`。中断只撤回尚未提交的输入。接管用 `SetControl`，人工收回用 `Reclaim()`。
- `Set` 返回是否已接受采样，后续中断仍可撤回请求。拒绝记录与有效操作各有独立容量。检查 `LostEvents` 和 `OmittedDenials` 区分采样缺失与诊断截断。采样溢出会取消受影响绑定，宿主应同步中立状态，自动化须报告失败。

## 复验

运行 `dotnet test tests/AiNative.Input.Tests -c Release`、`python3 scripts/check_architecture.py` 和 `python3 -m unittest discover -s scripts -p test_check_architecture.py`。现有 CI 在根解决方案执行测试。

[采样测试](../tests/AiNative.Input.Tests/SamplingTests.cs)覆盖短按、补步、合并、时钟和快照。分配测试预热后在当前线程执行 4096 次按钮写入、采样、查询、消费与步末处理，并用已知分配校准计数器。该测量只覆盖 .NET 的这条路径。[权限测试](../tests/AiNative.Input.Tests/PermissionTests.cs)覆盖接管、断开、失焦、弹窗、溢出隔离和恢复。
