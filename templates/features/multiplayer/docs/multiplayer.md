# 运行自己的联机游戏

以下命令在生成的游戏仓库根目录运行。需要 Git、Python 3.9+、.NET SDK、OpenSSL 和 Unity 6000.3.31f1。Unity 首次打开会从 OpenUPM 获取 UniTask。

下文用 basic 的计分操作举例。其他模板按游戏 README 的玩法操作，Server demo 输出对应的终局观察。

## 先试一局

1. 运行 `dotnet run --project Server -- demo`。它读取游戏场景和 `click.commands.json`，执行输入并打印最终得分，随后退出。可以用它快速检查服务端确实编译了刚改过的规则。
2. 运行 `python Framework/scripts/game.py server start`。等命令输出本次的 `artifacts/server/<run-id>/manifest.json` 路径。此时网关已可以接收客户端连接。每次启动使用本次运行专属的证书和日志。
3. 在 Mac 上，打开 Unity 工程，点 **Game → Build Mac client**。应用位于游戏目录的 `Unity/Build/Mac/Game.app`。在游戏根目录连续执行两次 `open -n Unity/Build/Mac/Game.app`，打开两个独立窗口。也可以从命令行构建：`unity run Unity -- -executeMethod GameRooms.Editor.RoomMenuBuild.BuildMac`。
4. 在两个窗口中选择联机，连接 `127.0.0.1` 的 `18082` 端口。A 建房，将房间码给 B。B 输入房间码加入，默认两人到齐开局。任意一人可以点加分，双方看到同一分数。
5. A 离房后双方回大厅。这次由 B 建房，让 A 加入。测试完运行 `python Framework/scripts/game.py server stop artifacts/server/<run-id>/manifest.json`，把路径换成第 2 步输出的值。

需要多套服务并行时，在 `server start` 后加 `--dynamic-ports`，然后在同目录的 `deployment.json` 里读网关的 `clientPort`，填进两个客户端。长期使用的本机端口在 [deployment.local.json](../Server/deployment.local.json) 里改。

## 改玩法

| 要改的内容 | 游戏仓库里的位置 |
| --- | --- |
| 操作、计分和合法性检查 | `Unity/Assets/Game/Rules/`。计分模板在 `Unity/Assets/Game/Hosting/ScoreModule.cs` 解析操作，在 ScoreRules 中执行规则。Unity 自动编译，Runner 和 Server 经 `Hosting/Game.Hosting.csproj` 引用同一份规则源码。 |
| 按钮发出什么、收到的结果如何显示 | `Unity/Assets/Game/ScoreScreen.cs`。按钮调用 GameSessionView 的 Submit，Present 收到可见状态和事件。单机和联机使用同一份界面代码。 |
| 初始分数等关卡配置 | `Unity/Assets/StreamingAssets/game.scenario.json`。本地 Worker 启动前用 Runner 校验游戏标识、版本和配置摘要。 |
| 房间、连接和菜单布局 | `Unity/Assets/Multiplayer/`。该目录属于本游戏，可改菜单或接自己的按钮。 |
| 开局、掉线和离房策略 | [room.json](../Server/room.json)。修改后重新开服。 |

游戏没有私有信息时，所有玩家都收到相同的观察和事件。有手牌等私有信息时，对局实现 `IPlayerGameView`，分别在 `ObserveFor`、`EventsFor` 中返回这个席位能看的状态和事件。开局、更新与恢复都从这个入口取数据。需要知道谁执行操作时，实现 `IPlayerGameInput.SubmitFor`，使用框架传入的席位检查权限。游戏可以通过 `IGameCompletion.IsFinished` 通知房间本局已结束。

按操作推进的游戏将 `Timing.TicksPerSecond` 设为 0。实时游戏填正整数，服务端按这个频率推进。实时游戏可以在 `RoomApplication.ConfigurePrediction` 中接入 `UsePrediction`，随后调用 `SetPredictionEnabled(false)` 或 `SetPredictionEnabled(true)` 切换本机预测。普通模板 Worker 在下一步处理输入。需要补算迟到输入的固定步玩法，可参考 `Framework/docs/server-rollback.md`，在专用房间适配中接入 `FixedStepRollback`。摇杆、跳跃和碰撞校正示例见 `Framework/docs/realtime-prediction.md`。有隐藏信息时，只把允许该席位知道的数据放进可见结果。

## 房间设置

| 设置 | 默认值 | 作用 |
| --- | --- | --- |
| startMode | full | full 在 maxPlayers 人到齐时开始。host 模式下，至少有 minPlayers 名玩家在线并完成同步后，房主可点开始。已入房且暂时掉线的玩家保留席位，开局后按掉线策略处理。 |
| minPlayers / maxPlayers | 2 / 2 | 房间可容纳 1 至 8 人，最低人数不超过上限。 |
| continueOnDisconnect | false | 意外掉线后暂停并保留席位。改为 true 时，其余人继续玩。 |
| reconnectSeconds | 120 | 在此期限内重连可以拿回自己的席位。 |
| continueOnLeave | false | 主动离开或重连超时会结束本局。改为 true 后剩余玩家可继续。 |

开局时锁定名单。暂时离线的房主保留身份。房主正式退出且对局继续时，最早加入且仍在线的成员接任房主。

## 已有项目和部署

从统一模板创建的单机项目，可直接运行 `python Framework/scripts/game.py add multiplayer`。原有场景和规则继续使用。旧模板的原版计分界面会自动接到新入口。自己改写过的旧版 PlaySceneHost 界面会保留原文件；按当前 `Framework/templates/singleplayer/Unity/Assets/Game/ScoreScreen.cs` 的写法接入 GameSessionView 后，即可在该界面使用联机模式。

部署到自行管理的服务器时，还可以使用公开证书生成清单。按服务名在 `artifacts/certs/` 放置 DER 格式的 `.cer` 文件，然后运行：

```sh
dotnet build Server
dotnet build Runner
dotnet Runner/bin/Debug/net10.0/Runner.dll describe --scenario Unity/Assets/StreamingAssets/game.scenario.json | dotnet Server/bin/Debug/net10.0/Server.dll Server/deployment.local.json artifacts/certs
```

把 Server、规则、Unity 源码及配置和 game.json 提交到游戏自己的仓库。换目录递归克隆后，运行 `python Framework/scripts/game.py prepare` 恢复依赖。
