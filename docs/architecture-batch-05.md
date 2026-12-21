# 第 05 批 · 模板规则、程序集与插件部署

2026-12-17 在 macOS arm64 完成[整改计划](architecture-remediation.md#八批实施顺序)的 P0-10、P1-04、P1-05 和 P1-06。[第四批](architecture-batch-04.md)的 878 项 .NET 测试全部保留，新增 1 项球赛反例。8 个新建工程的 Unity 和 Runner 共 230 个检查点一致。**AssetsDemo 的 27 项已知失败仍在**，详见[对照第四批](#对照第四批)。

[机器记录与代码指纹](evidence/architecture-batch-05/2026-12-17-dc46c19-osx-arm64.json) · [独立游戏工具](game-tools.md) · [工程规范](engineering-guidelines.md)

## 先写反例

以第四批验证树 `84793f99897fb79e6ea6afec42aa34b8337eb9f2` 为起点。第一轮只加[架构测试](../scripts/test_check_architecture.py)和[部署测试](../scripts/test_unity_physics.py)，留存 `red-tests.patch`。首轮 7 个测试方法出现 21 个失败子项，随后才改实现。下表中后续反例针对拆分和独立审查期间发现的问题，次数不计入首轮。

| 原始记录 | 复现结果 |
| --- | --- |
| `logs/red.log` | 四个模板无法脱离宿主单独编译规则。联机引用范围、生产和跨包测试友元缺少约束。示例部署与游戏检查漏掉错位、改名和已装文件变化。 |
| `logs/friend-probe.log` | 在旧实现只移除两个生产友元，构建因示例仍使用内部成员而失败，包含 `CS0122`。 |
| `logs/red-checkpoint-run.log` | 三人名单能与双人物理状态混用，`Assert.Throws` 未收到异常。此前 `red-checkpoint.log` 因公共 Runner 仍引用旧的计分模块位置而编译失败，未计为反例。 |
| `logs/red-import.log` | 3 个子项失败。Editor 平台限制、禁用目标以及发布中断后的原文件恢复存在缺口。 |
| `logs/red-location.log` | 首次写入前没有拒绝链接目录。无 Git 版本的本地原生构建在记账时触发 `KeyError`。 |
| `logs/red-android.log` | 2 个失败、1 个错误。Unity 的 Any 平台排除项可独立存储，清理构建缓存后 Android 准备流程也可能误用桌面桥。 |

## 模板规则隔离

- [Game.Rules](../templates/singleplayer/Rules/Game.Rules.csproj) 承载规则和状态。Unity 同源程序集禁用引擎引用并限制预编译依赖。物理挑战接收 `IPhysicsWorldFactory`，具体 Jolt 实现在宿主装配。
- [Game.Hosting](../templates/singleplayer/Hosting/Game.Hosting.csproj) 承载计分模块、挑战模块与各模板的编解码。Unity、Runner 和可选 Server 使用相同源文件。生成配置时由实际使用方直接引用配置程序集，移除传递依赖后再次验证了 9 项配置测试。
- [迁移逻辑](../scripts/game_template.py)搬移已有计分模块和 Unity 元文件。挑战模板只自动拆分已知版本。使用新版 SDK 入口对第四批生成的实时物理、联机、存档工程实测，自定义规则会拒绝迁移并保留文件与版本锁定，预演无写入，恢复已知源码后应用成功并保留模块 GUID。使用方法见[游戏工具](game-tools.md)。
- 另测从空目录创建、增装、克隆恢复、冲突和回滚。首次复验发现回滚残留空目录、缺少部署记录遮蔽回放错误，修复后工具套件 4 项、生成套件 8 项、功能套件 11 项均通过。

| 模板 | 单机附加能力 | 单机检查点 | 联机配置检查点 | 终态 |
| --- | --- | ---: | ---: | --- |
| basic | 无 | 3 | 3 | 得分 1 |
| turn-based | 存档 | 11 | 11 | Player 1 wins |
| realtime | 存档 | 56 | 56 | All flags collected |
| realtime-physics | 存档及物理 | 45 | 45 | Gate reached |

每组运行 2 项 PlayMode 并验证回放，均为 `ReplayMatched`，拒绝输入为 0。联机配置也执行对应的 Server 演示，终态与两个模式的 Runner 一致。这里的 Unity 对照走游戏本地路径。真实双客户端跨网关对战由 GridGame 覆盖。

## 联机依赖与友元

**P1-04**　[联机运行时程序集](../packages/com.ainative.unity.multiplayer/Runtime/AiNative.Unity.Multiplayer.asmdef)显式列出协议、Google.Protobuf、Hosting、System.Text.Json 四个预编译引用。[检查脚本](../scripts/check_architecture.py)和反例覆盖漏引与隐式放开依赖。在最小联机工程中临时移除 `Google.Protobuf.dll`，Unity 实际编译报 `CS0246`。恢复后检查 `PlayerWithoutTestAssemblies` 依赖图，四个引用均存在，联机运行时、规则、宿主与表现程序集均未引入 Editor。依赖图不含测试支持或房间验收程序集。此项未构建 Player。

**P1-05**　原有两个生产友元分别暴露了服务内部房间状态和球赛内部状态。独立审查后收紧为以下入口。

- [TurnRoomGame](../src/AiNative.Server.Rooms/TurnRoomGame.cs)提供双人手动回合所需的受保护回调，内部适配器按房间独占实例并检查线程。房间状态实现仍为内部类型。验证包括服务端测试和真实棋盘联机回放。
- [ArenaCheckpoint.FromSnapshot](../examples/AiNative.PhysicsSandbox/ArenaCheckpoint.cs)复制并检查座位、存活名单、刚体和物理状态。[新增反例](../tests/AiNative.Tests/ArenaStateBoundaryTests.cs)验证三人名单与双人物理状态的组合被拒绝。
- UnityCore 跨包测试仅经包内[测试支持程序集](../packages/com.ainative.unitycore/TestSupport/PlaySession.cs)重置或结束会话。NetworkDemo 首次编译暴露了清单中缺少 Core 的 `testables`，补齐后两种域重载均通过。保留包内测试、编辑器工具以及资源包延迟后端等已有的专用友元，检查脚本限制已纳入检查的项目与 UnityCore 运行时的友元。

## 插件部署

[共享校验](../scripts/unity_plugins.py)统一验证 GridGame、PhysicsSandbox 和独立游戏，三个宿主仍各自定义插件布局。[元数据读取](../scripts/unity/PluginIdentity.cs)使用 .NET 自带程序集标识接口，避免执行游戏代码。预检检查 Assets 内的保留名称、位置、链接、改名后的程序集标识、当前支持的导入设置和上次部署摘要。遇到未知且无冲突的插件会报告并保留。示例发布失败恢复本次管理的文件。

准备成功后记录托管程序集标识、相对路径与 SHA-256，物理工程还记录原生桥 ABI、平台、输入和二进制摘要。独立游戏的 doctor、Unity 验证和构建会核对实际安装文件。最后一次审查修正了 Any 平台独立排除项和 Android 隔离准备，最终脚本重新读取了 8 个工程，均与各自的 Unity 验证清单一致。Android 仅测试准备逻辑，导入检查仅覆盖已识别的 PluginImporter 字段。

## 对照第四批

使用 macOS 26.7.3、Apple M4 Pro、.NET SDK 10.0.202、Python 3.14.7、Unity Editor 6000.3.23f1 和 Unity CLI 1.3.0。下表的重复执行、域重载组合和探针分别记账。测试总数不跨套件累加。

| 范围 | 第四批 | 第五批与比较方法 |
| --- | --- | --- |
| 构建和格式 | 34 个项目，386 个文件 | Debug 构建 0 警告、0 错误。格式检查覆盖 387 个文件，0 个需调整。仍有相同的 14 条项目引用元数据诊断。 |
| .NET | 878 通过 | 879 通过，0 失败、0 跳过。按程序集、完整测试名和次数对照 TRX，仅归一化 47 个路由往返用例的随机标识及其嵌套编码。引擎 321、服务 433、存档 30、输入 56、本地化 39。 |
| Python | 119 通过 | 133 通过。边界组合从 16 增至 30，其余十组通过数相同。截图组在临时目录提供 Pillow 13.0.0 后重跑。 |
| 原生与 v2 | Jolt ABI 5，115 个进程 | 原生二进制及 4 份部署副本的 SHA-256 与第四批一致，线程启动探针结果相同。逐项比对进程名、预期及实际退出码、诊断码，均相同。截断和修改各 1422 个位置，未遗留物理世界。 |
| 存档 Full | 53 个样本，复跑 30 项 | 全部通过。仍跳过 Release 平台证据，`releaseReady=false`。 |
| 服务与球赛 Worker | 6 个角色，9 个关键场景 | 433 项复跑通过，6 个角色就绪并正常退出，3 份性能记录存在。另测空房启动和退出，6 个进程正常关闭，两份 CSV 仅含表头。 |
| GridGame 离线 | 每种重载 23 通过、1 跳过 | 完整名称和结果一致，进出 Play 2 项通过。快慢各 16 个检查点，故意更改回放仍报 `CheckpointMismatch`。 |
| GridGame 双网关 | 每种重载 24 通过 | 进出 Play 2 项通过。离线跳过的 `TwoClientsFinishAcrossGateways` 在此两次均通过。每组 16 帧、13 个 Worker 检查点，双方各恢复一次。 |
| PhysicsSandbox | 每种重载 Play 96、退出 28 通过 | 测试名和结果一致，含上批独立复验的 29 项。2 个工作线程，匀速、追赶、从 90 与 91 恢复分别比对 245、245、153、150 个检查点。 |
| NetworkDemo | 每种重载 Play 35、Edit 1 通过 | 逐项一致，核对了 158 份源文件指纹。 |
| 生成游戏 | 综合工程 5 项，增装存档后每组 5 项 | 全部保留。最小单机及三个带存档挑战模板各 2 项通过。复用上批 `ApplicationCycle` 探针，最小工程与综合工程在两种重载设置下连续两次进出 Play，4 组通过。 |
| AssetsDemo | 每种重载 Play 70 通过，关闭重载时钟 19 通过 | 上述全部一致。开启重载时完整 EditMode 仍为 85 通过、27 失败，112 个完整名称和结果逐项一致。 |

**AssetsDemo 仍有失败。** 内置后端的原脚本在 EditMode 遇到 `Switching to WindowsStandaloneSupport is disabled` 后中止。单独切换到关闭域重载并补跑 PlayMode 和时钟组，未跑关闭重载的完整 EditMode。保留 `assets/builtin-EditMode-reload-On.xml` 与 27 项失败名称。

**UIDemo 为本批补测。** 标准脚本在默认 Windows 目标的 SBP 资源构建处遇到相同的平台限制。隔离副本中用临时 Editor 方法显式传入 `BuildTarget.StandaloneOSX`，核对 10 份构建产物和部署文件的摘要，移出临时方法后再运行测试。开启和关闭域重载分别通过 UI 包 EditMode 36 项、PlayMode 113 项及 UIDemo 场景 15 项。此处均为 macOS Editor 结果，原脚本固定写入的 Windows 平台标签不适用。

## 复核与边界

本地证据目录为 `TestResults/remediation-05-dc46c19-20261217-105229/`。保留原始日志、XML、TRX、摘要、探针和差异补丁。在该目录运行 `shasum -a 256 -c checksums.sha256` 可检查保留的证据，工作副本和 Unity 缓存不计入清单。

- 验证均使用隔离副本，仓库 HEAD 保留为 `dc46c19`。临时快照仅用于验证。`final/` 下的 .NET、v2、服务、存档及同一快照生成的游戏对应树 `e9230d9a0701ddb4c84fae1cc088e6c79d180e1e`。
- 最后修改的是 `unity_plugins.py`、`unity_physics.py` 和 `test_unity_physics.py`。最终验证树 `787a5262327719da2cae8b88c7d7f459e2595497` 重跑构建、格式、架构、边界、游戏工具、旧版本升级、安装文件比对以及三组棋盘与球赛宿主流程。详见 `verified/`、`matrix/` 和 `logs/`。
- `verified/fifth.patch` 相对第四批验证树，`verified/code.patch` 相对 `dc46c19`。两个补丁分别在临时 Git 索引还原相同的验证树。机器记录列出工作区比对过的代码摘要、删除路径、命令与非零退出。叙述性文档另行检查。
- 未验证 Windows、Linux、实际 Player、IL2CPP、移动端构建、生成游戏的双客户端在线对战、远端 CI 或发布资格。现有已知失败单独跟踪。后续范围见[第 06 批计划](architecture-remediation.md#八批实施顺序)。
