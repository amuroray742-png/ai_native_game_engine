# AI Native 游戏框架

游戏拥有规则、场景与装配。框架提供可复现的模拟、宿主工具和可选 Unity 应用服务。[长期设计](docs/ai-native-game-engine-design.md) · [开发规范](docs/engineering-guidelines.md) · [七轮架构决策](docs/architecture-review.md) · [整改计划](docs/architecture-remediation.md)

GridGame（手动回合）与 PhysicsSandbox（60 Hz Jolt 刚体）共用纯 C# 模拟内核、快照、回放和无头 CLI。GridGame 支持双人联机，PhysicsSandbox 提供桌面单机球赛和 2～4 人联机球赛。掉线后可以换网关重连。公开 TCP 与服务间双向 TLS 使用 Protobuf v2，部署配置、CLI 文本、场景、快照与回放使用 JSON。[框架契约](docs/framework-v2.md) · [联机协议](docs/server-protocol.md)

[配置管理](docs/configuration.md)支持 Excel 和 JSON 配表、分端生成、校验与下局重载。Unity 编辑器单机和[无头 Agent](docs/agent-play.md#从同一局面试调) 可在同一个检查点试调棋盘伤害或球赛掉落上限，回到原局面并逐段复验。

| 我想做什么 | 从哪里开始 |
| --- | --- |
| 存档、读档与迁移 | [玩家存档](docs/save.md)覆盖独立项目、GridGame 和 PhysicsSandbox，具体平台范围见[回归报告](docs/save.md#12-回归与发布报告) |
| 查询桌面性能 | [独立游戏跨平台接入与 Player 性能基线](docs/desktop-baseline.md) |
| 翻译游戏界面或切换语言 | [本地化与 Excel 配表](docs/localization.md)覆盖 GridGame 和 PhysicsSandbox 的菜单、对局与联机界面 |
| 在自己的仓库开发游戏 | 运行 `python scripts/game.py create ../MyGame`，按提示选择单人／多人和 Jolt 物理。打开 `MyGame/Unity` 并按 Play 即可试玩计分小游戏。需要 Git、Python 3.9+、本仓库指定的 .NET SDK 和 Unity 6000.3.31f1。[改规则、添加功能与升级](templates/singleplayer/README.md) |
| 在命令行完成并回放一局 | [运行单机示例](#运行)；Unity 操作见 [GridGame](examples/unity/GridGame/README.md) 和 [PhysicsSandbox](examples/unity/PhysicsSandbox/README.md) |
| 在本机玩双人 GridGame | [启动六进程服务器](examples/server/GridGame/README.md)，再按[双人联机步骤](examples/unity/GridGame/README.md#双人联机)连接两个客户端 |
| 玩 2～4 人 PhysicsSandbox 球赛 | [开服、建房和加入步骤](examples/unity/PhysicsSandbox/README.md#联机球赛) · [Android 摇杆试玩](examples/unity/PhysicsSandbox/README.md#android-球赛) |
| 查某项能力在哪个版本和平台验过 | [验收总索引](docs/acceptance-index.md)按模块列出环境、证据和缺口。[八批整改最终验收](docs/architecture-batch-08.md)单列当前工作区与发布平台的结论。主线 `af47aed` 的 Windows、Linux 无头作业及平台比较已通过。[CI 运行](https://github.com/amuroray742-png/ai_native_game_engine/actions/runs/46610416038) |
| 用程序操控游戏 | [交互式 JSON 会话、动作查询、随机验证与批量对局](docs/agent-play.md) |
| 决定下一项工程工作 | [工程路线图](docs/roadmap.md)给出当前整改顺序与后续验证目标。已验能力按具体版本查阅，[公共能力索引](docs/public-capabilities.md)提供 Unity 包和可选 FSM 的示例与复验入口 |

生成器使用当前 Git 提交和 `origin` 地址锁定框架。如果使用本地镜像，加 `--framework-url <可共享的框架仓库地址>`。新游戏可放在框架外的任意新目录或空目录。

[四种可玩模板与开发工具](docs/game-tools.md)覆盖计分、回合、实时和 Jolt 实时物理。脚本化创建可用 `python scripts/game.py create ../MyGame --mode multiplayer --physics --non-interactive`。默认配置是单人、无物理。以后在游戏根目录运行 `python Framework/scripts/game.py add physics multiplayer` 即可补装，重新克隆后运行 `python Framework/scripts/game.py prepare`。旧生成器 `new_game.py` 仍可直接创建默认项目。联机模板自带主菜单、房间界面和服务端。游戏在同一份规则里定义操作和可见结果。运行 `dotnet run --project Server -- demo` 可以先看服务端算出的分数；运行 `python Framework/scripts/game.py server start` 后可以用两个客户端建房试玩。[物理接入](templates/features/physics/docs/physics.md) · [联机接入](templates/features/multiplayer/docs/multiplayer.md)

物理后端锁定 Jolt/joltc，支持 0–16 个工作线程。PhysicsSandbox 的场景、存档和回放使用球赛游戏版本 3，示例配置 `workerThreads=2`。恢复与回放要求构建、环境及物理线程配置匹配。当前原生 ABI 为 5。源码、NuGet 锁定恢复和历史 ABI 4 的迁移证据分别见[依赖说明](third_party/README.md)与[物理分层迁移](docs/managed-physics-migration.md)。[总设计](docs/ai-native-game-engine-design.md)

## 运行

需要 global.json 指定的 .NET 10 SDK。GridGame 不需要原生库：

```sh
dotnet restore --locked-mode
dotnet run --project examples/AiNative.Examples.Runner -- games
dotnet run --project examples/AiNative.Examples.Runner -- describe --game grid-game
dotnet run --project examples/AiNative.Examples.Runner -- run --scenario examples/data/grid.scenario.json --seed 42 --commands examples/data/grid.commands.json --snapshot-out grid.snapshot.json --replay-out grid.replay.json
dotnet run --project examples/AiNative.Examples.Runner -- replay --input grid.replay.json
dotnet run --project examples/AiNative.Examples.Runner -- inspect --snapshot grid.snapshot.json
```

物理示例先构建原生桥接。Windows x64 需要 MSVC C++ 工具（支持 VS 安装的 CMake/Ninja）；Linux x64 需要 C++17 编译器、CMake、Ninja、Git。Python 3.10+ 脚本会取得并检查固定 Jolt 与 joltc 源码提交，不安装全局软件：

```sh
python scripts/build_native.py
dotnet build
dotnet run --project examples/AiNative.Examples.Runner --no-build -- run --scenario examples/data/physics.scenario.json --seed 42 --commands examples/data/physics.commands.json --snapshot-out physics.snapshot.json --replay-out physics.replay.json
dotnet run --project examples/AiNative.Examples.Runner --no-build -- replay --input physics.replay.json
```

输出目标必须不存在且父目录存在。显式相对路径按当前工作目录解析。stdout 一份 JSON，stderr 诊断；退出码 0 完成、1 宿主/模拟故障、2 输入错误、3 回放分歧。无参数或 `--help` 显示帮助。

`run --snapshot FILE --commands FILE` 继续已有对局；`--expect-config SCENE` 可检查内嵌配置。恢复和 replay 要求同构建、同环境；`compare --expected A --actual B` 只比较两份同起点、同配置、同操作的证据，允许来源环境不同，不运行游戏、不加载 Jolt。

## 模块

| 位置 | 职责 |
| --- | --- |
| src/AiNative.Core | 泛型运行时、输入调度、Tick、随机、故障及生命周期 |
| src/AiNative.Hosting | 模块契约、内存协议、快照、回放、差异、两种表现缓冲 |
| src/AiNative.Headless | 可复用宿主库，文件、环境与 CLI 编排 |
| src/AiNative.Physics / Physics.Jolt | 可选物理接口、托管实体映射/快照/恢复及 netstandard2.1 DllImport 适配 |
| src/AiNative.Multiplayer.Protocol / AiNative.Server.Protocol | 客户端公开消息与服务间内部消息的 Protobuf schema、编解码和校验 |
| src/AiNative.Server / AiNative.Server.Host | Actor、传输、日志与生命周期；Host 分别启动 Gateway、Auth 或 Lobby |
| examples/AiNative.GridGame.Multiplayer.Protocol | 供 Unity、Worker 适配及测试客户端共用的 GridGame 命令、观察和事件编码 |
| examples/server/GridGame | Worker 入口、玩法服务端适配、六进程部署模板与双人操作序列。[部署与日志](examples/server/GridGame/README.md) |
| examples/AiNative.GridGame / GridGame.Hosting | 网格规则与专属协议 |
| examples/AiNative.PhysicsSandbox / PhysicsSandbox.Hosting | 实时物理规则与专属协议 |
| examples/AiNative.PhysicsSandbox.Multiplayer.Protocol / examples/server/PhysicsSandbox | 球赛输入和权威快照格式、驱动 Jolt 的房间和本机部署配置 |
| examples/AiNative.Examples.Runner | 无头示例可执行入口，显式注册游戏与物理工厂 |
| packages/com.ainative.unity | 场景生命周期、手动与固定步长推进、类型化 Tick 交付 |
| packages/com.ainative.unity.multiplayer | 两个示例共用的登录、房间与重连会话 |
| packages/com.ainative.unitycore | Unity 应用模块生命周期、日志与表现回调，PhysicsSandbox 直接引用仓库中的源码及测试 |
| packages/com.ainative.unitycore.assets | 本地资源句柄、作用域、共享 AssetBundle、实例池、场景及 Editor 分包/校验工具 |
| packages/com.ainative.unitycore.ui | uGUI 窗口所有权、页面/模态导航、缓存、输入焦点与过渡；[包入口](packages/com.ainative.unitycore.ui/README.md) |
| packages/com.ainative.unitycore.audio | 可选 FMOD 模块，播放二维音效和背景音乐。[接入步骤](packages/com.ainative.unitycore.audio/README.md) |
| packages/com.ainative.unitycore.network | Unity 应用 HTTP 请求、TCP 有序二进制消息、显式重连与关闭清理。[接口与验收入口](packages/com.ainative.unitycore.network/README.md) |
| examples/unity/UIDemo | 独立 UI 交互示例、真实 Bundle 集成与双 Domain Reload 验收 |
| examples/unity/NetworkDemo | 独立 HTTP/TCP 回环示例、双 Domain Reload 验收与 Windows IL2CPP 冒烟。[启动与验收](examples/unity/NetworkDemo/README.md) |
| examples/unity/AssetsDemo | 独立资源示例及 Windows Player 冒烟入口，不依赖 Jolt |
| examples/unity/GridGame | 独立 Unity 工程，含 Play 场景、Sprite 棋盘、UGUI HUD 和 PlayMode 验收 |
| examples/unity/PhysicsSandbox | 独立 Unity 工程，提供单机四席球赛、2～4 人联机球赛和预测画面 |
| native/jolt | 原生资源聚合、BodyID 批量接口、内部状态验证及必要 joltc 扩展 |
| third_party | 下载的 Jolt/joltc 源码与 NuGet 包；版本锁定，下载内容不提交 Git |

Core 和可移植库保持 netstandard2.1 / C# 9；Headless、Runner、测试使用 .NET 10。框架没有 Example 引用，也没有反射插件发现或通用 ECS。

UnityCore 声明 [UniTask 2.5.11](https://github.com/Cysharp/UniTask/releases/tag/2.5.11) 依赖，并引用 `UniTask` 程序集，供 Unity PlayerLoop 异步等待使用。使用 UnityCore 的项目需在 `Packages/manifest.json` 配置 OpenUPM 注册表 `https://package.openupm.com`，作用域为 `com.cysharp.unitask`；[PhysicsSandbox 配置](examples/unity/PhysicsSandbox/Packages/manifest.json)已包含此项。五个 Unity 示例通过各自 manifest 中相对 `file:` 路径直接引用仓库 `packages/` 源码，修改包内 C# 后由 Unity 自动刷新编译，无需 prepare 同步。`prepare` 仅更新纯 C# DLL、原生库和场景数据；修改这些构建输入后仍需执行。工程没有开发者机器的包绝对路径。该依赖仅用于 Unity 侧，纯 C# 模拟内核保持独立；新增依赖不改变 v2 模拟与文件协议。[UnityCore 接入、接口迁移与验收](docs/unitycore-lifecycle.md)

PhysicsSandbox 安装了 Unity CLI 的 `com.unity.pipeline` 插件，固定版本为 `0.10.0-exp.1`（实验版）。打开项目后，可在仓库根目录运行 `unity status --project-path examples/unity/PhysicsSandbox --format json` 检查连接，运行 `unity command editor status --project-path examples/unity/PhysicsSandbox --format json` 读取编辑器状态。CLI 命令显式指定项目路径，以免操作其他已打开的 Unity 工程。

从旧版升级时，先备份并移走示例工程 `Packages/com.ainative.unity`、`Packages/com.ainative.unitycore` 中实际存在的旧内嵌副本（检查其中是否有未合并的手动修改）。这些忽略目录不会随 Git 更新消失，而且会遮蔽 manifest 的本地引用。今后统一编辑仓库根目录 `packages/`；开启 Unity Preferences 中的 Auto Refresh。验收副本由脚本复制为独立目录结构，开发工程不再复制公共包。

## 验证

Unity 包按宿主独立验收。运行脚本时为每轮选择新的输出目录。

| 宿主 | 复现入口 | 覆盖内容 |
| --- | --- | --- |
| [UIDemo](examples/unity/UIDemo/README.md) | `python scripts/verify_unity_ui.py TestResults/ui-editor-new`；Windows Player 使用 `verify_unity_ui_players.py` | 双 Domain Reload、真实 Bundle、Mono／IL2CPP 交互；原生输入与系统窗口关闭有[独立步骤和证据](docs/unitycore-ui.md) |
| [AssetsDemo](examples/unity/AssetsDemo/README.md) | `python scripts/verify_unity_assets.py TestResults/assets-new --backend both --renderers both --baseline-fixture --players` | Builtin／SBP、Forward／Forward+、Windows Mono／IL2CPP；Shader 专项另见示例说明 |
| [NetworkDemo](examples/unity/NetworkDemo/README.md) | `python scripts/verify_unity_network.py TestResults/network-new` | HTTP／TCP 回环、双 Domain Reload、真实退出重入及 Windows IL2CPP |
| [GridGame 联机](docs/server-protobuf-acceptance.md#复现) | `python scripts/server/verify_remote_clients.py --clients il2cpp --run-id grid-player-new`；双 Editor 使用 `--clients editor` 和新的 run-id | 六进程服务、双客户端重连、双方棋盘与 Worker 回放逐步核对 |

**试玩 GridGame**。安装并授权 Unity 6000.3.31f1，在仓库根目录准备公共包、DLL 和场景数据，再打开 GridGame 工程。

```sh
python scripts/unity_grid.py prepare
unity run examples/unity/GridGame -- -executeMethod AiNative.Examples.GridGame.Play.Editor.GridUiBuilder.BuildContent
unity open examples/unity/GridGame
```

在 Project 窗口双击 [Assets/Scenes/GridGame.unity](examples/unity/GridGame/Assets/Scenes/GridGame.unity)，点击工具栏 **Play**，从主菜单选择「单机游戏」，在 **Game** 视图点击左下角的薄荷色棋子，再点右边一格移动，点珊瑚色棋子攻击。「结束回合」切换行动方，「重开」新开一局。「联机游戏」使用同一个客户端。Mac arm64 打包与双客户端实测见 [GridGame 说明](examples/unity/GridGame/README.md#在-mac-上打包和测试)。

使用 `python scripts/unity_grid.py verify --output TestResults/grid-play` 执行 PlayMode 和 CLI 对照。脚本使用临时工程副本，分别验证开启和关闭 Domain Reload 的情况，输出目录必须是新的。[验收方式与证据](docs/unity-play-host.md)

**试玩 PhysicsSandbox**。在 Windows x64 或 Apple Silicon Mac 上准备 Jolt 原生库和球赛工程，再打开场景按 Play。

```sh
python scripts/build_native.py
python scripts/unity_physics.py prepare
unity run examples/unity/PhysicsSandbox -- -executeMethod AiNative.Examples.PhysicsPlay.Editor.SandboxContent.BuildContent
unity open examples/unity/PhysicsSandbox
```

打开 [PhysicsSandbox 场景](examples/unity/PhysicsSandbox/Assets/Scenes/PhysicsSandbox.unity)。从桌面主菜单选择「单机游戏」即可与三个电脑对手开赛。选择「联机游戏」可以创建或加入最多四人的球赛，房主在至少两人就绪后点开始。用摇杆或 WASD 控制自己的小球，避开四个洞，最后存活的玩家获胜。[开服与操作说明](examples/unity/PhysicsSandbox/README.md#联机球赛)

运行 `python scripts/unity_physics.py verify --output TestResults/physics-play` 可在临时工程中复现球赛的 Editor PlayMode、退出 Play，以及两种 Domain Reload 设置下与 CLI 的逐步比较。使用新的输出目录。[当前球赛验收入口](examples/unity/PhysicsSandbox/README.md#验证)

**无头回归**按下列顺序运行。

```sh
python scripts/build_native.py
dotnet restore --locked-mode
dotnet build --no-restore
dotnet test --no-build --no-restore --logger trx --results-directory TestResults/unit
dotnet format --verify-no-changes --no-restore
python scripts/verify_v2.py --output TestResults/v2
```

验收目录必须不存在。脚本保存输入、快照、回放、命令、stdout/stderr、环境清单及独立进程的原生损坏状态检查。CI 分别在 Windows/Linux 构建原生库并运行同一套验证，平台间比较单独归档。[验收索引](docs/v2-acceptance.md)区分实际执行结果与待验证范围。

旧材料不自动迁移：依据 examples/data 重写场景与操作文件，再通过 v2 Runner 重新生成快照/回放。v1 材料与阶段历史仍在 docs/contracts/phase-2 和阶段记录中；旧脚本仅报告入口已退役。
