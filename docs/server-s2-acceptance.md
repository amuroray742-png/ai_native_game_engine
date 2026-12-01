# S2 Worker 与 GridGame 验收

本页记录网络 v1 下的独立 Worker。后续控制进程、六进程和 Unity 的分阶段证据见[验收总索引](acceptance-index.md#gridgame-联机服务器)。

[设计第 12 节](server-architecture.md)要求 S2 交付 Game、Diagnostics、GridGame 适配、独立 Worker 和房间测试。以下用例通过内存消息、可注入时钟或本机 TLS 运行，无需 Jolt。

| 验收项 | 检查方式 |
| --- | --- |
| 房间拥有模拟 | [生命周期测试](../tests/AiNative.Server.Tests/Game/GridRoomLifecycleTests.cs)让两个活动房间分别休眠、唤醒，检查创建、查询、推进、释放所用线程及身份。 |
| 房间状态与期限 | 同组测试用注入时钟推进等待、初始同步、换绑、断线、空闲和终局保留期限。邮箱满和房间创建失败各有独立用例。 |
| JSON 与 C# 房间入口 | [请求测试](../tests/AiNative.Server.Tests/Game/GridRoomRequestTests.cs)覆盖意图和规范摘要。[命令测试](../tests/AiNative.Server.Tests/Game/GridRoomCommandTests.cs)检查服务端阵营、双方各自的序号、并发重发、冲突和实际 Tick。 |
| 分配、关闭与释放名额 | [目录测试](../tests/AiNative.Server.Tests/Game/GridRoomDirectoryTests.cs)覆盖并发分配、操作重试、查成员和关闭摘要。阻塞释放的夹具确认房间线程退出后才能复用线程名额。 |
| 受控回放 | [轨迹测试](../tests/AiNative.Server.Tests/Game/GridRoomTraceTests.cs)回放实际提交和推进，分别记录进房后的网络拒绝、请求对应的模拟输入以及故障前缀。第 1001 条提交在进入模拟前失败。 |
| 证据落盘 | [写入测试](../tests/AiNative.Server.Tests/Game/RoomEvidenceWriterTests.cs)覆盖容量超限、写入失败、已有证据保护和严格排空。房间线程交付快照，后台写文件。 |
| Worker 进程 | [子进程测试](../tests/AiNative.Server.Tests/Integration/GameWorkerProcessTests.cs)启动真实 GameServer，通过 TLS 测试对端注册、分配、同步、下命令、重试和关闭。 |

## 验收结果

使用 .NET SDK 10.0.202，本机服务器测试 257 项全部通过，其中真实 Worker 子进程测试 7 项。自然排空后，同构建的独立回放进程验证了初始、提交、推进共 3 个检查点。证据目录无法写入时，Worker 报告 EvidenceIncomplete 并以退出码 1 结束。另跑宿主、宿主故障和 GridGame 状态回归 123 项，全部通过。两组均无跳过。记录位于 `TestResults/server/s2-final/s2-final.trx` 和同目录的 `hosting.trx`。

独立审查后修正了关闭摘要过期后的 roomId 复用、台账满时自动排空，以及正常回放和故障前缀的边界。四项均已复核。

## 复验

在仓库根目录使用 global.json 指定的 SDK。

```powershell
dotnet restore tests/AiNative.Server.Tests/AiNative.Server.Tests.csproj --locked-mode --source third_party/nuget
dotnet test tests/AiNative.Server.Tests/AiNative.Server.Tests.csproj --no-restore
```

S2 的进程证据限于单个真实 Worker。Lobby、Auth 和 Gateway 在该夹具中是协议对端。完整六进程对局、跨进程重连、容量基准和 Unity 联机分别留给后续验收。启动参数见 [Worker 说明](server-host.md#s2-gridgame-worker)。
