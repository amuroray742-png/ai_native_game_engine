# Unity 6000.3.31f1 工程升级

2026-12-21，在 `dc46c19` 基础上的开发工作区，将五个示例、GridGame 虚拟玩家和单机模板从 6000.3.23f1 升至 **6000.3.31f1（52445af23368）**。[Windows CI](../.github/workflows/unity.yml) 同步使用 `unity-6000.3.31f1` 标签。上轮同机内存对照仍见[第六轮记录](assets-metal-reuse.md)，本轮未改动预热、缓存或释放逻辑。

## 升级已有检出

- 安装并授权对应 Editor 和目标平台模块。macOS ARM64 使用 Mac IL2CPP。已生成的独立游戏有自己的 Unity 工程和框架提交，不会随本仓库自动升级。[生成器](../scripts/new_game.py)从 Git 提交取模板。未提交的工作区改动不会进入新游戏。
- 按 [GridGame](../examples/unity/GridGame/README.md)、[PhysicsSandbox](../examples/unity/PhysicsSandbox/README.md)、[UIDemo](../examples/unity/UIDemo/README.md) 和 [AssetsDemo](../examples/unity/AssetsDemo/README.md) 各自入口重新构建、部署当前平台资源。目录和 Bundle 必须与 Player 一起更新。[运行时校验](../packages/com.ainative.unitycore.assets/Runtime/AssetCatalog.cs)要求平台和 Unity 版本匹配。旧包不能靠改目录字段复用。
- 以 Editor 实际解析结果同步依赖锁。四个 URP 示例使用 Burst 1.8.31、Collections 2.7.1、Performance Testing 3.7.0，保留 URP 17.3.0 和 SBP 2.6.2。NetworkDemo 和基础模板锁文件未变。包声明的最低 Unity 版本仍为 6000.3。

## 本机验证

Apple M4 Pro，macOS 26.7.3，Unity CLI 1.4.0。独立副本冷导入，模板使用外部临时仓库固定源码。版本设置、依赖锁和实际日志相互核对。[机器记录](evidence/unity-6000.3.31f1-macos.json)保留各组 XML 计数、摘要和 Player 检查结果。共计 1,629 次 Editor 测试通过，包含两种域重载设置以及重复执行。离线跳过的两次双网关用例已单独复验。

| 范围 | 结果 |
| --- | --- |
| 基础检查 | 架构检查、锁定还原、原生桥和 .NET 构建通过。898 项 .NET 测试和 106 项脚本测试通过。 |
| [生成游戏](../scripts/verify_game_editor.py) | 基础单机 2 项。物理和联机组合 5 项，加装存档后域重载开、关各 5 项。 |
| [GridGame](../scripts/unity_grid.py) | 离线每组 34 项通过、1 项因缺网关跳过。另起[双网关验证](../scripts/server/verify_unity.py)，每组 35 项全部通过。每组核对 16 帧和 13 个 Worker 检查点。快慢表现的四组回放与 CLI 一致。 |
| [PhysicsSandbox](../scripts/unity_physics.py) | 每组 PlayMode 104 项、EditMode 30 项，合计 268 次通过。均匀推进、追帧和第 90、91 步续跑的八组轨迹与 CLI 一致。 |
| [NetworkDemo](../scripts/verify_unity_network.py) | 每组 EditMode 1 项、PlayMode 35 项，使用独立回环服务器，合计 72 次通过。 |
| [UIDemo](../scripts/verify_unity_ui.py) | 每组 UI EditMode 36 项、PlayMode 113 项、真实 SBP Demo 15 项，合计 328 次通过。 |
| [AssetsDemo](../scripts/verify_unity_assets.py) | 每种构建后端和域重载组合各通过 EditMode 117 项、PlayMode 71 项。Builtin 和 SBP 合计 752 次通过。 |
| [Shader 专项](../scripts/verify_shader_collection.py) | 自动收集 18 次，双后端生命周期 36 次通过。 |
| [Player 脚本](../scripts/verify_demo_players.py) | UIDemo、AssetsDemo 普通版和验收版脚本编译及隔离检查通过。 |
| [macOS ARM64 IL2CPP](../scripts/verify_assets_metal.py) | AssetsDemo 普通版与验收版构建及产物检查通过。验收版通过四个合并包严格匹配，域重载开、关分别有 35、34 个变体。SBP 开启重载的包完成 6 轮正常、6 轮混合及额外 2 次强退。 |

本机 GridGame 与 PhysicsSandbox 原有的 23f1 资源均已备份。两款游戏各自部署新的 3 个 Bundle 和目录，包含本地化资源，按文件核对大小与 SHA-256。部署内容和原始日志不提交 Git。

复验时在仓库根目录依次执行以下命令，使用尚不存在的输出路径。准备工作见[验收索引](acceptance-index.md)。模板检查使用已包含本轮修改的提交，球赛测试应单独运行并保持窗口焦点。

```sh
python3 scripts/unity_grid.py verify --output TestResults/grid-31
python3 scripts/server/verify_unity.py --run-id grid-31-duel
python3 scripts/unity_physics.py verify --output TestResults/physics-31
python3 scripts/verify_game_editor.py ../game-31-check
python3 scripts/verify_unity_network.py TestResults/network-31 --editor-only
python3 scripts/verify_unity_ui.py TestResults/ui-31
python3 scripts/verify_demo_players.py TestResults/demo-31
python3 scripts/verify_unity_assets.py TestResults/assets-31 --backend both
python3 scripts/verify_shader_collection.py TestResults/collection-31
python3 scripts/verify_assets_metal.py TestResults/metal-31 --batch --merged TestResults/collection-31 --rounds 6 --burst 2
```

## 失败和边界

- 升级前在 Mac 上复现 UIDemo 构建尝试切换到 Windows，SBP 返回错误。[构建入口](../examples/unity/UIDemo/Assets/Editor/UIDemoBuilder.cs)改用当前目标后原副本构建成功。原脚本还会把 Mac 写为 Windows，已改为读取主机平台并核对目录和 Editor 版本。单测覆盖错误平台、错误版本以及失败时的报告。
- 首次 AssetsDemo 普通版构建成功，验收版在 IL2CPP 代码生成时收到 `SIGBUS`，子进程退出码 138。系统记录的栈顶位于 `libcoreclr.dylib`。全新副本重建两版并跑完验收，未再触发。尚未确定崩溃原因，应在后续干净构建中复查。
- 仍有 Editor 编译警告，包括可空引用和未等待任务。此次没有复跑两小时内存专项、进行人工交互验收或覆盖第二台 Metal 设备、Windows、Linux、移动真机与远程 CI。正式发布仍取决于 [P2-07](architecture-remediation.md) 的平台证据，优先级见[路线图](roadmap.md#当前优先级)。
