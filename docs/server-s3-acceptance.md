# S3 身份、大厅与双 Worker 验收

本页记录 S3 在网络 v1 下的验证。当前服务间消息与角色约束见[线协议](server-protocol.md)。

2026-11-30，Windows 本机，.NET SDK 10.0.202。S3 覆盖临时身份、房间目录、Worker 注册与分配。下表区分实际进程联调和可控消息时序。

| 验收项 | 验证方式 |
| --- | --- |
| 四个独立服务进程 | [进程测试](../tests/AiNative.Server.Tests/Integration/ControlProcessTests.cs)按顺序启动 Lobby、Auth 和两个 GameServer。Gateway 测试对端使用临时证书经双向 TLS 登录、建房、入席和绑定。新房分别落在两个 Worker，同一请求重试返回原路由。 |
| 唯一成员和连接代次 | 同一进程测试让两位玩家竞争一个剩余席位，得到一个 Ok 和一个 RoomFull。已有房间的玩家再次建房被拒绝。使用原凭证重新登录恢复原房间和新代次，旧代次绑定被拒绝。 |
| 分配和入席结果未知 | [目录测试](../tests/AiNative.Server.Tests/Lobby/LobbyDirectoryTests.cs)保留真实目录代码，注入时钟并控制消息顺序。跨过 5 秒后核对查询的原 Worker 和原业务 ID。查询拥塞时保留预留，终止后丢弃迟到回复。 |
| Worker 端查询结论 | [Worker 目录测试](../tests/AiNative.Server.Tests/Game/GridRoomDirectoryTests.cs)核对查询先到、原请求迟到、原拒绝回包丢失及结果过期。已确认未创建或未入席的操作不能稍后生效。 |
| 身份与回收 | [Auth 测试](../tests/AiNative.Server.Tests/Auth/AuthSessionTests.cs)检查重复登录、冲突、凭证和容量、绑定结果丢失以及空闲身份的收回。大厅把最后一次回收确认和成员预留放在同一个邮箱中排序。 |
| 进程身份和容量 | 目录测试检查 draining、失联、旧 bootId、错误配置摘要及终止记录满额。在创建成功到首位入席期间，房间已经占用 Worker 名额。关闭目录摘要保留 120 秒。 |

最终独立复核后的服务器全量测试通过 270 项，0 失败、0 跳过。随后单独复跑 Auth、Lobby 和四进程专项 11 项，全部通过。本机结果保存在 `TestResults/server/s3-final/s3-final.trx` 和同目录的 `s3-repeat.trx`。

## 本机复现

```powershell
dotnet restore tests/AiNative.Server.Tests/AiNative.Server.Tests.csproj --locked-mode --source third_party/nuget
dotnet test tests/AiNative.Server.Tests/AiNative.Server.Tests.csproj --no-restore --logger "trx;LogFileName=s3-final.trx" --results-directory TestResults/server/s3-final
```

## 实现与验收边界

Auth 与 Lobby 各用一个串行 Actor。Auth 将每位玩家的候选代次和操作结果保存在该角色内，Lobby 在一个处理步骤中预留玩家和 Worker 名额。两个进程通过内部消息协作。房间继续在所属 Worker 的专用线程上推进。角色的启动参数见[宿主说明](server-host.md)，空闲身份回收和查询消息见[内部协议](server-protocol.md)。

独立审查后修正了入席前的容量计数、丢失绑定应答后的目录查询、过期身份与并发入席的先后，以及失联 Worker 在台账满额时的隔离。四进程联调使用本机回环网络。真正的 Gateway、跨网关重连、断网后同 boot 对账、六进程故障和 Unity 对局继续由 S4–S6 验证。
