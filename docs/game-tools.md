# 创建、验收和升级独立游戏

计分模板可以显式启用[配置构建、分组加载与临时试算](configuration.md)。

使用 Git、Python 3.9+ 和 [global.json](../global.json) 指定的 .NET SDK。完整验收需要 Unity CLI、Unity 6000.3.31f1 和对应的桌面构建模块。Jolt 首次编译需要 CMake、Ninja 和 C++ 工具链，联机服务需要 OpenSSL。生成器从框架当前 Git 提交创建独立仓库，使用子模块锁定该提交。请先提交框架修改。

```sh
python scripts/game.py create ../Puck --template realtime-physics --mode multiplayer --non-interactive
cd ../Puck
python Framework/scripts/game.py doctor
python Framework/scripts/game.py run
```

| 模板 | 交互与终局 | 默认夹具 |
| --- | --- | --- |
| basic | 点击计分，开放式 | 加 1 分 |
| turn-based | 两人轮流取 1 或 2 颗石子，拿到最后一颗获胜 | 9 颗，第一位获胜 |
| realtime | 每秒 20 步，左右交替过旗，限时 20 秒 | 过 5 面旗 |
| realtime-physics | 每秒 60 步，Jolt 模拟冲量与运动，20 秒内送球过线 | 到达 3 米目标 |

