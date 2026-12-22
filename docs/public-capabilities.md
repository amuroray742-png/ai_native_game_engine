# 公共能力接入与复验索引

按游戏需要选择能力。下表指向初始化、正常使用、失败处理和释放的代码，供编写新游戏时对照。[验收总索引](acceptance-index.md)记录实际被测版本和平台。找到测试入口仅代表可以复验。

## Unity 包

已有项目优先使用下表的示例和脚本。独立的包测试需要在测试工程安装相应包与直接依赖，在 `Packages/manifest.json` 的 `testables` 增加被测包名，用 Unity Test Runner 运行链接中的测试类。跨包生命周期测试还需启用 `com.ainative.unitycore` 的测试程序集。使用与项目一致的 Editor 版本，每次只让一个需要焦点的 Editor 驱动虚拟设备。

设备测试还需要 `Unity.InputSystem.TestFramework` 和 `AiNative.Input.dll`。在仓库根目录运行 `python3 scripts/verify_unity_input.py --output TestResults/input-review`，由[验证脚本](../scripts/verify_unity_input.py)在副本中部署程序集，并启用 `com.unity.inputsystem` 的测试支持。每次复验使用新的输出目录。

| 包名 | 最小接入 | 成功路径 | 故障或拒绝 | 释放 | 复验入口 |
| --- | --- | --- | --- | --- | --- |
| `com.ainative.unity` | 创建 `PlayHost` 并安装对局 | 所有者调用 `Pump` | 拒绝递归推进 | 结束或释放宿主 | [LocalCompletionTests](../packages/com.ainative.unity/Tests/LocalCompletionTests.cs) |
| `com.ainative.unity.multiplayer` | 在游戏中创建房间客户端，绑定网络连接 | 用会话投递命令及处理快照 | 断线时隔离旧连接及排队消息 | 离房、断开并解除监听 | [延迟队列测试](../packages/com.ainative.unity.multiplayer/Tests/RoomLatencySimulatorTests.cs)与[跨网关对局](../scripts/server/verify_unity.py) |
| `com.ainative.unity.localization` | 创建 `GameLanguage` 和启动词表 | 切换语言并更新标签 | 启动表缺键抛出 `FormatException`，宿主显式选用 `StartupResources.Emergency` 显示应急窗口 | 解绑标签，释放语言对象 | [LanguageTests](../packages/com.ainative.unity.localization/Tests/LanguageTests.cs) |
| `com.ainative.unity.localization.input` | 将输入、语言与动作交给 `InputPrompt` | 改键或换设备时更新提示 | 映射失效时检查回退提示 | `Dispose` 取消订阅 | [PromptTracksBindingsDevicesLocaleAndDisposal](../scripts/unity/LocalizationBindingTests.cs) |
| `com.ainative.unity.localization.tmp` | 用 `LocalizedTmp.Bind` 绑定语言 | `Set` 写入带参数的译文 | 关闭组件后不继续写入 | `Unbind` | [ThreeLabelTypesStaticDynamicAndReopen](../scripts/unity/LocalizationBindingTests.cs) |
| `com.ainative.unity.localization.toolkit` | 创建 `ToolkitLabel` | 面板挂载后按键更新 | 脱离面板期间延后写入 | `Dispose` 解除绑定 | [DetachedPanelDefersWritesUntilReattached](../scripts/unity/LocalizationBindingTests.cs) |
| `com.ainative.unitycore` | 在应用根注册模块，调用 `RunAsync` | 通过服务接口取模块 | 启动失败逆序收尾，关闭后禁止旧回调 | 等待 `CloseAsync` | [CoreLifecycleTests](../packages/com.ainative.unitycore/Tests/PlayMode/CoreLifecycleTests.cs)和[关闭测试](../packages/com.ainative.unitycore/Tests/PlayMode/AsyncShutdownTests.cs) |
| `com.ainative.unitycore.3c` | 注册 `FirstPersonModule` 并取 `IFirstPersonControls` | 计算移动与限角 | 遇墙时滑动，完全受阻时位置不变 | 关闭所属 Core | [FirstPersonTests](../packages/com.ainative.unitycore.3c/Tests/FirstPersonTests.cs) |
| `com.ainative.unitycore.assets` | 显式注册资源服务并创建作用域 | 按地址加载并持有租约 | 取消请求、关闭时回收迟到资源 | 归还租约并释放作用域 | [加载](../packages/com.ainative.unitycore.assets/Tests/PlayMode/AssetLoadingTests.cs)和[取消](../packages/com.ainative.unitycore.assets/Tests/PlayMode/AssetCancellationTests.cs) |
| `com.ainative.unitycore.audio` | 安装 FMOD，注册 `AudioModule` | 加载 Bank、播放和替换声音 | 启动前拒绝播放 | 停止、卸载并关闭 Core | [AudioPlaybackTests](../packages/com.ainative.unitycore.audio/Tests/PlayMode/AudioPlaybackTests.cs)需要[音频测试资源](../packages/com.ainative.unitycore.audio/README.md) |
| `com.ainative.unitycore.config` | 用版本、校验函数和组名构造 `ConfigModule`，注册 Assets | `Reload` 后新对局使用新版本 | 任一组校验失败时不替换正式配置 | 释放资源租约并关闭模块 | [棋盘接入](../examples/unity/GridGame/Assets/Play/GridUiApplication.cs)和[配置重载测试](../examples/unity/GridGame/Assets/PlayTests/GridPlayTests.cs) |
| `com.ainative.unitycore.input` | 用生效配置和动作键创建 `DeviceInput` | UI 之后 `Sample` 取得帧 | 中断撤销输入，时钟回退仍单调 | `Dispose` 解绑设备 | [独立键盘测试](../scripts/unity/InputStandaloneTests.cs)和[设备测试](../packages/com.ainative.unitycore.input.ui/Tests/DeviceTests.cs) |
| `com.ainative.unitycore.input.ui` | 创建 `GameInput` 并绑定 UI | 触摸、摇杆和指针按所有者分流 | 重绑中断、旧会话不再接收输入 | 撤销试用并释放输入 | [设备和 UI 验证](../scripts/verify_unity_input.py) |
| `com.ainative.unitycore.localization.assets` | 用 `LanguageAssets.From` 和资源地址构造加载器 | 装载目录和字体后发布 | 字体缺失时释放已取得的目录并可重试 | 归还语言包的资源租约 | [MissingFontReleasesTheLoadedCatalogThenRetrySucceeds](../scripts/unity/LocalizationIntegrationTests.cs) |
| `com.ainative.unitycore.network` | 注册网络服务，配置传输连接 | 发送并按帧接收 | 挂起写入时关闭仍结清已接收操作 | 断开并等待关闭 | [NetworkTests](../examples/unity/NetworkDemo/Assets/Tests/NetworkTests.cs)及[网络验证](../scripts/verify_unity_network.py) |
| `com.ainative.unitycore.save` | 注册 `SaveService` 并以档案和注册表开档 | 通过当前会话提交 | 未知提交先查询原标识，切换拒绝过期候选 | 等待异步关闭 | [档案](../examples/unity/GridGame/Assets/Play/GridProfiles.cs)及[存档失败测试](../examples/unity/GridGame/Assets/PlayTests/GridPlayTests.cs) |
| `com.ainative.unitycore.ui` | 显式注册 Assets 和 UI，提供窗口配置 | 加载并提交页面与 HUD | 进入中取消恢复原页面及交互 | 关闭页面、回收票据和租约 | [UITransitionTests](../packages/com.ainative.unitycore.ui/Tests/PlayMode/UITransitionTests.cs)及[清空测试](../packages/com.ainative.unitycore.ui/Tests/PlayMode/UIClearTests.cs) |

