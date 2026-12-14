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

## Excel 输入构建与玩家偏好

[球赛源表](../examples/config/PhysicsSandbox/Input/Input.xlsx)和[棋盘源表](../examples/config/GridGame/Input/Input.xlsx)各有独立的六行表头、动作 JSON 和结构定义。用仓库锁定的 SDK 构建，输出指定为新目录。

```sh
dotnet build src/AiNative.Input.Tool -p:RestoreLockedMode=true
dotnet run --no-build --project src/AiNative.Input.Tool -- examples/config/PhysicsSandbox/Input artifacts/input-arena
dotnet run --no-build --project src/AiNative.Input.Tool -- examples/config/GridGame/Input artifacts/input-grid
python3 scripts/test_input_config.py -v
```

工具通过 [ClientTables](../src/AiNative.Config.Tool/ClientTables.cs) 复用配置编译、引用和单元格定位，构建期依赖仅进入工具。每个项目单独使用生成的 `GameActions.g.cs`。运行数据 `Input.json` 包含动作、绑定、参数、策略和客户端内容版本，`actions.json` 是 Agent 描述。输出使用 PascalCase 字段。修改键位会更新内容版本，动作定义不变时生成代码字节保持一致。配置分组摘要独立于模拟的配置摘要。

1. 宿主将运行数据反序列化为 `InputDocument`，交给 `InputProfiles` 校验默认表。使用生成的 `GameActions.All` 调用 `Effective.Configure` 装配新玩家。控件布局与场景对象由 Unity 适配另验。
2. `Rebind`、`Clear`、`Reset` 分别改键、清除和恢复。默认表要求四方向齐全，玩家可以清除其中一个方向，适配层只装配剩余方向。清空某设备的最后一项时同步移除无效的设备参数。
3. `Save()` 返回独立的 `InputPreferences` 副本。宿主负责持久化，再用 `Load` 导入。桌面 JSON 使用 `JsonSerializerOptions.IncludeFields = true`。按绑定 ID、动作、类型、设备和组合方向匹配。用 `Issue(id)` 查询失效、冲突和移除原因，保留原记录以便恢复。
4. 调用 `Reload(candidate, trial: true)` 可反复试调，`Revert()` 回到第一轮试调前的默认设置。正式重载结束试调。候选校验失败保留原设置。切换设备实例时由宿主撤销旧输入，已经提交的命令继续交给原宿主。个人记录不会写回 Excel。
