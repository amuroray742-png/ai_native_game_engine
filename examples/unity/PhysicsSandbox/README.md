# PhysicsSandbox

启动后在中文主菜单选「单机游戏」或「联机游戏」。单机可以离线玩，联机支持两名玩家共同操作一个物理世界。Editor 入口是 `Assets/Scenes/PhysicsSandbox.unity`，使用 Unity 6000.3.23f1、URP 17.3.0。

## 运行

在仓库根目录执行。Mac 使用 Apple Silicon、Xcode、CMake、Ninja、.NET 10 和 Unity 的 Mac IL2CPP 模块。构建脚本使用仓库锁定的 Jolt 源码。

```powershell
python scripts/build_native.py
python scripts/unity_physics.py prepare
unity run examples/unity/PhysicsSandbox -- -executeMethod AiNative.Examples.PhysicsPlay.Editor.SandboxContent.BuildContent
```

打开入口场景并按 Play。选择单机后，可以生成球或方块、按编号推动或删除物体，也可以暂停、存读档、重开或回菜单。初始球是 2 号，新生成的第一个物体是 8 号。单机和联机共用四面固定墙，球和箱子都能碰到。画面沿边缘显示矮栏；碰撞墙向外加厚并延伸到高处的顶面，连续推球也能留在场内。新场地从新局开始，单机旧场地的存档只能用对应场地版本读取。修改 HUD 或刚体预制体后可在 Editor 选择 **PhysicsSandbox / Build and deploy presentation content** 重新构建。

## 双人联机

在仓库根目录启动本地服务器。记下命令打印的 manifest 路径，退出时用它停服。

```sh
python3 scripts/server/start_local.py --game physics-sandbox --run-id sandbox-manual
```

1. 两个客户端都进「联机游戏」。服务器地址填 `127.0.0.1`，端口可分别填 `19082` 和 `19083`，各点一次「连接」。
2. A 点「创建房间」「复制房间码」。B 粘贴完整房间码，点「加入房间」。两人到齐后物体开始运动。
3. 两人都可以生成、推动和删除物体。房主可以暂停、继续或确认重开。重开会一起回到初始世界。
4. 任一方确认离开后，两人回到大厅，可以交换房主再开一局。短暂掉线会冻结世界，120 秒内用同一个客户端重连即可继续。大厅会保留连接，点「返回菜单」可切换到单机。

连接后，大厅底部和对局的「断开连接」按钮上方会显示本机到网关的上行估值，每次收到读数后约两秒再测一次。大厅和对局都可以拖动「模拟上行」滑条，范围为 0–500 ms，每格 10 ms，默认 0。两个客户端直连网关，在 A 调到 350 ms、B 保持 0，等下一次探测就能看到 A 的上行读数接近 350 ms。滑条只影响本客户端发出的新消息，已在途的消息按原顺序送出。若同时经过外部延迟代理，两段延迟会叠加。跨机器测试需要同步系统时钟。等待读数、探测超时或时间戳超出实测往返范围时显示「上行 --」。

```sh
python3 scripts/server/stop_local.py artifacts/server/sandbox-manual/manifest.json
```

每次启动使用新的 run-id。GridGame 默认使用原来的开服命令和端口。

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
