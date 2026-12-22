# GridGame

使用 Unity 6000.3.31f1、URP 17.3.0、3D Forward。入口为 `Assets/Scenes/GridGame.unity`。打开该场景并按 Play，或直接启动打包后的游戏，在主菜单选择「单机游戏」或「联机游戏」。单机可以离线玩，在棋盘上点己方棋子移动或攻击，点「返回菜单」可切换模式。单机分出胜负后，棋盘显示结果 3 秒，然后自动回到主菜单。正交相机、SpriteRenderer、排序层和运行时棋子纹理保持原有行为；GridBoard 显式接收 `Assets/Rendering/GridSprite.mat`，支持纹理、顶点色与透明混合。

`python scripts/unity_grid.py prepare` 准备托管插件；`python scripts/unity_grid.py verify --output TestResults/grid-new` 在独立工程验证快慢表现、双 Domain Reload、重入及 CLI 权威轨迹。输出目录不得已存在，隔离工程位置记录在 `workspace.txt`。

验证命令也会编译当前桌面目标的普通与验收两组 Player 脚本。查看 `player-scripts.log` 核对程序集和启动参数。普通 Player 无论是否带 `-runTests`、`-languageProbe` 都打开 `saves/grid-game/profile-default`。`AINATIVE_ACCEPTANCE` 使用 `grid-game-acceptance` 和 `GridGame.Acceptance` 偏好。只有验收语言探针可跳过默认档案。macOS 普通 IL2CPP 构建入口为 `AiNative.Examples.GridGame.Play.Editor.GridPlayerBuild.MacRelease`，用 `-playerOutput` 指定新的 `.app` 路径，先按下文构建本平台的 UI 资源。

