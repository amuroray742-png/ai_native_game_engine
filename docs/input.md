# Input 开发与验收

[调试窗口、改键与验收](input-tools.md) · [首版范围](input-proposal.md) · [配置示例](input-authoring.md) · [分批交付和验收条件](input-review.md)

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

## Unity 接入与手势

设备适配和 UnityCore 生命周期托管共用 [com.ainative.unitycore.input](../packages/com.ainative.unitycore.input/README.md)。两种接法都要准备 `AiNative.Input.dll`，并启用 Input System 1.20.0。

- **框架游戏**默认依赖 UnityCore。按需加入输入包后，Unity 编译 `AiNative.Unity.Input` 和 `AiNative.UnityCore.Input`。游戏仍可自己管理设备。要交给 UnityCore 时，额外引用后一个程序集并显式注册模块。同一设备只由一方创建和释放。
- **其他 Unity 项目**可以只引入输入包和 DLL，引用 `AiNative.Unity.Input`。未安装 UnityCore 时，[程序集定义](../packages/com.ainative.unitycore.input/Runtime/UnityCore/AiNative.UnityCore.Input.asmdef)会跳过托管层，项目无需安装 UniTask 或配置 OpenUPM。
- **使用 uGUI** 时再加入 `com.ainative.unitycore.input.ui`，引用 `AiNative.UnityCore.Input.UI`。该包也可以在没有 UnityCore 的项目中使用。

| 使用方式 | 入口 |
| --- | --- |
| 游戏自行管理 | [DeviceInput](../packages/com.ainative.unitycore.input/Runtime/DeviceInput.cs) 按有效配置和生成的动作清单创建。每次更新先处理 UI，再调用 Sample，结束时 Dispose。`Now` 仅读取上次采样值，初始为 0。需要当前实时时间的宿主在输入边界调用 `SampleTime()`，时钟回退时沿用较大值。ExportActions 导出当前物理映射用于检查。 |
| UI 与虚拟控件 | [InputUiBridge](../packages/com.ainative.unitycore.input.ui/Runtime/InputUiBridge.cs) 接收尚未安装输入模块的 EventSystem，按下时用 uGUI 射线确定归属。虚拟按钮和摇杆分别按逻辑名 Bind。窗口持有 Block 返回的令牌，文本框焦点变化调用 TextFocus。 |
| UnityCore 生命周期 | 注册 [InputModule](../packages/com.ainative.unitycore.input/Runtime/UnityCore/InputModule.cs)，用工厂为每次启动创建独立的 DeviceInput。业务装配时通过 IPlayerInput 获取设备实例。 |

[PointerTracker](../src/AiNative.Input/PointerTracker.cs) 独立跟踪每个触点。调用方可传入允许的 GestureKind 组合。只有启用双击才等待第二次点击，长按后不再触发单击，同一归属的两个触点可同时报告缩放、旋转、平移。旋转单位为弧度，缩放给出相邻位置间的比例。单击候选槽位满时丢弃最早候选并增加 DroppedTaps，触点仍正常释放。自定义识别器可订阅 Pointer，并在捕获期间用 EmitCustom 报告结果。

场景指针与已映射手势可按类型从帧读取最后一次变化。多个触点的完整顺序从 EventAt 读取。设备断开、失焦、弹窗和销毁控件时需要取消相应捕获。虚拟设备测试不能证明实体手柄或真机触屏体验。

在已授权的图形 Mac 上运行 `python3 scripts/verify_unity_input.py --output TestResults/input-verify`，指定全新目录。[验证脚本](../scripts/verify_unity_input.py)先在无 UnityCore 的独立工程里测试键盘按下和松开，核对包依赖与编译结果。再在 AssetsDemo 副本里运行编辑器测试和两种 Domain Reload 下的 PlayMode 测试，包含模块关闭和重启。结果见 `summary.json` 和对应 XML。

2026-12-14 在 macOS ARM64、Unity 6000.3.23f1 的隔离 AssetsDemo 验证了本批改动。带图形的批处理模式下，开启和关闭 Domain Reload 各通过 5 项 PlayMode，均无跳过，日志检查通过。覆盖虚拟键盘组合导航、鼠标点击与 UI 归属、手柄断开、双触点与虚拟摇杆、模块重启。纯 C# Release 测试 37 项通过。实体设备和 Windows 图形验收尚未执行。