输入与本地化脚本会把附加测试注入隔离工程。分别运行 `python3 scripts/verify_unity_input.py --help` 和 `python3 scripts/verify_unity_localization.py --help` 查看对应参数。FMOD 实际播放需要独立 Bank，未配置时被跳过的用例不能算作通过。

## 纯 C# 与独立程序

| 能力 | 接入与正常路径 | 拒绝、故障与清理 | 复验 |
| --- | --- | --- | --- |
| 可选状态机 | [最小示例](../examples/AiNative.Fsm.Sample/Program.cs)注册状态，显式驱动 | 非法转换无动作，回调失败进入故障，正常停止退出一次 | [StateMachineTests](../tests/AiNative.Fsm.Tests/StateMachineTests.cs) |
| 模拟与宿主 | 以规则创建实例，提交命令后推进并观察 | 业务拒绝不扣费，故障阻止继续推进，结束释放实例 | [CoreTests](../tests/AiNative.Tests/CoreTests.cs)与[宿主故障](../tests/AiNative.Tests/HostFailureTests.cs) |
| 物理和预测 | 由工厂创建独占世界，按固定步推进 | 无效恢复不替换旧局，释放候选与当前世界 | [物理测试](../tests/AiNative.Tests/ManagedPhysicsTests.cs)和[球赛边界](../tests/AiNative.Tests/ArenaStateBoundaryTests.cs) |
| 记录、回放及 CLI | 传入场景、命令和种子，核对检查点 | 失败保留结构化原因，释放进程和临时制品 | [CLI 测试](../tests/AiNative.Tests/CliTests.cs)与[v2 验证](../scripts/verify_v2.py) |
| 输入、配置和语言 | 加载配置并按动作、分组或语言查询 | 拒绝非法字段与缺失资源，释放会话或销毁测试目录 | [输入测试](../tests/AiNative.Input.Tests)、[配置测试](../scripts/test_config.py)、[语言测试](../scripts/test_localization.py) |
| 存档 | 声明模块、打开档案并提交进度 | 处理冲突和未知提交，等待会话关闭 | [存档单测](../tests/AiNative.Save.Tests)及[完整样本](../scripts/verify_saves.py) |
| 服务器和房间协议 | 由宿主启动角色，创建房间并提交命令 | 验证重复、错序、失联及终止后的回执，关闭房间与角色 | [回合](../tests/AiNative.Server.Tests/Game/GridRoomCommandTests.cs)、[实时](../tests/AiNative.Server.Tests/Game/RealtimeRoomLifecycleTests.cs)和[服务端集成](../scripts/server/verify_server.py) |
| 独立游戏工具 | 从模板创建，按需安装能力 | 冲突保护、写入回滚、临时克隆销毁 | [游戏工具](game-tools.md)、[安装矩阵](../scripts/test_game_features.py)与[升级测试](../scripts/test_game_tools.py) |

