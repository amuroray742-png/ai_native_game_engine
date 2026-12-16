# 本机输入会话与回放

[Input 接入](input.md) · [时序约定](input-review.md#q50-agent-会话与时钟) · [玩法命令接口](agent-play.md)

## 打开本机会话

使用自己的新目录，客户端与控制脚本在同一台机器上运行。只在可信的本机环境使用。普通发行构建没有会话驱动。Editor 或定义了 `AINATIVE_ACCEPTANCE` 的 Player 还需显式开启。Development Build 只启用观察，不会单独开启外部控制。

1. 准备 [PhysicsSandbox](../examples/unity/PhysicsSandbox/README.md#运行)。启动验收客户端时追加 `-ainativeInputSession /绝对路径/新目录`。进入主菜单后会话建立，空闲 30 秒关闭。使用 Editor 时也可对游戏的 GameInput 实例调用 `EnableAgent()`，在主线程用返回对象的 `Send` 提交一条 JSON 或数组，逐帧用 `Receive` 读取结果，用 `Dispose` 关闭。
2. 运行 `python3 scripts/input_agent.py /绝对路径/新目录 --script examples/unity/PhysicsSandbox/Assets/PlayTests/Scripts/InputMatch.json`。去掉 `--script` 后标准输入每行发一个 JSON 请求。Python 客户端按顺序发送和接收。目录仅用作单写者信箱，不开网络端口。客户端不会执行请求提供的文件路径或代码。
3. 按 F12 可从设备收回控制，输入流结束时 Python 写入断开标记。请求超时、设备历史溢出、主机释放或断开都会终止会话并撤销其持有的动作。已经交给宿主的命令继续遵守玩法契约。再次连接请使用新目录和新会话。

在 Apple Silicon Mac 上运行 `python3 scripts/verify_input_agent.py --output TestResults/input-agent`，使用新的输出目录。脚本在隔离工程生成两份 IL2CPP Player，以验收包跑完 [29 步脚本](../examples/unity/PhysicsSandbox/Assets/PlayTests/Scripts/InputMatch.json)，检查两份构建的架构及元数据中的驱动、启动参数和虚拟设备符号。普通包只检查构建和隔离，不通过外部控制运行。

## 操作

每次会话的正整数 id 严格递增。一次最多排队 256 个操作，请求不超过 64 KiB。默认时限 5 秒，单条最长 60 秒。游戏公布的等待条件和权威步数通过 describe 查询。条件、动作和控件使用稳定标识。

```jsonl
{"id":1,"op":"describe"}
{"id":2,"op":"click","target":"MainMenu.StartButton"}
{"id":3,"op":"waitFor","condition":"Battle.Ready","timeoutMs":5000}
{"id":4,"op":"set","action":"move","value":[1,0]}
{"id":5,"op":"waitTicks","count":3}
{"id":6,"op":"tap","action":"jump"}
{"id":7,"op":"release","action":"move"}
{"id":8,"op":"trace","requestId":6}
{"id":9,"op":"close"}
```

| 操作 | 语义 |
| --- | --- |
| describe、observe | 返回设备布局、可见控件、有效配置、动作值、上下文、屏蔽和控制权。回复的 data 是独立 JSON 字符串。 |
| waitFor、assert、waitTicks | 等待条件、立即断言、等待实际步数。尚未进入对局时 Tick 可以为空，联机读取已收到的权威进度。 |
| set、tap、release | 分别设置按钮或轴的一个值、二维向量的两个值，短按按钮，交还单个动作。首次写入申请该动作的测试控制权。 |
| click | 找到可交互按钮，检查射线命中，用虚拟触摸按下、松开，监听实际点击。找不到、重名、遮挡和未点击分别报错。 |
| touch | 使用正整数 pointer 和 Down、Move、Up 或 Cancel 阶段。target 指定控件，value 是相对矩形中心的宽高比例偏移。省略 target 时传屏幕像素，normalized 为 true 时传 0 到 1，原点在左下。 |
| device | 传入 Keyboard 或 Gamepad 的 device、控件名 control 和 value。操作只落在会话自己的虚拟设备上。 |
| trace | requestId 在当前会话内筛选。Request 表示接收，Mapped 是权限前输入，Action 记录处理结果，Consume 记录消费，Command 对应提交，Settled 记录真实步或服务器回执。处理成功并不保证规则接受。 |

## 记录与复验

[InputHistory](../src/AiNative.Input/InputHistory.cs) 默认每个调试玩家保留最近 30 秒，最多 32768 条。先达到的限制生效。可显式调用 `ConfigureHistory(262144, 300)` 延长录制或传 0 关闭，调用 `Export()` 取得可由 JsonUtility 序列化的副本。没有原始起点、发生覆盖、缺少输入或包含脱敏缺口时只用于排查。不会自动上传。记录映射所需的控件状态，不采集键入文字。uGUI InputField 以及主动调用 TextFocus 的自定义文本控件会屏蔽键盘记录。

| 层级 | 复验入口 | 差异含义 |
| --- | --- | --- |
| L1 | 使用[原 v2 命令回放](framework-v2.md)，导出输入记录时可把此回放标识传给 Export | 命令结算、状态和观察由原宿主验证。输入记录本身不含完整世界存档。 |
| L2 | 用相同配置的 `GameInput.VerifyActions` 装配独立玩家，或用 [InputReplay.Actions](../src/AiNative.Input/InputReplay.cs) 并传入游戏的命令转换 | 重做权限、合并、采样、按钮消费与步进。球赛单机按原决策条件核对移动量化、跳跃、序号和目标步。联机预测和棋盘需要匹配的游戏现场，缺少转换条件时停止对照。 |
| L3 | 在同布局、屏幕和初始场景的隔离实例创建 [DevicePlayback](../packages/com.ainative.unitycore.input.ui/Runtime/VirtualDevices.cs)，每次主循环调用 Advance，等待最后一批实际采样后用 InputReplay.Devices 比对，结束时 Dispose | 对照控件归属、手势、映射和动作。换绑时需显式打开 experiment。纯动作注入不能作为设备轨迹。 |

对照返回 Layer、Index、Reason、Expected、Actual。定位时先看最早不一致的层级和相邻记录，再检查实际提交与结算。发生截断时保留现场，重新从中性起点录制。L3 回放需相同的游戏初始状态，真实帧率和布局变化均可能引入差异。
