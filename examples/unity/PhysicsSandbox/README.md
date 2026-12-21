# PhysicsSandbox

桌面主菜单提供单机四人球赛和 2–4 人联机球赛。手机主菜单直接提供联机入口。Editor 入口是 `Assets/Scenes/PhysicsSandbox.unity`，使用 Unity 6000.3.31f1、URP 17.3.0。

## 运行

在仓库根目录执行。Mac 使用 Apple Silicon、Xcode、CMake、Ninja、.NET 10 和 Unity 的 Mac IL2CPP 模块。构建脚本使用仓库锁定的 Jolt 源码。

```powershell
python scripts/build_native.py
python scripts/unity_physics.py prepare
unity run examples/unity/PhysicsSandbox -- -executeMethod AiNative.Examples.PhysicsPlay.Editor.SandboxContent.BuildContent
```

打开入口场景并按 Play，选择「单机游戏」。你控制 1P，另外三球由电脑控制。拖摇杆或按 WASD 移动，点「跳跃」或按空格起跳。每球初始有 5 点生命，掉洞扣 1 点，有剩余生命时回到安全出生点。最后一球存活即胜。退出后再次进入会从新的一局开始。桌面单机直接运行本地 Jolt，整局可以离线玩。单机从打包的 `physics.scenario.json` 读取掉落规则和物理线程数，固定使用四个席位。

