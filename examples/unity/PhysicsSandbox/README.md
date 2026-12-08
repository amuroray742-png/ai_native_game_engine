# PhysicsSandbox

启动后在中文主菜单选「单机游戏」或「联机游戏」。单机可以离线玩，联机支持两名玩家共同操作一个物理世界。Editor 入口是 `Assets/Scenes/PhysicsSandbox.unity`，使用 Unity 6000.3.23f1、URP 17.3.0。

## 运行

在仓库根目录执行。Mac 使用 Apple Silicon、Xcode、CMake、Ninja、.NET 10 和 Unity 的 Mac IL2CPP 模块。构建脚本使用仓库锁定的 Jolt 源码。

```powershell
python scripts/build_native.py
python scripts/unity_physics.py prepare
unity run examples/unity/PhysicsSandbox -- -executeMethod AiNative.Examples.PhysicsPlay.Editor.SandboxContent.BuildContent
```

打开入口场景并按 Play。选择单机后，可以生成球或方块、按编号推动或删除物体，也可以暂停、存读档、重开或回菜单。单机和联机都可以点场上的球或箱子，把编号填入「物体编号」。点空地或墙会保留原选择。「随机推一下」沿地面随机推当前目标一次，力度与「向右推」相同。「自动随机推」开启时立即推一次，之后每隔 0.2～0.8 秒重新选方向，点「停止自动推」即可关闭。换目标后，下一推作用在新编号上。暂停期间停推，恢复后重新计时。删除目标、重开或离房会关闭自动推。A、B 可各自选中 2 号球并开启自动推，切换窗口后两端仍会继续。初始球是 2 号，新生成的第一个物体是 8 号。单机和联机共用四面固定墙，球和箱子都能碰到。四面墙在地面上用细线标出碰撞边界，贴墙的球和箱子可以直接点选。操作面板在左侧，摄像机按右侧可用空间自动取景，调整窗口大小后仍能看见场地四角。新场地从新局开始，单机旧场地的存档只能用对应场地版本读取。修改 HUD 或刚体预制体后可在 Editor 选择 **PhysicsSandbox / Build and deploy presentation content** 重新构建。

## 双人联机

在仓库根目录启动本地服务器。记下命令打印的 manifest 路径，退出时用它停服。

对局中点「本地预测」可以切换本机的推球画面。开启时点击后立即看到球动，关闭时等服务器画面到达。两名玩家可以各自选择，推球始终附带点击时估算的物理步。

服务端的 `pushRewindMilliseconds` 默认 400 毫秒，可填 0 到 1000 的整数。填 200 最多回看 12 步，填 0 就关闭回算。保存配置后创建新房间即可生效。已经创建的房间沿用原值，包括同房点「重开」。要调高到超过原来的 24 步，请先更新双方客户端。[房间配置](../../server/PhysicsSandbox/room.json)

```sh
python3 scripts/server/start_local.py --game physics-sandbox --run-id sandbox-manual
```

1. 两个客户端都进「联机游戏」。服务器地址填 `127.0.0.1`，端口可分别填 `19082` 和 `19083`，各点一次「连接」。
2. A 点「创建房间」「复制房间码」。B 粘贴完整房间码，点「加入房间」。两人到齐后物体开始运动。
3. 两人都可以生成、推动和删除物体。房主可以暂停、继续或确认重开。重开会一起回到初始世界。
4. 任一方确认离开后，两人回到大厅，可以交换房主再开一局。短暂掉线会冻结世界，120 秒内用同一个客户端重连即可继续。大厅会保留连接，点「返回菜单」可切换到单机。

连接后，大厅底部和对局的「断开连接」按钮上方会显示本机到网关的上行估值，每次收到读数后约两秒再测一次。大厅和对局都能独立调节「模拟上行」和「模拟下行」。两条滑条的范围均为 0–500 ms，每格 10 ms，默认 0。两个客户端直连网关，把 A 的上行调到 350 ms、B 保持 0，等下一次探测就能看到 A 的上行读数接近 350 ms。只把 A 的下行调到 350 ms 时，A 约晚 350 ms 收到进房结果、对方的动作、暂停和服务器确认。A 开启本地预测时，手动或自动推物体都能立即看到反馈，B 仍按自己的设置收消息。调低滑条时，已经排队的收发消息会按原先顺序处理。若同时经过外部延迟代理，两段延迟会叠加。跨机器测试需要同步系统时钟。等待读数、探测超时或时间戳超出实测往返范围时显示「上行 --」。

```sh
python3 scripts/server/stop_local.py artifacts/server/sandbox-manual/manifest.json
```

每次启动使用新的 run-id。GridGame 默认使用原来的开服命令和端口。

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

SandboxApplication 在场景连接时创建资源作用域，加载两种预制体，进入单机后创建本地 Jolt 世界。联机只绘制服务器以每秒 20 次发来的物体姿态，两帧之间做插值。房间服务器每秒推进 60 个物理步。场景停用时同步撤销按钮绑定和释放物理世界，随后清理窗口及资源作用域。重进须等待前一次清理结束。重开或读档可复用已加载的预制体，准备新世界期间保留当前对局。

## 验证

`python scripts/unity_physics.py verify --output TestResults/physics-new` 创建独立工程副本，构建并部署内容，运行双 Domain Reload、HUD 点击、资源释放、暂停、读档、续跑与 CLI 逐 Tick 对照。输出目录必须是新目录，隔离工程位置记录在 `workspace.txt`。Player 构建使用同一内容与裁剪保留信息。

[Mac 单机与双客户端验收](../../../docs/acceptance-index.md#physicssandbox-统一菜单与-macos-双人沙盒) · [单机 Windows Player 自动与人工验收](../../../docs/phase-4-delivery.md) · [PhysicsSandbox 实施与验收](../../../docs/phase-3-physics-sandbox-unity-plan.md) · [资源增强与 URP 示例](../../../docs/assets-enhancement-urp.md)
