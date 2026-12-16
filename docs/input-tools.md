# Input 调试、改键与验收

[接入指南](input.md) · [输入会话与回放](input-agent.md) · [七个 PR 的范围](input-review.md#q53-交付顺序)

## 定位一次输入

按[球赛](../examples/unity/PhysicsSandbox/README.md#运行)或[棋盘](../examples/unity/GridGame/README.md)的准备步骤构建输入工具和资源。打开已接入 `GameInput` 的游戏，在 Play Mode 中选择 **AI Native → Input**。

1. 在“实时”选择本地玩家，查看设备、动作值、上下文、控制者、屏蔽原因和按钮缓冲。指针区域显示近期命中、手势和参与的触点。Editor 与 Development Build 中按 F9 可显示只读面板，每秒最多刷新五次。普通包不含这个面板。
2. 在“时间轴”按会话、请求和阶段过滤。ID 为 0 表示不筛选。比如查不到跳跃，可沿 `Device → Mapped → Action → Consume → Decision → Command → Settled` 查看按键、权限、是否已消费、生成的命令和实际结算步。不同宿主能提供的阶段不同。没有命令时先查 `Blocker`、`Control`、`Cancel`、`Redacted` 或 `Overflow`。
3. 默认历史保留近 30 秒，最多 32,768 条。需要稳定起点时，先在“录制与回放”截取已有历史并导出，再等动作释放、缓冲消费、手势结束并退出文本焦点，选择“开始新录制”。这会从当前采样边界记录最多 300 秒、262,144 条。结束时再次截取，可离线载入 JSON。关闭历史或改变映射后，重新开启一段完整录制才能用于复验。已有 Agent 会话要先结束。
4. L1 继续走[模拟命令回放](framework-v2.md)。L2 在独立输入实例中复验权限、动作和消费。在本地球赛中还可核对宿主转换结果。棋盘或网络记录缺少宿主起点时，`MissingHostState` 表示只能追踪命令，不能证明游戏状态一致。
5. L3 会驱动当前场景，先恢复等价的游戏状态、布局、设备和屏幕尺寸，再确认播放。不要在正式联机房间操作。若之前触点的结束坐标不同，会在注入前提示 `InitialValue`。停止、关闭窗口或切换玩家都会移除本次虚拟设备并释放其摇杆。跨配置实验单独标记，不能用来证明旧配置可复现。出现差异时按报告中的首个索引、预期和实际行查时间轴。

历史在达到时间或容量上限时会淘汰旧事件。移出条数、采样丢失和敏感信息排除分别记录。缺失起点、发生截断或包含脱敏片段的录制只用于排查。输入记录不替代宿主检查点。

## 改键与试调

“改键”按绑定展示原始值、当前默认、个人设置和实际值。键盘可按“录入”捕获下一次按下和释放。录入期间占用上下文并暂停 UI 导航，离开窗口取消。手柄和鼠标按钮等可以直接输入控件名。组合键按部件编辑。同一上下文中的冲突会显示涉及的绑定和动作。不同上下文可以复用物理键，运行时仍由上下文和 UI 决定是否接收。

- **个人设置**。点某行的“个人改键”“清空”或“恢复”试用，选择“保存个人设置”才会写入该游戏的 PlayerPrefs。“清除草稿”可单独移除待写回的备选值。覆盖失效时可查看原因和回退结果。
- **默认值试调**。例如将 `jump.key` 从 Space 改到 J。玩家已有 K 时，实际结果仍为 K。多处修改一起校验，支持交换两个键。点“临时试调”后可反复修改，回退返回首次试调前的默认值。试调和回退都保留个人记录。
- **显式写回**。核对仓库根目录和源目录，选择“预览 Excel 差异”。逐项检查源文件、工作表、单元格、主键、字段和前后值，确认后才会更新 Excel。输入源或请求已变化时拒绝写入。运行版本与源版本已不同时，先重新准备项目。工具完成重建后，窗口再替换 Resources 文件并切换当前玩家。若资源安装失败，按错误提示从已重建的 Excel 重新准备项目。Excel 和 Unity 资源不跨进程共用一个文件事务。
- **范围**。写回仅限 `Bindings.control` 的键盘、手柄及普通鼠标绑定。动作、类型、符号、布局和策略的结构变化应走正常的重新生成与启动流程。指针、手势标识和屏幕虚拟控件继续由工程装配。

程序或本机实验脚本可以切换同一套动作的灵敏度和死区。以下示例基于球赛，`game` 是当前的 `GameInput`。切换时保留现有的输入实例和上下文令牌，按绑定释放受影响的按压，物理摇杆按新死区和恢复策略回中。修改默认表或参数要重新开始录制。

```csharp
var candidate = game.Profiles; // 取独立副本
var input = candidate.Defaults;
int index = System.Array.FindIndex(input.Parameters,
    p => p.ActionId == "move" && p.Device == "Virtual");
input.Parameters[index].Sensitivity = 0.5f;
candidate.Reload(input, trial: true);
game.ApplyEdit(candidate);
// 采集同一轨迹，完成比较后回退
var previous = game.Profiles;
previous.Revert();
game.ApplyEdit(previous);
```

### 命令行预览

把请求存为 `changes.json`。参数是文件路径，每次使用新的输出目录。

```json
{"changes":[{"bindingId":"jump.key","control":"J"}]}
```

```sh
dotnet run --project src/AiNative.Input.Tool -- examples/config/PhysicsSandbox/Input TestResults/preview --changes changes.json
```

查看 `plan.json` 与候选 `Input.json`。确认修改时改用新输出目录，追加 `--apply <plan.json 中的 token>`。令牌覆盖请求原始字节、schema、动作定义和 Excel。只有整批校验通过才会替换工作簿，重建或发布失败时恢复备份。如果替换后又有其他人写入，工具会保留原备份并报告位置。CLI 操作后用游戏准备脚本更新 Unity 资源。

## 复验入口

在仓库根目录执行。Unity 脚本使用隔离工作区，输出目录和运行 ID 不能复用。

```sh
dotnet restore --locked-mode
dotnet build --no-restore
dotnet test tests/AiNative.Input.Tests --no-build
dotnet test tests/AiNative.Input.Tests -c Release --logger 'console;verbosity=detailed'
python3 scripts/test_input_config.py -v
python3 scripts/verify_unity_input.py --output TestResults/input-tools
python3 scripts/unity_physics.py verify --output TestResults/input-arena
python3 scripts/server/verify_unity.py --run-id input-grid
python3 scripts/verify_input_agent.py --output TestResults/input-player
python3 scripts/server/verify_physics_clients.py --arena --run-id input-arena-remote --built-player TestResults/input-player/workspace/acceptance/Arena.app
```

[Editor 验证](../scripts/unity/InputEditorTests.cs)仅加入隔离副本，用临时的球赛输入源验证预览、试调、回退、拒绝过期写回、重建、激活失败时恢复资源。它不自动点击确认对话框。[源码工具集成测试](../scripts/test_input_config.py)还覆盖了整批交换、非法值、请求被修改、发布失败后恢复原表和生成代码一致性。

## 首版验收记录

2026-12-14，在 Apple M4 Pro、macOS ARM64、Unity 6000.3.23f1、.NET SDK 10.0.202 上分批验证。下表给出各批被测版本，最后一批的确切提交、两款示例复跑和 CI 结果见对应 PR。测试用例数按每种 Domain Reload 设置分别计数。

| 批次 | 被测版本 | 验证内容 |
| --- | --- | --- |
| [1 纯 C#](https://github.com/amuroray742-png/ai_native_game_engine/pull/89) | `62008a8` | 22 项，含零步短按、四步补帧、权限、溢出、预热后 4,096 次采样与消费 |
| [2 编译与配置](https://github.com/amuroray742-png/ai_native_game_engine/pull/90) | `31476ac` | 31 项 Input 测试，3 项实际工作簿集成测试，生成的 C# 在两款游戏上编译 |
| [3 设备与手势](https://github.com/amuroray742-png/ai_native_game_engine/pull/91) | `538737e` | 37 项 Input 测试，隔离 Unity 工程两种模式各 5 项 PlayMode |
| [4 球赛](https://github.com/amuroray742-png/ai_native_game_engine/pull/92) | `3cef937` | 两种模式各 56 项 PlayMode、28 项 EditMode，8 条轨迹与 CLI 一致。Mac IL2CPP 单机及四客户端重连对照 |
| [5 棋盘](https://github.com/amuroray742-png/ai_native_game_engine/pull/93) | `5ae0bcd` | 两种模式各 22 项 PlayMode、2 项 EditMode，4 条 CLI 轨迹，双网关重连，Mac IL2CPP 单机和双端 |
| [6 Agent 与回放](https://github.com/amuroray742-png/ai_native_game_engine/pull/94) | `4f56e4f` | 50 项 Input 测试，球赛两种模式各 59 项 PlayMode、28 项 EditMode，验收包跑完 29 步，普通包排除控制入口 |
| 7 编辑与诊断 | 以 `cdeba83` 为基线的本次工作区 | 56 项 Input 测试，6 项输入配置集成，9 项配置工具回归。隔离 Editor 测试 2 项，Domain Reload 开关各 12 项设备与压力测试，无跳过 |

本次独立审查发现并修复了不相关的按键被取消、数字键路径与 Unity 控件不一致、参数试调回中阈值、资源安装失败恢复、指针初始状态、摇杆空帧导致回放误差，以及中止回放后触控占用未释放的问题。球赛验收在进入场地前验证菜单屏蔽，进场后再验证按键。相关测试在 [SandboxMenuTests](../examples/unity/PhysicsSandbox/Assets/PlayTests/SandboxMenuTests.cs)、[设备夹具](../packages/com.ainative.unitycore.input.ui/Tests/DeviceTests.cs)和[历史测试](../tests/AiNative.Input.Tests/HistoryTests.cs)。

### Mac 压力基线

[同一段采样代码](../tests/AiNative.Input.Tests/InputStress.cs)先预热 3,600 帧，再测 3,600 帧。按 60 帧每秒构造时间，普通轴输入 3,600 次，10 指持续移动 36,000 次，1,000 Hz 轴输入 60,000 次。启用历史时记录映射、采样、动作和步进，诊断列还读取权限、动作值与最新记录。单位为微秒每采样帧，单次结果仅作后续对照，未设耗时门槛。

| 测量环境 | 负载 | 无历史 | 记录历史 | 历史与诊断 |
| --- | --- | ---: | ---: | ---: |
| .NET Release | 普通 | 0.815 | 0.597 | 1.103 |
| .NET Release | 10 指 | 2.634 | 4.350 | 4.464 |
| .NET Release | 1,000 Hz | 2.032 | 4.732 | 4.740 |
| Editor Mono，重载开启 | 普通 | 1.223 | 2.132 | 2.005 |
| Editor Mono，重载开启 | 10 指 | 9.947 | 15.398 | 15.246 |
| Editor Mono，重载开启 | 1,000 Hz | 10.636 | 16.846 | 18.137 |
| Editor Mono，重载关闭 | 普通 | 1.223 | 1.812 | 2.090 |
| Editor Mono，重载关闭 | 10 指 | 10.426 | 15.007 | 15.137 |
| Editor Mono，重载关闭 | 1,000 Hz | 9.825 | 16.887 | 17.517 |

.NET 测量前完成待处理的 GC，先用 1,024 B 对照分配校准。Debug 和 Release 各连续 8 轮通过，表取第 8 轮 Release。9 组测量的当前线程增量均为 0 B。Unity 中相同的字节计数器未通过校准，改用当前线程的 ProfilerRecorder，确认能记录对照分配后，两种模式下各 9 组均未记录到 GC.Alloc。10 指和高频流都触发了历史淘汰，缓冲保持在 32,768 条以内，采样未报告事件丢失。

测量范围只含 C# 输入路径，不包含设备驱动、绘制面板、序列化、Editor GUI 或整场游戏。IL2CPP 的普通包与验收包分别检查产物，未测整包耗时或分配。托管 CI 的 Windows 无头作业不覆盖 Windows 图形执行机。实体手柄、移动设备多点触控和 Windows 图形仍待验收。可选模板在带焦点的 Editor 中通过虚拟按键验证，普通无焦点批处理下直接排队的按键未被观察到，见[模板接入](input.md#新项目按需接入)。
