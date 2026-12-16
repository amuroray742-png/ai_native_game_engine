# 创建、验收和升级独立游戏

计分模板可以显式启用[配置构建、分组加载与临时试算](configuration.md)。

使用 Git、Python 3.9+ 和 [global.json](../global.json) 指定的 .NET SDK。完整验收需要 Unity CLI、Unity 6000.3.23f1 和对应的桌面构建模块。Jolt 首次编译需要 CMake、Ninja 和 C++ 工具链，联机服务需要 OpenSSL。生成器从框架当前 Git 提交创建独立仓库，使用子模块锁定该提交。请先提交框架修改。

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

## 预演升级与迁移

关闭 Editor、停止本地服务，提交游戏当前改动。先确认目标提交可信，预演将在临时克隆中执行它的构建和验证代码。下例中的 REV 替换成已获取的框架提交或标签。

```sh
git -C Framework fetch origin
python Framework/scripts/game.py upgrade REV --output TestResults/preview
python Framework/scripts/game.py upgrade REV --output TestResults/upgrade --apply
git status --short
```

旧版项目若尚无 upgrade 子命令，可在游戏根目录改用新版框架检出的绝对路径运行 `python /path/to/sdk/scripts/game.py upgrade REV --output TestResults/preview`，应用时同样加 `--apply` 并换输出目录。这个入口要求原版已提供 prepare。更早版本先按[旧版迁移说明](../templates/singleplayer/README.md)更新。缺少回放测试的标准目录会补入 ReplayPlayTests.cs 和元数据，合并测试程序集引用。自定义测试目录需要手动适配。

预演先用原版执行默认夹具，再切换目标版本执行 verify。upgrade.json 列出修改范围、接受数、拒绝数和最终观察。这三项不一致会阻止自动应用。检查只覆盖该夹具，跨版本存档仍受 [v2 契约](framework-v2.md)约束。应用前会再次检查工作区和提交，更新子模块、原版 SDK 配置及依赖，已定制的 global.json 会原样保留，准备失败会回滚文件和子模块。检查差异后自行提交。自定义玩法和场景不会被新模板覆盖。

## 验收范围

2026-12-13 在 Apple Silicon Mac、Unity 6000.3.23f1 的开发检出上逐个生成四种联机项目。四次 verify 各有 2 项 PlayMode 测试，按表格顺序分别比较 3、11、56、45 个检查点。四种模板分别运行 macOS 双客户端，交换房主各完成两轮建房、输入及退房，四个服务均正常停止。物理模板另构建了普通 macOS Player。Windows 图形执行机待配置。
