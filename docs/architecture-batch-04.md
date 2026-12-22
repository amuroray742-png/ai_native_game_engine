# 第 04 批 · 服务依赖、应用装配与偏好隔离

2026-12-17 在 macOS arm64 上完成 [P1-01、P1-02、P1-03](architecture-remediation.md#八批实施顺序)。[第三批](architecture-batch-03.md)的 878 项 .NET 测试全部保留并通过。球赛每种域重载新增 11 项 PlayMode。**AssetsDemo 完整 EditMode 仍有 27 项失败**，112 项的名称和结果与第三批逐项一致。

[机器记录、代码指纹和命令](evidence/architecture-batch-04/2026-12-17-dc46c19-osx-arm64.json) · [第三批对照](#对照第三批) · [验证边界](#验证边界)

## 先写反例

从第三批验证树 `8a1b934480912ccc6c16071a3730e3d87c6b3acb` 开始，先加测试，保留 `red-first.patch` 与 `red-tests.patch`，再改运行时。首轮在旧接口上执行了 4 项 Unity 和 2 项 Python 反例，全部按预期失败。需要新声明接口的用例在接口可用后才运行。后续轮次包含重复用例，单列结果。

| 证据 | 失败 / 执行 | 观察 |
| --- | --- | --- |
| `red.xml` | 4 / 4 | 重复提供者诊断缺少双方名称，绑定能读取未声明的接口，反向注册时 UI 解绑过晚，已释放的输入对象还能保存。 |
| `logs/red-template.log` | 2 / 2 | 模板依赖静态订阅，语言包缺少可选的 UnityCore 适配程序集。 |
| `freeze-red.xml` | 1 / 28 | 模块的诊断名称回调可以在启动排序期间更改注册表。 |
| `review-red.xml` | 2 / 29 | 取名阶段仍能写入声明。首个监听者释放实例后，旧通知还会继续。 |
| `logs/red-wiring.log` | 2 / 2 | 生成项目的 GUID 引用未跟随实际程序集，联机运行时无条件依赖验收程序集。 |

第一轮实现后 `green.xml` 有 1 项失败。Unity 在帧末才销毁旧输入组件，测试改为先断言立即停用，再等下一帧重建。最终 `review-green.xml` **29 / 29** 通过，`logs/final-new-game.log` **8 / 8** 通过。

## 服务依赖

[ModuleManager](../packages/com.ainative.unitycore/Runtime/ModuleManager.cs) 用模块在 `OnRegister` 提供和要求的服务建立依赖图，移除 `ModuleOrder`。成功后一次发布本轮声明，取名时禁止重入。缺失接口、重复提供者和带接口名的闭环可分别诊断。每一步从已就绪模块中选注册最早者，实际顺序见 `Core.ModuleStartOrder`。

模块仍可并行初始化自身资源。全部就绪后按序执行 `AfterInitialize`，此时只能读取已声明的依赖。关闭或失败时按进入顺序的逆序释放。应用仍可在停止和运行状态查询接口，普通运行时代码是否绕过声明仍需审查。见[生命周期契约](unitycore-lifecycle.md)。

- [Core 反例](../packages/com.ainative.unitycore/Tests/PlayMode/CoreLifecycleTests.cs)覆盖多接口、稳定顺序、注册回滚、缺失、闭环、取名重入、非法绑定及并发失败收尾。
- UI 与 Config 显式要求 `IAssets`。[UI 测试](../packages/com.ainative.unitycore.ui/Tests/PlayMode/UIOwnershipTests.cs)先注册 UI，再注册资源，验证窗口解绑时资源仍有效。[网络测试](../examples/unity/NetworkDemo/Assets/Tests/NetworkTests.cs)验证只提供 HTTP 的模块无法满足 TCP 消费者。

## 应用装配

场景显式调用 [GameApplication.Open](../templates/singleplayer/Unity/Assets/Game/GameApplication.cs)。同一轮 Play 共享一次启动任务，挂接前检查视图是否仍有效。最小工程直接开本地局。安装功能后按存档、联机顺序装配，`Game.Play` 只引用已安装的功能程序集。房间 UI 随应用根管理，切场景时复用并重新绑定。验收探针放在独立的条件编译程序集。

- [生成工程测试](../tests/scaffold/ApplicationPlayTests.cs)连续加载两次 Main，核对同一应用根、唯一菜单及一次本地开局。联机模板首次 5 项通过，后装存档后在两种域重载下各 5 项通过。另从空目录生成带存档的回合制、实时和实时物理工程，各通过 2 项 PlayMode。
- 最小单机工程另有 2 项 PlayMode 通过。临时 `probes/ApplicationCycle.cs` 在同一 Editor 内连续进入、退出 Play 两次。最小工程和带物理、联机、存档的工程分别开关域重载，4 组均通过，核对 0 或 4 个模块、按钮数量、开局和退出清理。
- 临时 `verify-migration.py` 用第三批计分模板的 GUID 引用、挑战模板的名称引用验证迁移。两组均验证写入失败回滚、保留探针的 Unity 元数据及重复执行无变更。使用旧静态入口的项目需从新版框架脚本发起升级，定制文件按[升级说明](game-tools.md)人工核对。

## 输入与语言

[输入模块](../packages/com.ainative.unitycore.input/Runtime/UnityCore/InputModule.cs)与[语言模块](../packages/com.ainative.unity.localization/Runtime/UnityCore/LanguageModule.cs)均可按需装配，基础功能可独立使用。[输入](input.md)和[语言](localization.md)省略 `profileId` 时沿用原偏好键。传入稳定档案 ID 可隔离偏好。切换时释放旧对象并停止后续通知，同一 EventSystem 上下一帧再创建输入组件。

[球赛测试](../examples/unity/PhysicsSandbox/Assets/PlayTests/SandboxMenuTests.cs)用独立 Core 经过注册、重启与关闭，在 A、B、A 三次装配中检查各自的按键和语言，验证旧对象无法继续写入，派发中释放不会再触发剩余监听者。

## 对照第三批

| 验证项 | 第 03 批 | 第 04 批 |
| --- | --- | --- |
| 锁定恢复、构建、架构和格式 | 34 个项目，构建 0 警告、0 错误 | 相同。格式复查 386 个文件，0 项需改，相同的 14 条项目引用诊断 |
| .NET 完整运行 | 878 项通过 | 878 项通过，0 失败、0 跳过。引擎 320、服务器 433、输入 56、本地化 39、存档 30 |
| Python | 11 组 116 项 | 11 组 119 项通过，新增 3 项生成工程约束 |
| 原生与 v2 | 115 个进程结果符合预期 | 逐项退出码和错误码一致。原生库哈希与线程启动探针一致，截断、变异各 1,422 处 |
| 存档 Full | 53 个样本，复跑 30 项 | 相同，跳过发布平台证据 |
| 六角色服务器 | 6 个正常退出、9 个关键用例，复跑 433 项 | 相同。另启球赛 6 进程，空房间的 2 份轨迹仅有表头 |
| 球赛，每种域重载 | 85 PlayMode、28 EditMode | 96 PlayMode、28 EditMode 全过。匀速、追帧、从 90 和 91 恢复依次核对 245、245、153、150 个检查点 |
| 离线棋盘，每种域重载 | 23 通过、1 跳过 | 相同。两种速度各核对 16 个检查点，另有 2 项编辑器循环通过 |
| 双网关棋盘，每种域重载 | 24 通过 | 相同。覆盖离线跳过的 `TwoClientsFinishAcrossGateways`。两席重连、16 帧、13 个 Worker 检查点匹配，另有 2 项编辑器循环通过 |
| 独立模板，后装存档前 | 4 PlayMode | 5 PlayMode 通过 |
| NetworkDemo，每种域重载 | 34 PlayMode、1 EditMode | 35 PlayMode、1 EditMode 全过 |
| AssetsDemo，每种域重载 | 62 PlayMode | 70 PlayMode 全过 |
| AssetsDemo，开启域重载 | EditMode 85 通过、27 失败 | 完整 EditMode 仍为 85 通过、27 失败 |

.NET 按程序集和完整用例名保留重复次数，仅归一化 47 个协议路由参数用例中的动态 UUID。Unity 按完整用例名和结果核对。球赛新增 8 项 Core、3 项档案测试。多个宿主共享包测试，定向复跑、两种域重载与不同宿主的数量不合并。

## 验证边界

- macOS 26.7.3、Apple M4 Pro、.NET SDK 10.0.202、Unity 6000.3.23f1、Unity CLI 1.3.0。球赛初跑 92 / 96，通过日志发现测试额外启用了 EventSystem。改为在未激活对象上添加组件。独立副本首次缺少原生桥，构建后完整复跑两种模式，未放宽输入断言。
- AssetsDemo 内置渲染管线的完整 EditMode 命令退出码为 1，日志含 `Switching to WindowsStandaloneSupport is disabled`。关闭域重载仅另测时钟 19 项通过，未跑该模式完整 EditMode。失败名单见机器记录，仍需在支持 Windows 目标的平台复验。
- UnityCore 和模板装配分别经过独立静态复核，已处理注册重入、释放中派发、跨场景重绑、程序集引用及迁移回滚。未执行远端 CI、Windows、Linux、移动端、Player、`ROOM_UI_SMOKE` 或生成工程两客户端实战。双网关验证使用棋盘示例。

## 复验入口

[机器记录](evidence/architecture-batch-04/2026-12-17-dc46c19-osx-arm64.json)列出命令、工作目录、非零退出和快照。`$RUN` 指本机忽略目录 `TestResults/remediation-04-dc46c19-20261216-205641/`，`$TMP` 指临时检出与游戏的父目录。快照基于 `dc46c19`，只在隔离副本中创建。`main` 用于构建、.NET、棋盘、服务器与网络示例。`isolated` 仅修改测试 EventSystem 的创建顺序，用于球赛复验。`final` 更新模板和验证工具，复跑受影响的脚本、生成游戏与资源示例。

`final/fourth.patch` 相对第三批验证树，`final/code.patch` 相对 `dc46c19`。主要原始记录位于 `unit/`、`server/`、`physics-isolated/`、`grid/`、`grid-online/`、`network-final/`、`final/` 和 `probes/`。在结果目录运行 `shasum -a 256 -c checksums.sha256` 可核对保留的报告、补丁和日志。