主菜单切换档案时需等 `SwitchPlayerAsync` 返回，再进入对局。`SaveTurnAsync` 只保存已稳定的正式回合。`LoadTurnAsync` 返回 `GridTurnLoad`，先看 `Installed`，再看 `ContinueStatus`。若已进入棋盘但续玩位置未更新，保留该结果并调用 `RetryContinueAsync()`，避免再次安装。详见[续玩与未知提交](../../../docs/save.md#08-gridgame-回合与偏好)。

单机和联机都支持鼠标和触屏。按下与抬起均属于棋盘、且没有拖动或取消时才处理点击。动画期间的操作不会延迟到下一回合。改键、手柄导航和新游戏接入见 [Input 指南](../../../docs/input.md#棋盘接入)。

## 本地档案与续玩

主菜单可以在默认档和访客档之间切换。两者的语言、按键、棋盘和续玩位置相互独立。首次开启默认档时导入旧偏好，保留原来的 PlayerPrefs。切换前先写完当前偏好，再校验目标档并尝试应用。失败时用主菜单的「重试」继续。普通发行包不识别测试专用的档案路径和语言探针参数。

单机棋盘底部的「保存」写入手动点，「读取」恢复这个手动点。输入待执行或回合动画还在播放时，需等待安全边界。有新进度时，先验证要读的棋盘，再把当前棋盘存到另一个自动点，避开读取目标和原续玩点。成功换局后才更新续玩位置。返回菜单和开始下一局前也会先保护当前进度。定时、暂停、失焦请求可等到回合完成再处理。主菜单「继续游戏」使用最近生效的存档点。配置或构建不兼容时保留当前棋盘。若已换棋盘但续玩位置写入失败，点「重试」只更新位置。保存失败后，自动存档和离开操作会先重试原来的存档点。离开仍未成功时，在结果明确后可选择「放弃并离开」。这只放弃本次未写入的棋盘或续玩位置，保留其他待写偏好。联机不会加载本地棋盘。

运行上面的 verify 命令，关注 GridMenuTests.MenuSavesContinuesAndSwitchesRealProfiles 和 GridPlayTests.PendingInputBlocksLoadAndPositionRetriesDoNotReinstall。前者用 UI 射线点击完成切档、保存、退出、续玩、手动读取和下一回合，后者注入多次空间不足，验证重试不会重复换局。BothModesStartFromMenuAndReleaseTheirWindows 在结束回合前主动请求存档，覆盖按钮状态及时更新。隔离验收的 VirtualPointerRespectsHudAndPresentation 用例允许后台接收虚拟设备输入，结束时还原 Input System 焦点设置。

## 双人联机

在仓库根目录运行 `python scripts/server/start_local.py --run-id grid-duel`，保留输出的 manifest 路径用于停机。执行下文的 prepare 和 UI 内容构建命令，打开 `Assets/Scenes/GridGame.unity`，从主菜单选择「联机游戏」。在 **Window → Play Mode → Scenarios** 创建场景配置，启用主 Editor 并添加 **1 个 Additional Editor**。选中该配置并进入 Play，两个窗口分别操作 A、B。[Unity 插件操作说明](https://docs.unity3d.com/Packages/com.unity.multiplayer.playmode@2.0/manual/instance-types/main-and-additional-editor-instances.html)

1. A 连接 `127.0.0.1:18082`，点击 **创建房间** 和 **复制房间码**。
2. B 连接 `127.0.0.1:18083`，粘贴房间码并点击 **加入房间**。
3. 轮到自己时，先点己方棋子，再点相邻空格移动，或点敌方棋子攻击。**结束回合** 将行动权交给对方。
4. 体验换网关时，在同一个 Play 会话展开 **连接设置**，点击 **断开连接**，修改端口后点击 **连接 / 重连**。双方凭服务器快照恢复到同一 Tick 后继续对局。离线时先重连再离房。对局进行中点「返回菜单」会要求确认；确认离开后，对方会看到本局结束。退出 Play 会释放当前身份凭证。
5. 正常分出胜负后，双方各自看到胜方 3 秒，然后自动回到联机大厅。连接会保留，可以直接建房或加入下一局。

停机命令为 `python scripts/server/stop_local.py <manifest路径>`。自动验收可单独运行 `python scripts/server/verify_unity.py --run-id grid-duel-test`，它自建隔离工程和六个服务，归档逐 Tick 棋盘、重连截图和 Worker 回放。[S6 验收](../../../docs/server-s6-acceptance.md)

运行 `python scripts/server/verify_remote_clients.py --clients il2cpp --run-id grid-player-duel` 可构建两个客户端共用的 Windows x64 IL2CPP Player，并验证对局与跨网关重连。将 `--clients` 设为 `editor` 可在两个独立 Editor 工程中运行同一局。客户端使用与服务器匹配的公开和 GridGame 协议程序集。两种运行方式的棋盘、回放检查点和 Player 指纹见[迁移验收](../../../docs/server-protobuf-acceptance.md)，协议版本与字段见[线协议](../../../docs/server-protocol.md)。

2026-12-07 的 Windows 复验覆盖单机结算、重开、双 Editor 和双 IL2CPP Player 的跨网关重连，两个独立客户端的退出日志也参与判定。[本轮对照结果与可执行文件指纹](../../../docs/evidence/windows-clients/20261207/summary.json)

## 在 Mac 上打包和测试

在 Apple Silicon Mac 上安装 Unity 6000.3.31f1（含 Mac IL2CPP）、Xcode、.NET SDK 10.0.202、Python 3 和 OpenSSL。仓库根目录执行以下命令，使用新的 run-id。脚本创建隔离的 Unity 工程，部署 macOS 资源包，并生成使用 Metal 的 arm64 应用。

```sh
python3 scripts/server/verify_remote_clients.py --clients macos --run-id mac-duel-01
open TestResults/server/mac-duel-01/macos/workspace/player/GridGame.app
```

脚本先在单机打完一局，检查自动回主菜单后能再开一局。随后启动本机六个服务和两个客户端，通过界面建房、加入、换网关重连并打完一局。双方都要自动回到可建房、可加入的大厅，才能继续开第二局，检查中途确认离房。结果在 `TestResults/server/<run-id>/`。已有包可加 `--built-player /路径/GridGame.app` 复测。手动联机时先按上节命令启动服务器，用 `open -n /路径/GridGame.app` 打开第二个客户端。

## UI 模块接入

主菜单使用 UnityCore UI 的 Page，单机和联机的 HUD 使用 Hud；对应预制体为 `GridMenu`、`GridHud` 和 `GridRemoteView`。三者由 Assets 从当前平台的 SBP Bundle 加载。场景只保留棋盘、相机和玩法宿主，不再内嵌 Canvas 或 EventSystem。参考分辨率保持 900×650，原有行动方、回合、AP、Tick、选中单位生命、结束回合和重开行为保持不变。

首次本地试玩，先执行 prepare，再构建 UI 内容，然后打开场景：

```powershell
python scripts/unity_grid.py prepare
unity run examples/unity/GridGame -- -executeMethod AiNative.Examples.GridGame.Play.Editor.GridUiBuilder.BuildContent
unity open examples/unity/GridGame
```

Editor 已打开时，可直接使用 **GridGame → Build and deploy UI content**。修改界面预制体、棋盘图形或材质后，重新构建当前平台的内容。`verify` 会在隔离副本中自动构建部署 Bundle，不使用旧部署内容充当本次构建。生成的 Bundle 与构建目录不提交 Git。`GridUiBuilder.Migrate` 是旧场景的迁移入口，仓库场景已迁移，正常试玩无需重复执行。

职责如下：

- `GridUiApplication` 在场景装配入口查找或创建一次，持有 Core、Assets、UIModule 与持久 EventSystem。窗口定义只登记一次；场景重载复用应用服务，不重复注册模块。
- `GridGameBootstrap` 保留权威命令提交、Tick 推进、棋盘输入和对局替换。UI 尚未就绪时拒绝棋盘点击，UI 射线优先于棋盘。
- `GridHudModel` 仅保存展示观察与可撤销命令，不拥有 GridHost。每次场景连接创建新模型；重开对局只更新展示观察，可保留 HUD。
- `GridHudPresenter` 管理按钮监听与展示订阅；`GridHud : UIView` 只显示控件。就绪通知独立于玩法 Draw，初次对局创建失败时仍可点击重开重试。
- 场景停用先同步撤销模型命令并取消加载，再串行 Clear。新的 Attach 等待旧操作和 Clear 完成；旧按钮、旧句柄与迟到加载不能影响新场景。

Clear 后窗口、Bundle、资源与挂起操作归零；应用仍在运行，因此保留 application 和新一代 UI 两个空 scope。退出 Play 时由 Core 关闭应用服务。运行错误保留在 `UIError`/`LastError` 并写入日志，不把失败当作就绪。

管线重建入口为 `ExampleUrpSetup.Apply`，公共 helper 来源为 `scripts/unity/ExampleUrpSetup.cs`。迁移详情见 [资源增强与 URP 示例](../../../docs/assets-enhancement-urp.md)，历史宿主证据见 [GridGame Play 宿主](../../../docs/unity-play-host.md)。

棋盘资源由同一套内容构建。场景连接时通过独立的 AssetScope 加载 Assets/Art/GridBoardArt，取得格子、双方棋子精灵和共享材质后创建首局。重开复用该场景的美术资源，停用场景时释放。Windows IL2CPP 复现命令为 python scripts/verify_unity_players.py TestResults/grid-player-new --examples grid --backends Il2Cpp。