单机和联机共用[输入配置](../../../docs/input.md#球赛接入)。手柄默认用左摇杆移动、南侧按键跳跃。选中可提交的 UI 控件时，该键优先确认。修改默认绑定后重跑 `prepare`，再进入 Play。

修改界面或刚体预制体后，在 Editor 选择 **PhysicsSandbox / Build and deploy presentation content** 重新构建。

## 跳跃与存档

跳跃按输入实际生效的步数判定。本地使用下一步，联机使用预留的目标步。第 1 步跳跃后最早可在第 301 步再次跳跃。电脑只在决策步做选择，冷却结束不强制起跳。按钮状态随预测和新快照更新。

本地 `SaveMatchAsync` 遇到未消费跳跃、待执行命令或积压整步会返回 `Busy`。Editor 试调中不能写入普通进度，结束记录仍保留实验标记。需要保存时，先在试调中恢复原正式检查点并结束记录，或重新正式开局。恢复前要先处理待采样的跳跃。`AINATIVE_ACCEPTANCE` 使用单独的 `physics-sandbox-acceptance` 档案目录和 `PhysicsSandbox.Acceptance` 偏好。详见[球赛存档](../../../docs/save.md#09-球赛与挑战模板)。

## 单机球赛存档

启动时若档案暂被占用，主菜单会显示「重试打开档案」。释放占用后点击即可恢复原档，不必退出游戏。已在本地比赛中也可点「重试」后保存。重试仅读取已有档案，不创建空档代替原进度。

单机 HUD 的「保存」保留手动档。离开球赛时点「确认」，本地进度发生变化后会先自动保存，再释放世界并回到菜单。「继续游戏」读取最近成功记录的位置，「读取手动档」选择手动点。只有本地对局可操作这些按钮。联机大厅和联机比赛沿用服务器进度。

精确恢复要求配置、玩法代码、运行环境和 Jolt 构建一致。运行中每局缓存一次构建指纹，文件长度或写入时间变化时停止使用该指纹。恢复会重新计算并校验。无法精确恢复时，可以明确选择「按原种子重新开球」，确认后从开场开始，原比赛进度不会恢复。

设备跳跃缓冲、已提交未执行的命令和整步积压均会延后自动请求。存档不会借暂停时间补步。比赛已决出结果时，不再执行积压的整步，允许直接保存和恢复终局。手动保存等待安全帧时，离开按钮会暂时禁用，避免离开请求覆盖手动请求。写入失败后，重试和正常离开都优先写回原存档点。离开暂时无法完成时，可取消、重试或在结果明确后放弃该点的未保存进度。手动存档和轮换自动存档各自独立。

下方验证命令会运行 SandboxMenuTests.RealMenuSavesContinuesAndRestartsFromKickoff 和 ArenaReplayTests.ArenaCaptureTimingAndStrictRestoreReleaseWorlds。在日志搜索 `ARENA_SAVE_TIMING` 或查看验收目录的 `arena-save.json`。计时使用实际球赛状态，先记录含构建指纹的首次采集，再预热 10 次并采样 40 次，另记一次严格恢复的耗时、快照大小及双世界共存时的托管内存。该采集时间不含磁盘提交。专用 Player 的单机冒烟另记录实际手动采集和从菜单恢复的耗时。

## 联机球赛

从仓库根目录启动服务器。命令会打印本次运行的 manifest 路径，停服时会用到它。

```sh
python3 scripts/server/start_local.py --game physics-sandbox --run-id sandbox-manual
```

1. 客户端选择「联机游戏」，填网关地址并连接。同一台电脑上的客户端可用 `127.0.0.1`，默认端口为 `19082` 或 `19083`。默认服务仅监听本机。Android 真机通过 USB 测试时可执行 `adb reverse tcp:19082 tcp:19082`，在手机上填 `127.0.0.1` 和 `19082`。使用 Wi-Fi 时需预先部署手机可访问的网关。
2. 房主点「创建房间」并复制房间码。其他玩家粘贴完整房间码，点「加入房间」。两到四人都已就绪后，房主点「开始球赛」。开局后锁定席位。
3. 拖动左下角摇杆或按 WASD，给自己颜色的小球施力。摇杆越远，力越大。松手后球继续靠惯性滚动。点击右下角「跳跃」或按一次空格，小球会向上弹起。每个玩家单独冷却 5 秒，按钮显示剩余时间。球场使用 52° 斜视，四个洞都是 3×3 的地面缺口，球落入洞口下方会扣一点生命，剩余生命显示在顶端。还有生命会回到安全出生点，生命耗尽后可继续观战。
4. 每 5 秒掉一批灰色中立球或箱子，随机 1～12 个，总计最多 60 个。空位不足时只补到上限。中立物落洞后销毁。剩余一位玩家时，等决定胜负的物理步移出服务端回算窗口，再显示冠军。最后的玩家同一步出局会显示平局。
5. 对局中掉线会松开自己的摇杆，其他玩家继续比赛。30 秒内重新连接可回到原席位，超时则淘汰。主动确认离场也会淘汰。大厅和比赛右上角的「网络延迟」可以调整本机的上行、下行和延迟波动。上行和下行的基础延迟各为 0～500 ms。波动默认关闭，每格 10 ms，最大 ±100 ms。例如上行 60、下行 80、波动 ±20 ms 时，每条新发消息随机等 40～80 ms，每条新收消息随机等 60～100 ms。抽到负数按 0 处理。同方向的消息依次交付，后面的消息有时还要等队首。支持本地 Jolt 的客户端可在比赛中切换本地预测。

6. 一个人测试双人局时，在 B 窗口点「随机操作」，再切回 A 手动玩。B 会在后台换方向并偶尔跳跃。点「停止随机」可接回手动控制。离开对局或被淘汰会自动停用。
7. 顶部的「客户端帧」是本机小球当前显示的物理步。有本地预测时取预测步，其他时候取快照插值的物理步。「服务端帧（已收）」是这台客户端最近收到的服务器快照帧号。两者都以每秒 60 步计。「帧差」用客户端帧减去已收服务端帧。例如 `+2` 表示本机领先已收快照 2 帧，`-2` 表示落后 2 帧，`0` 表示两者相同。调高下行延迟后，服务器的最新进度会更晚显示。

8. 「输入目标帧」是现在操作时，命令会指定的服务端物理步。空闲时也会更新，查看数字不会发送操作。「输入帧差」用输入目标帧减去已收服务端帧。例如目标 431、已收 429 时显示 `+2`。观战、比赛结束或暂时无法提交输入时，两项都显示 `—`。

9. 比赛顶部的「我的往返延迟」显示本客户端发出探测、到网关回复回到本机所用的时间，包括模拟上行和下行。首次等待回复时显示「测量中」。收到回复约 2 秒后再测，5 秒未收到回复显示「超时」并重试，收到有效回复后恢复显示毫秒数。

Windows 开启本地预测时，自己的球持续按 60 Hz 的固定物理步向前模拟。网络延迟升高时，客户端临时缩短两次物理调用之间的等待，逐渐取得输入领先量。比如本机已算完 474、下一步预约在 475，跳跃在 475 生效。服务器快照与同一步预测吻合时，继续向前算。对手球快要撞上时提前切到预测。联机版本 3 的玩家球在单步位移超过半径的 10% 时使用 LinearCast，允许穿入系数为半径的 1%。服务端和预测使用同一份物理配置，球与箱子等中立物仍使用离散碰撞。两球实际碰撞后短暂分开，仍沿预测轨迹播放，球面间距超过 8 厘米且不再接近，连续 8 个物理步后才开始放慢播放、交回网络位置。中立球和箱子随实际接触链切换。Android 本阶段沿用快照播放。

在场景组件 `SandboxFrontend` 的 Inspector 中，`Input Slack Steps` 默认留 2 步余量；`Network Playback Delay` 默认 0.10 秒；`Minimum Separation Playback Speed` 默认 0.5，表示分离期间最慢以半速播放。分离时领先 8 步约用 0.4 秒接回网络，领先 4 步约用 0.2 秒。再次接近时从 B 当时显示的步号和播放速度接入，按剩余帧差决定追赶时长，最高 1.5 倍。当预计相撞时间进入追赶所需的时间范围时，就开始提前追帧。中途拐开会从当前速度平滑接回网络。物理接触发生时仍按 1.5 倍上限播放。

服务器每秒推进 60 个物理步，默认允许回看 400 毫秒。修改 `pushRewindMilliseconds` 或 `drops` 后，新建房间使用新的设置。[房间配置](../../server/PhysicsSandbox/room.json)

```sh
python3 scripts/server/stop_local.py artifacts/server/sandbox-manual/manifest.json
```

每次启动使用新的 run-id。

## Android 球赛

在已安装 Android 构建模块、SDK 和 NDK 的 Unity 环境执行下方命令。脚本复制一个临时工程，在副本内生成 Android 资源和联机 APK。USB 调试时可使用上方的端口转发。客户端从 APK 读取场景资源，通过服务器快照显示物理世界。

```powershell
python scripts/unity_physics.py android --output TestResults/arena-apk
```

## Windows 四客户端球赛验证

```powershell
python scripts/build_native.py
python scripts/server/verify_physics_clients.py --arena --run-id arena-win-01
```

要测本地预测性能，用 `--arena-benchmark` 替换 `--arena`。四个客户端在同一局中各跳 20 次，分别记录直连、上行 60 ms / 下行 80 ms、下行 350 ms 带抖动时的画面和预测耗时。用同一份服务端和驱动顺序跑两个版本，再汇总原始样本。每次运行都要使用新的运行名。汇总脚本也可以只传一份记录，查看单次预测耗时的 P95、P99 和单帧最大重算步数。普通开局的额外跳跃检查球心超过 1 米。满场压测结束后的额外跳跃可能受中立物碰撞限制，因此检查权威冷却更新并且球心比点击前上升超过 1 厘米。

```powershell
python scripts/server/verify_physics_clients.py --arena-benchmark --built-player C:/build/before/PhysicsSandbox.exe --run-id arena-before
python scripts/server/verify_physics_clients.py --arena-benchmark --built-player C:/build/after/PhysicsSandbox.exe --run-id arena-after
python scripts/server/compare_arena_prediction.py TestResults/server/arena-after --output TestResults/arena-summary.json
python scripts/server/compare_arena_prediction.py TestResults/server/arena-before TestResults/server/arena-after --output TestResults/arena-comparison.json
```

[Windows 四客户端起跳实测与原始样本](../../../docs/evidence/windows-clients/20261209-target-prediction/README.md)

## Windows 双客户端碰撞复验

先按「联机球赛」一节启动服务器，再用同版本的 Windows Player 跑下面四局。每局 A 操作、B 保持空闲。两个客户端使用相同的延迟设置。脚本检查两端连续画面的网络播放帧和 B 球显示帧，并将 A 画面中的 B 球位移与对应显示时间的服务器运动方向核对。持续推球还会检查墙边停稳后的单帧位移（默认上限 10.1 毫米，包含物理微动）和最终位置误差（0.1 毫米）。每次使用新的输出目录。

```powershell
python scripts/server/verify_arena_contact.py TestResults/arena-contact-push --player C:/build/PhysicsSandbox.exe --scenario push
python scripts/server/verify_arena_contact.py TestResults/arena-contact-reverse --player C:/build/PhysicsSandbox.exe --scenario reverse
python scripts/server/verify_arena_contact.py TestResults/arena-delayed-push --player C:/build/PhysicsSandbox.exe --scenario push --uplink-ms 60 --downlink-ms 80
python scripts/server/verify_arena_contact.py TestResults/arena-delayed-reverse --player C:/build/PhysicsSandbox.exe --scenario reverse --uplink-ms 60 --downlink-ms 80
```

### 画面接触与物理接触的对照

用同一套双客户端驱动分别跑旧版和新版 Windows Player。A、B 都走游戏摇杆。迎面撞时两人相向，从后追时 B 慢速往前，贴墙时 B 向墙施力、A 推两次。命令测量渲染后的两球表面距离和本机 Jolt 的直接接触。两个客户端各自记录结果，可省略 `--player` 重算已保存的 CSV。

```powershell
python scripts/server/verify_arena_contact_timing.py TestResults/contact-head-on --player C:/build/PhysicsSandbox.exe --scenario head-on
python scripts/server/verify_arena_contact_timing.py TestResults/contact-chase --player C:/build/PhysicsSandbox.exe --scenario chase
python scripts/server/verify_arena_contact_timing.py TestResults/contact-wall --player C:/build/PhysicsSandbox.exe --scenario wall
```

模拟延迟时换新的输出目录，并加 `--uplink-ms 60 --downlink-ms 80`。本次两个版本的操作、计算口径和轨迹见 [Windows 接触时序对照](../../../docs/evidence/windows-clients/20261210-anticipated-contact/README.md)。

### 分开后再追上移动中的球

两端先迎面接触，随后 B 用摇杆保持约 2 米/秒，A 先退开再从后方追上。以下命令分别运行直连和模拟延迟，每局记录 A 看 B 的画面速度、两端各自的画面接触和物理接触帧号。对照旧版使用同一套输入和测量代码，省略新版的速度上限断言。省略 `--player` 可复算已有的 CSV。

```powershell
python scripts/server/verify_arena_contact_timing.py TestResults/rechase-local --scenario rechase --player C:/build/PhysicsSandbox.exe --max-playback-rate 1.5
python scripts/server/verify_arena_contact_timing.py TestResults/rechase-delay --scenario rechase --player C:/build/PhysicsSandbox.exe --uplink-ms 60 --downlink-ms 80 --max-playback-rate 1.5
```

[Windows 双客户端速度与接触帧差对照](../../../docs/evidence/windows-clients/20261211-rechase/README.md)

### 高速迎面撞和临撞前拐开

下面的验收服务器使用固定种子。启动后分别运行两条测量命令，两台客户端都施加指定的上下行延迟。迎面撞记录两端第一次画面接触、Jolt 接触、球面间隙和穿入深度。拐开时另测 A 画面中 B 的速度和逆向位移。省略 `--player` 可从归档复算。局目录中带有 `authority-poses.csv` 时，命令还会给出服务端按步计算的最小净间隙和最大穿入。

```powershell
python scripts/server/start_local.py --game physics-sandbox --arena-benchmark --run-id approach-manual
python scripts/server/verify_arena_contact_timing.py TestResults/approach-head-on --scenario head-on --player C:/build/PhysicsSandbox.exe --uplink-ms 60 --downlink-ms 80 --max-playback-rate 1.5
python scripts/server/verify_arena_contact_timing.py TestResults/approach-swerve --scenario swerve --player C:/build/PhysicsSandbox.exe --uplink-ms 60 --downlink-ms 80 --max-playback-rate 1.5
python scripts/server/stop_local.py artifacts/server/approach-manual/manifest.json
```

[提前追帧的双端对照](../../../docs/evidence/windows-clients/20261211-adaptive-approach/README.md) · [玩家球连续碰撞的双端对照与权威轨迹](../../../docs/evidence/windows-clients/20261211-player-linear-cast/README.md)

## 资源与生命周期

桌面准备脚本在复制插件前检查 ABI 5、平台、固定依赖版本与文件哈希。如提示原生桥不兼容，先运行 `python scripts/build_native.py`，再重新准备工程。电脑每隔 12 个模拟步读取上一步球位并提交输入，单机在胜负确定的步号停止。帧率变化不会改变同一步的电脑决策。

启动时先初始化 Core，再加载球体和页面。只有进入 `Ready` 才能开局。初始化或菜单加载失败后会清理本轮场景资源，显示错误和 `Retry` 按钮。修复资源后可原地重试。加载中退出会取消旧场景的请求，旧请求不能发布新菜单。

`Assets/Presentation/ResourceGroups.asset` 收集主菜单、房间和球赛界面，以及 Box 和 Sphere 两种刚体预制体。两个刚体预制体共用 `Assets/Rendering/Body.mat`。SandboxDisplay 根据 Jolt 观察结果设置位置、缩放和每个实例的颜色。HUD 由 UnityCore UI 打开，Presenter 负责命令绑定。

SandboxApplication 在场景连接时创建资源作用域，加载两种预制体，进入单机后创建本地 Jolt 世界。联机客户端接收每秒 20 次的权威快照，在两帧之间插值。启用本地预测时，按摇杆状态逐步预测本机小球和受其碰撞影响的物体。房间服务器每秒推进 60 个物理步。场景停用时同步撤销按钮绑定和释放物理世界，随后清理窗口及资源作用域。重进须等待前一次清理结束。

## 验证

两个示例的自动开局、命令行驱动和性能采样只在 Editor 或设置 `AINATIVE_ACCEPTANCE` 的验收构建中编译。桌面验收脚本通过 `extraScriptingDefines` 仅为当次构建传入标记。普通 Player 保持默认编译设置。

从仓库根目录执行。先按「运行」构建 Jolt，并运行 `dotnet build`。每次验收使用新的输出目录。

| 要验证的内容 | 命令 |
| --- | --- |
| 球赛场景、存档续跑、回放和物理快照 | `python scripts/verify_v2.py --output TestResults/arena-cli` |
| Windows x64 或 macOS ARM64 Unity Editor 双 Domain Reload、退出 Play、均匀推进与补步、从第 90／91 步续跑，对照 CLI | `python scripts/unity_physics.py verify --output TestResults/arena-editor` |
| Windows 单机 Player 的菜单开局、电脑席位、跳跃、掉落、退出和重进 | `python scripts/verify_unity_players.py TestResults/arena-player --examples physics --backends Il2Cpp` |
| Windows x64 或 macOS ARM64 单机冒烟及四个独立客户端的建房、开赛、同步和重连 | `python scripts/server/verify_physics_clients.py --arena --run-id arena-four` |

命令行示例使用 `physics-sandbox` 的游戏版本 3。一次 `Input` 包含席位、两个整数摇杆分量和本步是否跳跃。例如 `{"type":"Input","seat":0,"stickX":100,"stickZ":0,"jump":true}` 让 1P 向右施力并尝试跳跃。球赛存档保存玩家、随机掉落、待增删的物体及 Jolt 状态。跨平台验收分别在 Windows 和 Linux 运行 CLI，再比较两边的产物。[运行、保存与回放命令](../../../README.md#运行) · [球赛输入文件](../../data/physics.commands.json) · [跨平台工作流](../../../.github/workflows/build.yml)

2026-11 至 2026-12-09 的自由沙盒验收按日期保留在历史索引。2026-12-09 和 12-10 的 Windows 球赛报告记录各自被测版本。[分版本验收记录](../../../docs/acceptance-index.md)