四种模板的单机和联机项目都直接依赖 `com.ainative.unitycore`，`Game.Play` 引用 `AiNative.UnityCore`。首次打开 Unity 时通过 OpenUPM 解析 UniTask。旧项目升级后执行 `python Framework/scripts/game.py prepare` 可补齐 UnityCore 引用。[输入包](input.md#新项目按需接入)仍按需安装，规则、Runner 和服务器无需引用 UnityCore。

默认选择 basic、单机、无物理。可选 `--mode singleplayer` 或 `multiplayer`。最后一个模板自动选用物理，其他模板可独立添加 `--physics`。打开 Unity/Assets/Scenes/Main.unity 后按 Play。回合游戏单机共用设备，实时游戏在联机时共同控制。开局、输入校验与结算在 Unity、Runner 和可选的 Server 共用的规则里完成。实时模板采用通用权威房间，未开启预测和迟到回算。玩法源码归游戏仓库所有，生成或升级时无需在框架里注册新游戏。

用程序驱动一局或批量验证时，可以运行 `python Framework/scripts/game.py session` 或 [fuzz、balance、reproduce 和 shrink](agent-play.md)。

## 在游戏根目录执行

```sh
python Framework/scripts/game.py test --output TestResults/smoke
python Framework/scripts/game.py verify --output TestResults/regression
python Framework/scripts/game.py benchmark --rounds 5 --output TestResults/bench
python Framework/scripts/game.py report TestResults/smoke TestResults/regression TestResults/bench
python Framework/scripts/game.py build --target macos --output TestResults/player
```

- doctor 检查工具、锁定的 Editor、包和插件。换机后先递归克隆，再执行 `python Framework/scripts/game.py prepare`。run、test、verify 和 benchmark 接受 `--scenario`、`--commands`、`--seed`，默认为 Unity/Assets/StreamingAssets/game.scenario.json、click.commands.json 和 0。换规则后同步维护操作夹具。
- test 编译宿主、跑一局并执行 PlayMode。verify 还会重新播放完整 v2 回放，在操作边界保存、恢复并核对最终存档，最后比较 Unity 和 Runner 的全部检查点。无 Editor 的环境可以为 doctor、test、verify 或 upgrade 显式加 `--headless`，此时验证报告中 unity 为空。完整 verify 缺少回放测试或产物会失败。
- 每次选择新输出目录。summary.json 记录框架版本、输入文件摘要与结果。report 汇总这些目录，有失败就以非零状态退出。benchmark 一次预热后逐次启动 Runner，记录含进程启动的耗时并检查最终摘要稳定性。[Player 基线](desktop-baseline.md)单独测量实际帧耗时。
- build 使用 Unity CLI 生成普通 Player。macos 构建把 unity-build.provenance.json 保存在 Game.app 旁，避免破坏应用签名。可在输出目录运行 `codesign --verify --deep --strict Game.app`。macos 和 windows 支持单机及联机，linux 仅可选单机。物理项目须在与目标匹配的平台构建，目前覆盖 Apple Silicon、Windows x64 和 Linux x64 的原生桥。联机选项见[开服与双人连接](../templates/features/multiplayer/docs/multiplayer.md)。

## Mac 双客户端验收

在联机游戏根目录构建带验收驱动的 Player。下例使用默认端口 18082，开服后保留输出的清单路径。

```sh
unity run Unity --timeout 1200 --format json -- -executeMethod GameRooms.Editor.RoomMenuBuild.BuildMac -roomSmokeBuild
python Framework/scripts/game.py server start
python Framework/scripts/test_generated_room_clients.py Unity/Build/Mac/Game.app --batchmode --output TestResults/two-players
python Framework/scripts/game.py server stop <清单路径>
```

锁屏时两个窗口可能停在首帧，`--batchmode` 可让两个进程在后台运行完整 UI 操作和服务器回执检查。省略此参数可在解锁的 Mac 上查看窗口。普通发行版使用 build 构建，不包含验收驱动。

## 准备与源码所有权

新游戏拥有自己的规则、场景、入口和手写测试。`add` 增装所选功能，`prepare` 恢复声明依赖与可再生文件，包括必要的包名与程序集引用修复。它不改写物理加载器。配置发布失败时会撤回本次生成文件和新增空目录，修复原因后可重试。

升级旧物理工程时，在游戏根目录用**目标框架**脚本运行 `python3 /path/to/sdk/scripts/game.py upgrade REV --output TestResults/preview`。查验报告后，换用新输出目录并加 `--apply`。旧脚本没有新版迁移逻辑。仅启用物理的游戏会按已知模板摘要迁移 `Runner/GamePhysicsLoader.cs` 和 `Runner/AiNative.Physics.targets`，保留定制内容。预演在副本中执行，原工程保持不变。见[跨版本验证](architecture-batch-07.md#旧池与工程迁移)。

当前模板的 `ScoreScreen` 和 `ChallengeScreen` 显式调用 [GameApplication.Open](../templates/singleplayer/Unity/Assets/Game/GameApplication.cs)。`Game.Play` 只在增装后引用对应的 `Game.Rooms` 或 `Game.PlayerSave`。可选装配文件补入同一个 `GameApplication`，按存档、联机顺序注册。未安装联机时直接进入本地局。安装后由持久房间入口接收场景视图，复用一个菜单。双客户端验收代码位于独立的 `Game.Rooms.Acceptance`，仅面向显式启用 `ROOM_UI_SMOKE` 的 macOS 测试构建。

Unity 的 `Assets/Game/Rules` 保存规则、命令、观察和规则状态。`Assets/Game/Hosting` 保存模块、协议编解码及运行时创建和恢复。Runner 和 Server 都引用 `Hosting/Game.Hosting.csproj`，再引用 `Rules/Game.Rules.csproj`。两个工程分别链接 Unity 中的同一份源码。规则程序集限制预编译引用，安装物理时只为其增加 `AiNative.Physics`，具体 Jolt 工厂由 Hosting 注入。升级未分层的旧计分游戏时，已启用的物理会在规则层保留 Jolt 引用，兼容原有写法。配置生成代码归 Unity 和 Server 的使用方。框架交付前允许调整源码接口，现有玩家数据和精确快照仍按各自契约验证。

### 插件验证

三个部署入口共用[部署检查](../scripts/unity_plugins.py)。安装前扫描工程的 `Assets`，核实受管插件位置、CLR 程序集名称、显式导入限制和已登记文件摘要。未知插件原样保留并报告。冲突时先核对路径和文件内容，移走重复或定制副本，再执行准备命令。脚本不会自动删除旧 Editor 目录里的插件。若已有受管文件被意外改写，确认备份后移走该文件，`prepare` 会补齐缺失项。

独立游戏的 `artifacts/unity-plugins.json` 记录相对路径、程序集身份、SHA-256 和可选原生桥信息。两款示例的清单位于各自 Unity 工程的 `artifacts` 下。`doctor --headless` 复核独立工程的已部署文件。完整 `verify` 将证据写入报告，`build` 还检查指定目标。元数据探针只读取程序集清单，使用仓库要求的 .NET 10。默认导入设置取决于 Unity 路径约定，实际目标能否运行仍须分别构建验证。

## 预演升级与迁移

关闭 Editor、停止本地服务，提交游戏当前改动。先确认目标提交可信，预演将在临时克隆中执行它的构建和验证代码。下例中的 REV 替换成已获取的框架提交或标签。

```sh
git -C Framework fetch origin
python Framework/scripts/game.py upgrade REV --output TestResults/preview
python Framework/scripts/game.py upgrade REV --output TestResults/upgrade --apply
git status --short
```

**尚未拆分 Game.Hosting 或仍使用静态入口的项目，需用新版框架脚本发起升级。** 第 04 批脚本没有拆分迁移逻辑，更早的脚本可能把新入口误判为定制文件。若游戏尚无 `Hosting/Game.Hosting.csproj`，仍用 `GameSessionView.Opening`、`GameApplication.Configure`，或尚无 upgrade 子命令，在游戏根目录改用新版框架检出的绝对路径运行 `python /path/to/sdk/scripts/game.py upgrade REV --output TestResults/preview`，应用时同样加 `--apply` 并换输出目录。这个入口要求原版已提供 prepare。升级会迁移可识别的入口、视图和程序集引用。计分模块按原字节移动并保留元数据，标准挑战模板按摘要拆分。定制挑战或项目引用发生冲突时停止，先人工拆分再预演。核对 `upgrade.json` 和场景行为后再应用。遇到定制代码先核对差异，确保视图显式调用 `GameApplication.Open(this)`，存档和联机程序集不反向依赖 `Game.Play`。更早版本没有自动升级保证。保留原项目，在独立副本对照[当前模板](../templates/singleplayer/README.md)逐项迁移规则、工程配置与资源。缺少回放测试的标准目录会补入 ReplayPlayTests.cs 和元数据，合并测试程序集引用。自定义测试目录需要手动适配。若缺少该测试而程序集使用 GUID 引用，工具会中止，须先手动接入测试和所需引用。

预演先用原版执行默认夹具，再切换目标版本执行 verify。upgrade.json 列出修改范围、接受数、拒绝数和最终观察。这三项不一致会阻止自动应用。检查只覆盖该夹具，跨版本存档仍受 [v2 契约](framework-v2.md)约束。应用前会再次检查工作区和提交，更新子模块、原版 SDK 配置及依赖，已定制的 global.json 会原样保留，准备失败会回滚文件和子模块。检查差异后自行提交。自定义玩法和场景不会被新模板覆盖。

## 验收范围

2026-12-13 在 Apple Silicon Mac、Unity 6000.3.23f1 的开发检出上逐个生成四种联机项目。四次 verify 各有 2 项 PlayMode 测试，按表格顺序分别比较 3、11、56、45 个检查点。四种模板分别运行 macOS 双客户端，交换房主各完成两轮建房、输入及退房，四个服务均正常停止。物理模板另构建了普通 macOS Player。Windows 图形执行机待配置。
