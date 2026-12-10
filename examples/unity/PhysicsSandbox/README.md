# PhysicsSandbox

桌面主菜单提供单机物理沙盒和 2–4 人联机球赛。手机主菜单直接提供联机入口。Editor 入口是 `Assets/Scenes/PhysicsSandbox.unity`，使用 Unity 6000.3.23f1、URP 17.3.0。

## 运行

在仓库根目录执行。Mac 使用 Apple Silicon、Xcode、CMake、Ninja、.NET 10 和 Unity 的 Mac IL2CPP 模块。构建脚本使用仓库锁定的 Jolt 源码。

```powershell
python scripts/build_native.py
python scripts/unity_physics.py prepare
unity run examples/unity/PhysicsSandbox -- -executeMethod AiNative.Examples.PhysicsPlay.Editor.SandboxContent.BuildContent
```

打开入口场景并按 Play。选择单机后，可以生成球或方块、按编号推动或删除物体，也可以暂停、存读档、重开或回菜单。在自由沙盒里可以点场上的球或箱子，把编号填入「物体编号」。点空地或墙会保留原选择。「随机推一下」沿地面随机推当前目标一次，力度与「向右推」相同。「自动随机推」开启时立即推一次，之后每隔 0.2～0.8 秒重新选方向，点「停止自动推」即可关闭。换目标后，下一推作用在新编号上。暂停期间停推，恢复后重新计时。删除目标、重开或离房会关闭自动推。初始球是 2 号，新生成的第一个物体是 8 号。自由沙盒里有四面固定墙，球和箱子都能碰到。四面墙在地面上用细线标出碰撞边界，贴墙的球和箱子可以直接点选。操作面板在左侧，摄像机按右侧可用空间自动取景，调整窗口大小后仍能看见场地四角。新场地从新局开始，单机旧场地的存档只能用对应场地版本读取。修改 HUD 或刚体预制体后可在 Editor 选择 **PhysicsSandbox / Build and deploy presentation content** 重新构建。

## 联机球赛

从仓库根目录启动服务器。命令会打印本次运行的 manifest 路径，停服时会用到它。

```sh
python3 scripts/server/start_local.py --game physics-sandbox --run-id sandbox-manual
```

1. 客户端选择「联机游戏」，填网关地址并连接。同一台电脑上的客户端可用 `127.0.0.1`，默认端口为 `19082` 或 `19083`。默认服务仅监听本机。Android 真机通过 USB 测试时可执行 `adb reverse tcp:19082 tcp:19082`，在手机上填 `127.0.0.1` 和 `19082`。使用 Wi-Fi 时需预先部署手机可访问的网关。
2. 房主点「创建房间」并复制房间码。其他玩家粘贴完整房间码，点「加入房间」。两到四人都已就绪后，房主点「开始球赛」。开局后锁定席位。
3. 拖动左下角摇杆或按 WASD，给自己颜色的小球施力。摇杆越远，力越大。松手后球继续靠惯性滚动。点击右下角「跳跃」或按一次空格，小球会向上弹起。每个玩家单独冷却 5 秒，按钮显示剩余时间。球场使用 52° 斜视，四个洞都是 3×3 的地面缺口，球落入洞口下方会扣一点生命，剩余生命显示在顶端。还有生命会回到安全出生点，生命耗尽后可继续观战。
4. 每 5 秒掉一批灰色中立球或箱子，随机 1～12 个，总计最多 60 个。空位不足时只补到上限。中立物落洞后销毁。剩余一位玩家时，等决定胜负的物理步移出服务端回算窗口，再显示冠军。最后的玩家同一步出局会显示平局。
5. 对局中掉线会松开自己的摇杆，其他玩家继续比赛。30 秒内重新连接可回到原席位，超时则淘汰。主动确认离场也会淘汰。大厅可分别设置 0–500 ms 的模拟上行和下行延迟。对局中点右上角「网络延迟」可随时调整这两个值，设置只影响当前客户端。支持本地 Jolt 的客户端可在比赛中切换本地预测。

6. 一个人测试双人局时，在 B 窗口点「随机操作」，再切回 A 手动玩。B 会在后台换方向并偶尔跳跃。点「停止随机」可接回手动控制。离开对局或被淘汰会自动停用。
7. 顶部的「客户端帧」是本机小球当前显示的物理步。有本地预测时取预测步，其他时候取快照插值的物理步。「服务端帧（已收）」是这台客户端最近收到的服务器快照帧号。两者都以每秒 60 步计。「帧差」用客户端帧减去已收服务端帧。例如 `+2` 表示本机领先已收快照 2 帧，`-2` 表示落后 2 帧，`0` 表示两者相同。调高下行延迟后，服务器的最新进度会更晚显示。

8. 「输入目标帧」是现在操作时，命令会指定的服务端物理步。空闲时也会更新，查看数字不会发送操作。「输入帧差」用输入目标帧减去已收服务端帧。例如目标 431、已收 429 时显示 `+2`。观战、比赛结束或暂时无法提交输入时，两项都显示 `—`。

Windows 开启本地预测时，自己的球持续按 60 Hz 的固定物理步向前模拟。网络延迟升高时，客户端临时缩短两次物理调用之间的等待，逐渐取得输入领先量。比如本机已算完 474、下一步预约在 475，跳跃在 475 生效。服务器快照与同一步预测吻合时，继续向前算。自己碰到的球和箱子切到预测，分离后放慢这个物体的显示速度，让快照画面逐渐追上它。Android 本阶段沿用快照播放。

