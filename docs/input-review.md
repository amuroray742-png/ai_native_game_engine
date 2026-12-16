# Input 架构与交付计划

2026-12-14 已确认第七轮 Q46～Q54。本文细化[首版设计](input-proposal.md)和[动作与绑定方案](input-authoring.md)的接入方式与验收条件。接口名、文件布局和请求字段为设计示例。下列验证项均为计划，实际结果随对应 PR 记录。

## Q46 依赖和装配

输入系统按接入方需要拆分为五个模块。纯 C# 项目进入根解决方案。Unity 通过项目准备流程取得运行库 DLL，按需引入本地包。

| 位置 | 直接依赖和职责 |
| --- | --- |
| `src/AiNative.Input/` | netstandard2.1、C# 9 和标准库。拥有动作、指针、手势、权限、时间、缓冲及可注入的输入实例。只接收内存数据。 |
| `src/AiNative.Input.Tool/` | 开发工具读取配置工具的构建结果，校验输入专属约束，生成强类型动作与 Agent 描述。Excel 的解析和写回仍归配置工具。 |
| `packages/com.ainative.unitycore.input/Runtime/` | `AiNative.Unity.Input` 依赖 Input 运行库与 Unity Input System。负责设备变化、绑定、坐标和值转换。可由普通场景直接装配。 |
| `packages/com.ainative.unitycore.input/Runtime/UnityCore/` | 同包中的 `AiNative.UnityCore.Input` 在项目安装 UnityCore 后编译。通过 UnityCore 显式注册，复用设备适配，负责启停和释放。 |
| `packages/com.ainative.unitycore.input.ui/` | 用到 uGUI 时才引入。连接 EventSystem、指针归属、虚拟控件和 UI 权限。游戏显式传递页面与窗口的屏蔽范围。 |
| 各游戏的 Play 程序集 | 读取已验证的客户端配置，装配本地玩家、UI 和命令转换。规则、Hosting、网络与服务端不依赖 Input。 |

Editor 窗口放在适配包的 Editor 程序集。验收驱动单独编译，外部控制代码仅进入 Editor 或显式验收包。普通包保留框架内的 AI 动作来源。现有 UI 包和 3C 包都不需要反向引用 Input。同步更新[依赖检查](../scripts/check_architecture.py)和禁止反向依赖的反例，另验未接入项目。

## Q47 同帧顺序与输入帧有效期

当前 [PlaySceneHost](../packages/com.ainative.unity/Runtime/PlaySceneHost.cs) 在同一次更新中先采样、再推进、最后呈现。迁移时由游戏明确安排 UI 处理与游戏采样的相对顺序，保留宿主推进权。

1. 设备适配器给事件标记来源、顺序和输入时间。按下时记录命中的界面、控件和指针归属。
2. UI 处理导航、指针和焦点，保留本次已处理的操作。弹窗关闭后，触发关闭的按压仍归 UI，直至释放。之后独立发生的新按压按新上下文判断。
3. 框架合并有权限的来源，发布一次只读输入帧。每个玩家的帧到下一次采样或实例释放前有效，旧帧访问明确失败。跨帧观察、异步工作和回放使用独立快照。
4. 游戏消费意图并转换命令。零步时保留未提交的操作，已入队的命令交给宿主。补步延续移动，单次跳跃只交付一次。

下例沿用[球赛单机宿主](../examples/unity/PhysicsSandbox/Assets/Play/LocalArenaMatch.cs)和[现有摇杆量化](../examples/AiNative.PhysicsSandbox.Multiplayer.Protocol/SandboxInputFrame.cs)。示例假设设备和 UI 已完成本次事件处理，游戏配置为同批只请求一次跳跃。

```csharp
void UpdateLocalMatch(PlayerInputState input, LocalArenaMatch match,
    double inputTimeSeconds, double elapsedSeconds)
{
    InputFrame frame = input.Sample(inputTimeSeconds);
    var move = frame.Read(GameActions.Move);
    SandboxInputFrame.QuantizeStick(move.X, move.Y, out int x, out int z);

    if (input.Buffer.TryConsume(GameActions.Jump))
    {
        match.Jump();
    }

    match.Update(elapsedSeconds, new Vector2Int(x, z));
}
```

`frame.WasPressed(GameActions.Jump)` 可供多个观察者查询。成功取用一次请求后，第二个消费者不能再取到同一请求。被屏蔽的持续移动必须输出中立值，宿主仍要运行。当前 `match.Jump()` 会检查能否操作和冷却，返回值为 void。若要报告未形成命令的具体原因，由游戏补充判定结果，不能从消费成功推断角色已经起跳。

## Q48 容量不足时的行为

| 情况 | 处置和测试 |
| --- | --- |
| 近期诊断历史写满 | 覆盖最旧历史，记录保留区间和截断数量，游戏继续。丢失起点后不能标为完整可回放。 |
| 采样队列写满 | 标记本批数据不完整，取消受影响来源的按压与触点，通知宿主释放持续动作。重新同步前不合成按下。验收脚本明确失败并定位首个缺口。 |
| 提前输入已满 | 按动作配置的保留策略处理，记录被替换或过期的请求。不能丢弃宿主已经提交的命令。 |

