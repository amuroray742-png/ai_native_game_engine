# S4 双网关与跨网关重连验收

本页使用网络 v1 的 CLI 客户端。当前客户端文本接口及 Protobuf v2 连接示例见[Host 说明](server-host.md)。

2026-11-30，Windows 本机，.NET SDK 10.0.202。六个独立服务进程包括两个 Gateway、一个 Auth、一个 Lobby 和两个 GridGame Worker。两个独立命令行客户端走公开 TCP 协议，服务之间使用双向 TLS。[进程夹具](../tests/AiNative.Server.Tests/Integration/GatewayProcessCluster.cs) · [测试客户端](../tests/AiNative.Server.TestClient/Program.cs)

## 实际验证

| 场景 | 操作与结果 |
| --- | --- |
| 双人入局 | 两个客户端从不同网关登录。创建者和加入者分别得到席位 0、1，双方同步后房间进入 Running。 |
| 命令执行后丢回包 | 先阻断网关到发令客户端的回包，再提交序号 1 的移动。另一位玩家收到 Tick 1 的更新，棋子横坐标从 0 变为 1。 |
| 跨网关、重启和链路中断 | 强停原网关后从另一网关恢复，再从重启后的原网关恢复，最后单独切断并恢复原网关到原 Worker 的链路。每次用原令牌登录并取得基线，重发同一序号都得到原结果；双方仍看到 Tick 1、输入序号 1 和同一棋盘。 |
| 打完一局、终局离房 | 两人继续攻击和结束回合，直到 A 获胜。A 收到 RoomLeft 后立即重新登录，活动房间为空，能创建不同的新房间。 |
| 排空期间恢复原局 | 两个 Worker 开始排空后，强停并重启目标网关。它允许原身份恢复房间，向新身份返回 ServiceUnavailable。网关收到 drain 后通知客户端，最后一个客户端断开后正常退出，退出码为 0。 |
| 首次绑定前断线 | 入席已提交但绑定尚未完成时，以原连接代次启动恢复期限。另一席收到一次 WaitingForReconnect。重复通知不延长期限，迟到的旧绑定被拒绝。 |
| 套接字隔离与限额 | 验证错版本客户端、首帧只发一部分、慢消费者、发送预算、限流和排空。单客户端放慢读入时，另一个客户端仍可收发。 |

前五项由[真实进程测试](../tests/AiNative.Server.Tests/Integration/GatewayProcessTests.cs)验证。断线竞态、消息重排和资源限制另有[网关会话](../tests/AiNative.Server.Tests/Gateway/GatewaySessionTests.cs)、[TCP 传输](../tests/AiNative.Server.Tests/Gateway/GatewayClientTransportTests.cs)、[房间生命周期](../tests/AiNative.Server.Tests/Game/GridRoomLifecycleTests.cs)、[离席通知](../tests/AiNative.Server.Tests/Game/GridDepartureTests.cs)和[目录](../tests/AiNative.Server.Tests/Lobby/LobbyDirectoryTests.cs)回归。

## 复现与证据

在仓库根目录运行。测试自动选择回环端口并生成临时证书。

```powershell
dotnet restore tests/AiNative.Server.Tests --locked-mode --source third_party/nuget
dotnet build tests/AiNative.Server.Tests --no-restore --no-incremental
dotnet test tests/AiNative.Server.Tests --no-build --logger "trx;LogFileName=s4-final.trx" --results-directory TestResults/server/s4-final
dotnet test tests/AiNative.Server.Tests --no-build --filter "FullyQualifiedName~GatewayProcessTests|FullyQualifiedName~GatewaySessionTests|FullyQualifiedName~GatewayClientTransportTests" --logger "trx;LogFileName=s4-gateways-repeat.trx" --results-directory TestResults/server/s4-final
```

全量 **304 项通过**，网关专项复跑 **14 项通过**，均为 0 失败、0 跳过。上述目录保存两份本地 TRX。独立复核复跑相关用例 23 项通过，涵盖断线后迟到绑定、未绑定第二席的状态通知、终局离席确认和排空后重启目标网关。

## 交付范围

每个客户端有独立的串行会话，同时处理一个待确认业务请求。客户端发送队列限 64 帧、256 KiB，单条入站消息上限 64 KiB。恢复连接后由原 Worker 返回权威基线与最近命令结果，决定重发是否去重。内部登录和成员消息字段已更新，各角色须使用同一版构建。[角色启动](server-host.md) · [协议字段](server-protocol.md)

S5 继续验证 Worker 故障隔离、控制 epoch 切换、容量和重连压力。Unity 客户端联机与画面验收安排在 S6。本次证据来自本机命令行客户端，跨机部署和远端 CI 尚未验证。