在场景组件 `SandboxFrontend` 的 Inspector 中，`Input Slack Steps` 默认留 2 步余量；`Network Playback Delay` 默认 0.10 秒；`Minimum Separation Playback Speed` 默认 0.5，表示分离期间最慢以半速播放。分离时领先 8 步约用 0.4 秒接回网络，领先 4 步约用 0.2 秒。过渡中重碰会从当前画面平滑接回预测。

服务器每秒推进 60 个物理步，默认允许回看 400 毫秒。修改 `pushRewindMilliseconds` 或 `drops` 后，新建房间使用新的设置。[房间配置](../../server/PhysicsSandbox/room.json)

```sh
python3 scripts/server/stop_local.py artifacts/server/sandbox-manual/manifest.json
```

每次启动使用新的 run-id。双人自由沙盒可以在上述开服命令末尾加上 `--free-play`，用于复测两人共同点选同一物体、手动生成、推球、暂停和重开的旧场景。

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

要测本地预测性能，用 `--arena-benchmark` 替换 `--arena`。四个客户端在同一局中各跳 20 次，分别记录直连、上行 60 ms / 下行 80 ms、下行 350 ms 带抖动时的画面和预测耗时。用同一份服务端和驱动顺序跑两个版本，再汇总原始样本。每次运行都要使用新的运行名。

```powershell
python scripts/server/verify_physics_clients.py --arena-benchmark --built-player C:/build/before/PhysicsSandbox.exe --run-id arena-before
python scripts/server/verify_physics_clients.py --arena-benchmark --built-player C:/build/after/PhysicsSandbox.exe --run-id arena-after
python scripts/server/compare_arena_prediction.py TestResults/server/arena-before TestResults/server/arena-after --output TestResults/arena-comparison.json
```

[Windows 四客户端起跳实测与原始样本](../../../docs/evidence/windows-clients/20261209-target-prediction/README.md)

## Windows 双客户端验证

在装有 Unity 6000.3.23f1、Windows IL2CPP 模块和 C++ 构建工具的 Windows x64 机器上，从仓库根目录运行以下命令。测试会构建一个 Direct3D 11 客户端，先跑单机存读档，再用两个独立窗口运行联机、断线重连和模拟延迟下的推球检查。

```powershell
python scripts/build_native.py
python scripts/server/verify_physics_clients.py --prediction --run-id sandbox-win-01
```

结果在 `TestResults/server/sandbox-win-01/`，构建目录见其中的 `workspace.txt`。复测同一个程序时可加 `--built-player <PhysicsSandbox.exe 的完整路径>` 并指定新的 run-id。

2026-12-07 的 Windows 实测用了同一个 IL2CPP 程序跑两轮。两次都在模拟 350 ms 下行时连推四次，并在暂停、换网关重连和双方自动推球后核对两端状态。[被测文件和两轮结果](../../../docs/evidence/windows-clients/20261207/summary.json) · [首次随机推球的逐帧位置](../../../docs/evidence/windows-clients/20261207/downlink-click.csv) · [首次连续推球的逐帧位置](../../../docs/evidence/windows-clients/20261207/rapid-push.csv)

## Mac 打包和双客户端测试

准备好原生库后，以下命令会在独立工程打包、测一局单机，并启动服务器和两个真实 Mac 客户端。客户端会测试两人操作同一物体、房主权限、运行中及暂停时重连、重开、离房和第二局。结束后测试服务器自动关闭。

```sh
python3 scripts/server/verify_physics_clients.py --run-id sandbox-mac-01
open TestResults/server/sandbox-mac-01/workspace/player/PhysicsSandbox.app
open -n TestResults/server/sandbox-mac-01/workspace/player/PhysicsSandbox.app
```

手动试玩时先按上节开服。已有应用可用 `--built-player /路径/PhysicsSandbox.app` 复测。每轮的应用指纹、双方暂停和恢复时的物体状态摘要、日志及截图写在 `TestResults/server/<run-id>/`。

## 资源与生命周期

`Assets/Presentation/ResourceGroups.asset` 收集主菜单、联机窗口、单机 HUD、Box 和 Sphere。两个刚体预制体共用 `Assets/Rendering/Body.mat`。SandboxDisplay 根据 Jolt 观察结果设置位置、缩放和每个实例的颜色。HUD 由 UnityCore UI 打开，Presenter 负责命令绑定。

SandboxApplication 在场景连接时创建资源作用域，加载两种预制体，进入单机后创建本地 Jolt 世界。联机客户端接收每秒 20 次的权威快照，在两帧之间插值。启用本地预测时，按摇杆状态逐步预测本机小球和受其碰撞影响的物体。房间服务器每秒推进 60 个物理步。场景停用时同步撤销按钮绑定和释放物理世界，随后清理窗口及资源作用域。重进须等待前一次清理结束。重开或读档可复用已加载的预制体，准备新世界期间保留当前对局。

## 验证

`python scripts/unity_physics.py verify --output TestResults/physics-new` 创建独立工程副本，构建并部署内容，运行双 Domain Reload、HUD 点击、资源释放、暂停、读档、续跑与 CLI 逐 Tick 对照。输出目录必须是新目录，隔离工程位置记录在 `workspace.txt`。Player 构建使用同一内容与裁剪保留信息。

[Mac 单机与双客户端验收](../../../docs/acceptance-index.md#physicssandbox-统一菜单与-macos-双人沙盒) · [单机 Windows Player 自动与人工验收](../../../docs/phase-4-delivery.md) · [PhysicsSandbox 实施与验收](../../../docs/phase-3-physics-sandbox-unity-plan.md) · [资源增强与 URP 示例](../../../docs/assets-enhancement-urp.md)