用小容量强制丢失一次松手，验证角色能停止移动、其他来源仍可操作、不会凭空跳跃，并且 Agent 能查到原因。

## Q49 配置更新与玩家改键

多来源合并、提前输入时限、时间单位和容量按动作维护，表格示例见 [Policies 页](input-authoring.md#动作的合并与缓冲)。动作类型及符号只在 `actions.json` 声明。

个人记录只保存差异。示例中的 `replace` 修改一项绑定，`clear` 主动清除，恢复默认时删除对应记录。

```json
{
  "schemaVersion": 1,
  "overrides": [
    {"bindingId": "jump.key", "actionId": "jump", "kind": "Button", "op": "replace", "control": "K"},
    {"bindingId": "jump.pad", "actionId": "jump", "kind": "Button", "op": "clear"}
  ]
}
```

默认键从 Space 改为 J 时，玩家仍用 K，手柄仍保持清除。旧绑定消失、改属其他动作、类型不兼容或出现禁止的冲突时，保留原始记录，列出原因并停用受影响的覆盖。若默认绑定可用则明确提示回退结果，其余有效改键继续应用。完整候选仍无效时拒绝切换，保留运行版本。

## Q50 Agent 会话与时钟

保留[无头 session](agent-play.md)的玩法命令语义。输入脚本与本机交互会话共用 JSON 操作定义。脚本以数组保存，交互时逐行收发。以下请求先通过虚拟设备点击菜单，再注入移动和跳跃动作。最后一条请求按编号追踪跳跃。

```jsonl
{"id":1,"op":"describe"}
{"id":2,"op":"click","target":"MainMenu.StartButton"}
{"id":3,"op":"waitFor","condition":"Battle.Ready","timeoutMs":5000}
{"id":4,"op":"set","action":"move","value":[1,0]}
{"id":5,"op":"waitTicks","count":30,"timeoutMs":3000}
{"id":6,"op":"tap","action":"jump"}
{"id":7,"op":"set","action":"move","value":[0,0]}
{"id":8,"op":"trace","requestId":6}
```

游戏公布可用条件和只读字段。区分请求已接收、动作已处理、命令已排队和玩法已结算。标识找不到、匹配多个控件、控件被遮挡或未获权限时返回具体原因。动作与虚拟设备都必须遵循上下文及接管范围。

| 运行环境 | 等待和推进方式 |
| --- | --- |
| 纯 C# 输入测试 | 测试控制单调时钟，可直接复验长按、双击和提前输入的时间边界。 |
| 无头模拟 | 通过现有 `advance` 显式步进，查询操作不改变 Tick。 |
| Unity 单机 | 主线程依次处理本机请求。`waitTicks` 等待宿主推进，返回实际到达的步数。 |
| 菜单和 UI | 等待有超时的可观察条件，未开局时也能工作。 |
| 联机对局 | 按实际权威进度等待，区分客户端预测步与服务器确认步。 |

断开、超时或人工收回后撤销该会话尚未交给宿主的输入并释放按压。已提交的命令继续遵循原模拟契约。

## Q51 回放入口与可复验范围

| 层级 | 回放入口 | 最先对照的结果 |
| --- | --- | --- |
| L1 命令 | 原 [v2 回放](framework-v2.md) | 命令结果、观察和状态摘要 |
| L2 动作 | 已完成绑定转换、尚未经过权限与消费的各来源动作 | 权限判定、消费和实际生成的命令 |
| L3 设备 | 相同设备布局和屏幕条件下的按键与触点序列 | 控件命中、手势识别、有效绑定与动作变化 |

L2 和 L3 分别保存版本、配置摘要、初始输入状态、时间序列及关联标识。跨层保留一对多、多对一和无命令的情况。需要复验玩法时另关联有效对局起点。起点或环境不匹配时说明缺失条件，允许查看时间轴。对同一设备轨迹换绑做试调时显式标记为对照实验，保留首次差异。

## Q52 迁移范围

先完整迁移 PhysicsSandbox，再迁移 GridGame。两者都覆盖单机与联机。每个项目在同一批改动中调整后端设置、安装包、切换 EventSystem 输入模块和替换玩法采样。其他项目维持原样，提供新项目按需接入步骤。

| 项目 | 现有入口 | 切换后的检查 |
| --- | --- | --- |
| PhysicsSandbox | [启动和 UI](../examples/unity/PhysicsSandbox/Assets/Play/SandboxApplication.cs)、[摇杆](../examples/unity/PhysicsSandbox/Assets/Play/SandboxStick.cs)、[本地与联机控制](../examples/unity/PhysicsSandbox/Assets/Play/SandboxFrontend.cs) | 摇杆和键盘统一合并，跳跃仅一次。已有自动操控保留为游戏内来源。退出确认、断开、恢复和切换来源时停止旧方向。联机仍走原目标步和补发。 |
| GridGame | [UI 装配](../examples/unity/GridGame/Assets/Play/GridUiApplication.cs)、[单机棋盘](../examples/unity/GridGame/Assets/Play/GridGameBootstrap.cs)、[联机棋盘](../examples/unity/GridGame/Assets/Play/GridRemoteController.cs) | 统一指针归属，点击按钮不选中棋子。表现队列未结束时阻止棋盘命令。进入下一回合和重新连接后，旧点击不能延迟生效。 |

接入细节需要特别核对以下三点。

- [隔离工作区](../scripts/unity_packages.py)按项目 manifest 的本地路径复制包。适配包、测试可见性、测试程序集的 DLL 引用和必跑用例名单都要明确登记。检查新增命名空间与未限定的旧 `Input` 名称是否冲突。
- [GridGame 准备脚本](../scripts/unity_grid.py)与[球赛准备脚本](../scripts/unity_physics.py)有不同的 DLL 清单。分别构建输入配置，把输入运行库列入客户端依赖。对照[球赛环境核验](../scripts/verify_unity_physics.py)复查身份信息，保留原有模拟环境验证强度。新构建按原规则重新采集证据。
- 两个项目各有一个 EventSystem 输入模块。保留 [UIDemo 原生输入验收](../scripts/verify_unity_ui_native.py)和未接入模板的旧路径，复验可选包隔离，避免整仓统一切换。

## Q53 交付顺序

按七个可独立复验的 PR 顺序交付。序号只表示计划顺序。共同契约和测试随所属改动交付，后续 PR 复用已有测试。

| PR | 可交付内容 | 最小验收 |
| --- | --- | --- |
| 1 | 纯 C# 动作、采样、合并、权限、消费、接管、动作注入及追踪数据 | 零步短按、四步补帧、失焦、抢占、来源释放、溢出、强制收回和分配基线 |
| 2 | 动作定义、Excel、强类型生成、覆盖存档、试调与回退 | 两款示例配置可构建。绑定变化不改 API，冲突定位到单元格，改键迁移可恢复 |
| 3 | 指针与八种手势、Unity 设备适配、可选 UnityCore 和 uGUI 适配、虚拟设备夹具 | 隔离验证工程中覆盖三种装配方式、同键关窗、多指竞争、手柄断开。未接入项目能独立编译 |
| 4 | PhysicsSandbox 单机与联机接入、自动操控、稳定控件标识 | 虚拟设备从菜单完整走到退出，跳跃、持续移动释放、重连和资源清理正确 |
| 5 | GridGame 单机与联机接入、新项目接入示例 | UI 点击、棋盘选择、表现阻塞、远端恢复和未接入模板回归 |
| 6 | 本机 Agent 会话、批量操作、观察、近 30 秒历史、三层回放、差异报告 | 同一失败用例定位至具体层级。断连释放、敏感输入排除、普通包隔离、脚本驱动完整球赛 |
| 7 | Editor 调试窗口、轻量面板、可视化改键与显式写回，汇总首版验收 | 试调后回退、源文件冲突、写回再构建、跨层时间轴及诊断开关下的压力对照 |

## Q54 验收与合并条件

1. 每个代码 PR 对照[工程设计](ai-native-game-engine-design.md)接受独立审查，记录问题和处理结果。审查后运行受影响的本地验证。
2. 创建草稿 PR，等待 GitHub CI 完成。若需修复，提交改动并重跑相关验证，确保审查结果、测试和 CI 对应最终提交。
3. 记录被测提交、环境、复现入口、结果和未覆盖项。确认独立审查、相关本机验收和全部适用 CI 检查通过后，转为正式 PR 并合并。前一项合并后再开始下一项。

| 环境 | 预计执行范围 |
| --- | --- |
| [GitHub 托管 CI](../.github/workflows/build.yml) | 保留既有作业。随改动补充 Input 测试、配置生成、包边界、脚本反例和无头回归。检查预期测试已实际运行。 |
| 本机 Mac | 涉及 Unity 的改动按范围执行 Editor、PlayMode、Player、设备模拟与性能采样。验证 Domain Reload 开关、普通与验收构建隔离，保留被测提交、构建及差异证据。 |
| 联机 | [球赛多客户端](../scripts/server/verify_physics_clients.py)已有 Apple Silicon 入口，计划在本机跑四端并复验目标步、补发和重连。[GridGame 服务端联调](../scripts/server/verify_unity.py)原说明面向 Windows，接入时验证 Mac 运行路径，保留双网关、重连截图与 CLI 逐步对照。常规棋盘测试可能跳过远端用例，需单独核对。 |
| 后续真机 | [Windows Unity 工作流](../.github/workflows/unity.yml)仅在主分支和已启用的授权执行机运行。Windows 图形、实体手柄和移动端多点触控按实际设备分别登记。 |

发生错误时附上脚本、输入配置摘要、初始状态、首个分歧和相关历史。开发包的性能数字与普通包分列。未执行、未发现测试、跳过和计数器无效分别记录，不计为通过。
