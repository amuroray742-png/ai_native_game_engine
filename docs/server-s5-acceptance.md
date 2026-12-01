# S5 本机运维、故障和容量验收

本页记录网络 v1 的故障与容量验收。网络 v2 的被测版本、环境和负载数据见[迁移验收](server-protobuf-acceptance.md)。

2026-11-30，Windows x64，.NET SDK 10.0.202。拓扑为双 Gateway、单 Auth、单 Lobby、双 GridGame Worker。服务之间使用双向 TLS，命令行客户端从公开端口连接。角色日志、临时凭证和端口归本次运行所有。

## 故障演练

| 场景 | 已验证的结果 |
| --- | --- |
| 单 Worker 崩溃 | 强停 Worker 1 后，Worker 2 原局继续推进。Lobby 的失联期限为 30 秒，保留摘要期间原成员重进旧房间得到 RoomLost。新 Worker 可承接新局。 |
| 控制链路短暂中断 | 单独切断 Worker 1 到 Lobby 的链路，客户端收到 ControlUnavailable，移动被拒。原 Worker 在 15 秒内用原 bootId 和 epoch 完成清单对账，收到最终确认后恢复。同一条移动在原房间只推进到 Tick 1。 |
| 对账和截止 | 活动房间和保留的关闭摘要分批发送，按两端较小的帧预算编码。用 4096 字节帧核对 75 项，末页包含大厅唯一已知的活动房间。清单漏项、分配标识不符、迟到确认均被拒绝。丢失最终确认后再连，沿用首次断链的截止时间。 |
| 控制链路长期中断 | Worker 到期后退出，其他 Worker 继续建房。Lobby 拒绝已经判定 Lost 的旧进程。 |
| Auth 或 Lobby 崩溃 | 分别终止两个控制服务。夹具确认旧组全部退出后启动新 epoch，旧令牌返回 SessionExpired，旧房间标识返回 StaleRoute。 |
| 满容量和释放 | 将两个 Worker 各限制为一个房间线程。容量满时新建房间返回 Busy，原局可继续，关闭房间释放名额后可以再次建房。 |
| 六进程启停 | 真实网关完成登录和建房。用错误 bootId 请求停止，主管进程拒绝后原服务仍可用。正常停机时两 Gateway 和 Lobby 分别确认停止新接入和新分配，六个进程均正常退出。 |

真实进程用例见[故障与容量](../tests/AiNative.Server.Tests/Integration/ServerFaultProcessTests.cs)和[控制链路分区](../tests/AiNative.Server.Tests/Integration/WorkerPartitionTests.cs)。截止时间和消息次序另用[可控时钟](../tests/AiNative.Server.Tests/Game/WorkerRecoveryTests.cs)与[大厅清单测试](../tests/AiNative.Server.Tests/Lobby/LobbyDirectoryTests.cs)验证。

## 负载与观测

- 六进程阶梯负载覆盖 1、2、4 局，最多 8 个客户端。四名玩家并发跨网关重连，重发最近命令后均保持 Tick 1。
- 内部链路填满单房间发送子队列后，控制消息和低流量房间仍能发送。固定到达速率的客户端分别记录实际发出、未发、拒绝、超时和失败的请求。报告分别计量客户端往返、编码、Actor 等待、分帧写、模拟和写回耗时。
- 房间周转测试每秒计划建房、离房一次，连续测量 20 秒，记录 20 次周转和六个进程的资源窗口。时间窗口和样本量限定了这些数字的适用范围。[实测数据与复现](server-s5-performance.md)

## 复现和证据

从仓库根目录运行以下命令。run-id 只能用于一次运行，复跑时使用新值。启动单独集群及安全停止的命令见[本机部署说明](../examples/server/GridGame/README.md)。

```powershell
python scripts/server/verify_server.py --run-id s5-local-01
```

最终服务器测试 **329/329 通过**，0 失败、0 跳过。六个进程均以退出码 0 结束。阶梯负载共计划 168 次读房请求，实际发送 152 次并全部成功，另有 16 个时隙未发送。四名重连玩家都恢复了原局；20 次房间周转全部完成，从建房到离房的 P99 为 9.45 ms。独立审查还覆盖了丢失最后确认、二次断链与恢复广播重叠、错误回包的失败计数。

验收入口核对三条停止接纳通知、六个进程的退出状态、服务器测试 TRX、九个具名故障或性能用例，以及传输、六进程负载、房间周转三份测量报告。启动失败及错误身份拒绝也在独立运维复核中实跑。最终本地证据归档在 `TestResults/server/s5-final/`，进程清单在 `artifacts/server/s5-final/manifest.json`。

本阶段覆盖本机回环和短时负载。跨机容量、长期稳定性和生产可用率仍待相应部署验证。S6 将接入 Unity 客户端，核对双客户端对局和重连画面。