## 旧项目迁移

| 原名称 | 新名称 |
| --- | --- |
| `com.ainative.unity.input` | `com.ainative.unitycore.input`，与原来的托管包合并，清单中只保留一份 |
| `com.ainative.unity.input.ui` | `com.ainative.unitycore.input.ui` |
| `AiNative.Unity.Input.UI` | `AiNative.UnityCore.Input.UI`，编辑器程序集和命名空间也使用新前缀 |

1. 框架游戏运行 `python Framework/scripts/game.py prepare`。工具迁移指向 `file:../../Framework/packages/` 的标准引用、对应的 `testables` 和已有锁文件，更新 `Game.Play.asmdef` 中按名称引用的 UI 程序集。使用自定义来源或独立 Unity 项目时，按表修改项目清单和程序集引用。
2. 在游戏源码中将 `using AiNative.Unity.Input.UI;` 改成 `using AiNative.UnityCore.Input.UI;`，其他自建程序集也要同步修改按名称填写的引用。工具保留游戏源码。设备程序集 `AiNative.Unity.Input`、托管程序集 `AiNative.UnityCore.Input` 以及所有程序集的 GUID 保持不变。
3. 重新打开 Unity，让 Package Manager 解析依赖，再运行游戏测试。

## 球赛接入

运行[球赛准备步骤](../examples/unity/PhysicsSandbox/README.md#运行)。准备脚本从 [Input 源目录](../examples/config/PhysicsSandbox/Input) 生成动作代码、Resources 下的输入表与客户端 DLL。输入版本独立于模拟环境和网络协议。

- [GameInput](../packages/com.ainative.unitycore.input.ui/Runtime/GameInput.cs) 随应用创建和释放。省略 `profileId` 时沿用本机游戏偏好键。要隔离档案，构造时传入稳定的非空档案 ID，切换前释放旧实例。释放立即停用 UI 输入模块并清除保存委托。在同一 EventSystem 重建前等到下一帧，让 Unity 完成销毁。已释放实例拒绝编辑和保存。输入表缺失会终止装配，损坏的偏好保留原记录并回到默认绑定。
- [SandboxFrontend](../examples/unity/PhysicsSandbox/Assets/Play/SandboxFrontend.cs) 在 UI 之后采样。移动由触控、键盘或手柄合并，再按球赛规则量化。一次采样中的多次跳跃合成一个请求。单机按实际步数、联机按同局权威快照的前进量推进缓存，继续沿用原有目标步、补发与重连流程。
- 退出确认屏蔽玩法。提交给已选 UI 控件的同键操作不能触发跳跃。随机操作期间由助手独占移动和跳跃，停止或返回菜单时撤销控制。失焦时清理捕获和持续输入。
- [SandboxFrontPresenter](../examples/unity/PhysicsSandbox/Assets/Play/SandboxFrontPresenter.cs) 为主菜单、移动摇杆、跳跃、退出和确认按钮分配稳定标识，测试无需依赖界面文字。

复验时分别使用新的输出目录和运行名。第一条命令检查独立设备夹具，后两条覆盖游戏与客户端。

```sh
python3 scripts/verify_unity_input.py --output TestResults/input-device
python3 scripts/unity_physics.py verify --output TestResults/input-arena
python3 scripts/server/verify_physics_clients.py --arena --run-id input-arena
```

## 棋盘接入

运行 [GridGame 的准备和内容构建](../examples/unity/GridGame/README.md)。[应用](../examples/unity/GridGame/Assets/Play/GridUiApplication.cs) 复用一个 EventSystem。UI 先处理输入，应用在执行顺序 50 采样，[单机](../examples/unity/GridGame/Assets/Play/GridGameBootstrap.cs) 或[联机](../examples/unity/GridGame/Assets/Play/GridRemoteController.cs) 在 100 消费。仅绑定当前面板的客户端可操作。输入框焦点和退出确认屏蔽 Board。

每帧最多处理一次点击。鼠标或触摸在棋盘按下，用同一指针抬起后交给棋盘。拖动、取消、表现排队期间的点击不提交。重开成功、基线替换或离开窗口时清除旧输入。联机操作仍需等待权威状态和表现追平。

```sh
python3 scripts/server/verify_unity.py --run-id input-grid-editor
python3 scripts/server/verify_remote_clients.py --clients macos --run-id input-grid-player
```

第一条包括本地表现、双网关、两种 Domain Reload 和逐步对照。第二条在 Apple Silicon Mac 上构建单机和两个联机进程使用的同一份 IL2CPP Player。仅执行普通 `unity_grid.py verify` 时可能跳过远端用例。

## 新项目按需接入

以[单机模板](../templates/singleplayer/Unity/Assets/Game/ScoreScreen.cs)为例。模板默认保留已有的 uGUI 按钮路径。要增加键盘或手柄确认，按以下步骤接入。路径相对于新游戏仓库。

1. 把 [GridGame 输入源](../examples/config/GridGame/Input) 复制到游戏的 `Config/Input`，保留 UI 动作。执行 `dotnet run -c Release --project Framework/src/AiNative.Input.Tool -- Config/Input Build/Input`。
2. 把 `Build/Input/GameActions.g.cs` 放入 `Unity/Assets/Game`，把同目录的 `Input.json` 复制为 `Unity/Assets/Resources/AiNativeInput.json`。将 `Framework/src/AiNative.Input/bin/Release/netstandard2.1/AiNative.Input.dll` 复制到 `Unity/Assets/Plugins/Input`。将这三项加入游戏自己的准备流程。修改 Excel 后重新构建。
3. 在 `Unity/Packages/manifest.json` 中加入下面四个依赖。在 Game.Play 的 asmdef 引用 `AiNative.Unity.Input` 和 `AiNative.UnityCore.Input.UI`。Active Input Handling 选择 Input System Package (New)。保留场景的 EventSystem，移除旧的 StandaloneInputModule。

```json
{
  "com.ainative.unitycore.input": "file:../../Framework/packages/com.ainative.unitycore.input",
  "com.ainative.unitycore.input.ui": "file:../../Framework/packages/com.ainative.unitycore.input.ui",
  "com.unity.inputsystem": "1.20.0",
  "com.unity.modules.jsonserialize": "1.0.0"
}
```

将以下组件保存为 `Unity/Assets/Game/ClickControls.cs`，挂在 EventSystem 上。把计分按钮指定为 EventSystem 首选对象。鼠标点按或按钮获得焦点后按确认键，都由原来的 onClick 提交一次计分。避免再从采样帧提交相同操作。

```csharp
using AiNative.UnityCore.Input.UI;
using UnityEngine;
using UnityEngine.EventSystems;

[DefaultExecutionOrder(50)]
[RequireComponent(typeof(EventSystem))]
public sealed class ClickControls : MonoBehaviour
{
    private GameInput controls;
    private void Awake() => controls = new GameInput(GetComponent<EventSystem>(), GameActions.All, "ClickGame");
    private void Update() => controls.Devices.Sample();
    private void OnDestroy() => controls?.Dispose();
}
```

保持 Game.Rules 和 Runner 的引用不变。可运行 `python3 scripts/test_new_game.py` 核对未接入模板的创建、克隆、运行、回放与依赖隔离。手动接入示例还需在游戏工程验证按钮焦点和提交次数。

2026-12-14 在临时游戏中按上述方式接入，Mac Editor 的 Game 视图获得焦点后，通过虚拟键盘按下和松开 Enter，计分从 0 变为 1。未接入的模板另用原点击用例验证。此模板直接排队虚拟键盘事件的测试在无焦点的批处理运行中未观察到按键，不能计为通过。需要批处理时使用[独立设备夹具](../packages/com.ainative.unitycore.input.ui/Tests/DeviceTests.cs)，并分别保留游戏画面验收。

## 自动化和回放

[本机输入会话与回放](input-agent.md)说明如何开启本地控制，运行球赛脚本，按请求查询动作、命令和回执，并复验设备与动作记录。默认使用现有的无头接口验证玩法命令。