在仓库根目录运行 `dotnet test tests/AiNative.Fsm.Tests` 和 `dotnet run --project examples/AiNative.Fsm.Sample` 即可独立验证状态机。包含 Jolt 的套件先按[框架入口](../README.md)准备原生桥。

## 可选状态机

[StateMachine<TState, TContext>](../src/AiNative.Fsm/StateMachine.cs) 由对象持有，使用非空状态标识和调用方提供的引用类型上下文。停止时通过 `Define` 注册状态。可以省略回调，也可传入行为对象的方法。状态转换约束由构造函数的 `allowed` 提供，查询也会调用它，约束应保持无副作用。

1. `Start` 进入初始状态。每次 `Update` 只更新一次。异步完成和取消由所有者处理，等待回调返回后再驱动。
2. `CanTransitionTo` 检查目标，`TryTransition` 成功时依次退出、切换、进入。未知、相同或不允许的目标返回 `false`。未运行时访问 `Current`、更新、查询或尝试转换会抛出异常。
3. `Stop` 退出一次，正常停止后允许重复停止。恢复前由所有者验证并还原上下文，再调用 `Restore` 绑定已定义的状态，不触发进入奖励或通知。
4. 回调中拒绝重入驱动。异常逸出回调时原样传播，实例进入故障，已执行的外部操作不会自动撤回。所有者处理后用新实例恢复。
