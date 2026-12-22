# 第 07 批 · 公共库、状态机与存量代码

2026-12-17 在 macOS arm64 上完成 [P1-07、P1-12 和 P2-01～P2-05](architecture-remediation.md#八批实施顺序)。[第六批](architecture-batch-06.md)的 882 项 .NET 用例全部保留，新增状态机 12 项、房间 4 项。两款游戏和八种模板的对照结果一致。Unity 输入测试的冷启动环境问题单独记录。

[机器记录与代码指纹](evidence/architecture-batch-07/2026-12-17-dc46c19-osx-arm64.json) · [公共能力接入与复验](public-capabilities.md) · [架构决策](architecture-review.md)

## 先写反例

从第六批验证树 `b6ff5b12eb00f135324f0813e960371c70070f25` 开始。首组测试差异保存在 `red.patch`。后续独立审查发现的边界先复现，再改实现。下列路径相对于本机 `TestResults/remediation-07-dc46c19-20261217-1246/`。

| 范围 | 修改前的证据 | 修复后的对照 |
| --- | --- | --- |
| P1-07 | `logs/red-loader.log` 在准备时改写了两个 Runner 文件。`red-guid` 混写 GUID 和名称，`config-publish-red` 在报告发布失败后留下生成配置。 | 恢复缺失 DLL、重复准备、定制文件保护、升级与失败重试均通过。 |
| P1-12 | `logs/red-fsm.log` 无法解析状态机类型，依赖检查还没有对应边界。 | 独立项目、最小调用和 12 个用例通过，新增项目、包、DLL 和友元引用受检查。 |
| P2-01 | `red-device.xml` 连续读取时间会采样。`pointer-red.xml` 同步回调提交摇杆后，旧指针时间导致入队失败。 | `pointer-green.xml` 3 项通过，含模拟时钟回退。两种 Play 重载设置下继续检查完整设备套件。 |
| P2-02、P2-05 | `logs/red-all-policy.log` 检出单行块、旧池、缺失的 FSM 规则和缺失的包索引。 | 配置和索引检查通过。独立 3C 测试工程运行 2 项通过。 |
| P2-03 | `logs/red-server.log` 允许公开拼装矛盾字段。`reviewed-room-red` 复现错误组合未拒绝和后发成功回执先到时抛出异常。 | 两个审查反例转绿，服务端 437 项全过。 |
| P2-04 | `red-callback.xml` 中 21 项有 1 项失败，稳定批次仍在分配。 | `green-callback.xml` 21 项通过，另在两种重载模式复验。 |

## 旧池与工程迁移

按类型名、命名空间和四个 GUID 扫描 1,910 份已跟踪文件，包含模板、条件编译代码、反射字符串和序列化资产，排除被删目录、docs 和第三方源码。`pool-audit.json` 未发现仓内消费者。删除 `FastGenericPool`、`FastCollectionPool` 及其派生池、整段注释的 `EasyGameObjectPool` 和对应元数据。继续使用具有租约与作用域的 AssetPool。

- [准备流程](../scripts/game.py)恢复声明依赖与生成物，保留必要的清单与程序集引用修复。删除插件后连续准备，按安装记录验证新 DLL 的程序集标识和摘要，逐字节保护手写文件。第一次测试直接比较不同构建目录的 DLL 字节，改为核对实际部署记录后才隔离出加载器改写。
- [显式升级](../scripts/game_upgrade.py)先在隔离副本中验证旧行为，再还原旧脚本可能改写的加载器，按原始内容判断迁移。仅对启用物理的工程识别旧模板摘要，兼容 CRLF，保留定制内容并报告缺失文件。缺少回放测试且测试程序集用 GUID 引用时要求手动接入。
- 用[目标版本脚本](game-tools.md#预演升级与迁移)从第六批执行无图形预演、应用和验证。预演未改变原游戏，应用仅变更 `Framework` 指针、`Runner/GamePhysicsLoader.cs` 和 `Runner/AiNative.Physics.targets`。前后均接受 1、拒绝 0、观察值 1，应用后回放一致。
- 旧失败夹具在预检就退出。改为配置已写完后注入安装报告失败，确认曾遗留新配置。现在配置生成与安装共用回滚路径，恢复已改文件，仅清理本次创建且仍为空的目录，重试通过。

## 可选状态机

[独立库](../src/AiNative.Fsm/AiNative.Fsm.csproj)面向 .NET Standard 2.1，使用强类型标识和调用者的上下文。同步显式驱动，可传入行为对象的方法。转换顺序为退出、切换、进入。未启动和重入明确报错，非法或重复目标返回 `false`。回调抛错会标记故障并传播，调用者负责处理已发生的外部效果。恢复由所有者先校验上下文，`Restore` 不重放进入副作用。

[示例](../examples/AiNative.Fsm.Sample/Program.cs)输出 `Completed, steps=1, rewards=1`。[球赛画面交接](../examples/unity/PhysicsSandbox/Assets/PlayTests/ArenaPredictionPlayTests.cs#L727)已有连续插值和按模拟步计算的等待窗口，连续绘制 12 次不会消耗等待步。保留当前实现，Core、游戏与模板均未新增必选依赖。

## 房间回执与代码格式

[RoomCommandReply](../src/AiNative.Server.Rooms/RoomCommandReply.cs)从 WorkerRoom 拆出，取消公开的多参数构造与外部改写。回合游戏使用 `Turn` 创建完整结果，校验席位、序号、步数、事件、观察和结束原因。区分未裁决与明确拒绝。重发只带回执，避免重复派发画面。[按序交付](../src/AiNative.Server.Rooms/PlayerRoomState.cs)允许后发成功结果先到，报告步数追平前项，保留自身输入序号和判定。既有 Protobuf 契约未改。

全局强制多行块会触及原 387 个文件中的 245 个。[格式设置](../.editorconfig)移除全局显式保留单行块，先对 FSM、选定的房间文件及 CallbackGroup 启用展开。拆开多步状态变更，避免批量修改未审查代码。首次只读验证指出两处 FSM 文件格式差异，定向修正后 398 个文件零改写。保留与上批相同的 14 条元数据引用诊断。Unity 包另由源码和运行测试核对。

## 输入与回调

[DeviceInput](../packages/com.ainative.unitycore.input/Runtime/DeviceInput.cs) 的 `Now` 初始为 0，只返回最近采样。宿主在输入、UI、回放或诊断边界调用 `SampleTime()`，时钟回退时不倒退。指针仍保留事件采样时间，入队时使用回调结束后的最新会话时间。用测试夹具把上次时间前移来模拟时钟回退，未改动系统时钟。

[CallbackGroup](../packages/com.ainative.unitycore/Runtime/TimeMachine/CallbackGroup.cs)在注册表变动后才重建有序数组。当前派发持有原数组，执行前核对票据。新增回调等下批，注销、替换或清空立即阻止旧回调执行。顺序、异常与同阶段重入约束保持，未改 Timer。

| 稳定注册 32 个回调 | 第六批实现 | 第七批实现 |
| --- | ---: | ---: |
| Unity Editor 每 1,000 次派发的 GC.Alloc 事件 | 2,000 | 0 |
| Editor 同轮耗时 | 6.4321 ms | 2.6302 ms |
| .NET Release 每 100,000 次派发的线程分配 | 31,200,000 B | 0 B |
| .NET 七轮中位数，每次派发 | 890.273 ns | 230.487 ns |

Unity 使用带正对照的 ProfilerRecorder，早期 Mono 线程字节计数对旧实现也返回零，无法区分。独立 .NET 探针分别编译两版 CallbackGroup，将 Unity Profiler 调用替换为空操作。两次都关闭分层编译、预热 10,000 次，逐轮校验回调总和。独立探针两侧均有可空分析提示。结果仅覆盖本机稳定注册的派发循环，变更注册表后仍需重建，不据此估算 Player 帧率。

## 公共能力和审查

[能力索引](public-capabilities.md)列出全部 17 个公共 Unity 包的接入、正常路径、失败、释放和复验位置。自动检查逐包核对条目和验证链接。新增[第一人称控制测试](../packages/com.ainative.unitycore.3c/Tests/FirstPersonTests.cs)，在隔离的 AssetsDemo 引入 3C 并启用 Core 和 3C 测试，覆盖服务注册与停止、角度限制、沿墙滑动和完全受阻。

独立审查覆盖工具、服务端和 Unity。根据复核补齐配置回滚、GUID 冲突、成功回执乱序和同步指针回调反例，修正应急本地化与输入测试依赖说明。服务端首次重构修正可空 Tick 传参，测试也改为精确识别公开 setter，避免把只读属性误判为可写。

## 与第六批比较

| 验证 | 第六批 | 第七批实际结果 |
| --- | --- | --- |
| .NET 构建与全量测试 | 34 个项目，882 通过 | 锁定还原，37 个项目，0 警告、0 错误。两轮各 898 通过，无跳过，逐程序集和完整用例名核对，无缺失。 |
| Python | 133 通过 | 140 通过，含边界 34、功能 12、配置 10。 |
| 原生与 v2 | 115 个真实进程 | 退出码和结果码一致，原生桥摘要与线程探针一致。截断与变异各 1,422 个偏移，残留世界 0。 |
| 存档 Full | 53 个样本、30 项复验 | 同上批。首次运行因能力索引尚未补齐而失败，最终重跑通过。发布平台证据仍跳过。 |
| 服务端 | 433 通过 | 集成复跑 437 通过，关键场景 9 个，6 个角色正常关闭。球赛 Worker 空房启动与退出探针另验。 |
| 棋盘 | 两种重载设置下单机各 34 通过、1 跳过，双网关各 35 通过 | 名称和结果相同，跳过的联机用例在双网关实际执行。两套各 2 个 Play 周期通过，快慢帧及远端检查点一致。 |
| 球赛 | 每种重载设置下 Play 103、退出组 28 | 每种 Play 103、退出组 30 全过。八组 CLI 对照一致，含第 90、91 步续跑。 |
| 模板 | 8 个组合、230 个检查点 | 全部一致，8 组各 2 个 Unity 测试、4 个联机示例和组合模板 3 组各 5 项通过。 |

## 环境与限制

Apple M4 Pro，macOS 26.7.3，.NET SDK 10.0.202，Python 3.14.7，Unity 6000.3.23f1，Unity CLI 1.3.0。集成验证树 `ef65db77d23a7aae49aaf198d8ab04a41d0dd318`，最终树 `993b7890b23ec2237ee9549a03ebd783f87503b8`。两者只差两处 FSM 文件格式、3C 测试和索引。临时快照用于版本比对，用户仓库未提交。以 `dc46c19` 及第六批树分别重放补丁均得到最终树。工作区代码逐文件核对，说明文档另行更新和检查。

输入测试冷启动时，Metal 的 UnityShaderCompiler 在导入过程中断并重启，Editor 测试 XML 显示通过，日志门禁仍按失败处理。无图形运行无法初始化预览窗口。编辑器确认操作会改变输入表与资源，只恢复其中一个会触发版本不一致。在 `input-verified` 隔离副本中，成对恢复 `TestInput/Input.xlsx` 和 `Assets/Resources/AiNativeInput.json`，保留独立键盘结果，用 `input-verified-reset.py` 重跑编辑器、两种 Play 设置及日志检查。`logs/input-verified-pair.log` 对应最终复验，另一副本 `input-final` 的结果相同。键盘 1 项、编辑器 2 项、设备各 15 项通过，每组 9 条测量。冷启动稳定性仍待跟踪。

本批没有重建 Player，未复验 Windows、Linux、移动设备、真实设备输入、长时及发布压力、完整 AssetsDemo 扩展测试或外部 CI。单独执行的包用例不抵消历史失败。第 08 批继续 P1-09、P1-11、P2-06 和 P2-07。
