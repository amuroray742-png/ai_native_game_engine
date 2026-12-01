# GridGame 联机协议 Protobuf v2 验收

2026-12-01 在 Windows x64 完成客户端、Gateway、Auth、Lobby 与 GameWorker 的协议切换。公开连接继续使用四字节大端长度前缀的 TCP 帧，服务间继续使用双向 TLS，ALPN 升为 `ainative-server/2`。线上协议版本为 2。升级和回退均需协调客户端与全部角色，旧 JSON 客户端不能加入 v2 网关。部署配置、CLI 文本接口、场景和回放继续使用原有 JSON 格式。[线协议契约](server-protocol.md)

公开信封、服务间信封和 GridGame 玩法载荷各有一份 schema。生成器仅在构建时使用，Unity 加载发布得到的协议程序集和 Google.Protobuf。Worker 校验玩法正文并使用既有规范摘要去重。格式损坏返回 `InvalidMessage`，客户端可用同一序号重发修正后的命令。结构有效而意图无效返回 `InvalidCommand`，房间消费该序号并缓存结果。[公开协议](../src/AiNative.Multiplayer.Protocol/client.proto) · [内部协议](../src/AiNative.Server.Protocol/server.proto) · [玩法协议](../examples/AiNative.GridGame.Multiplayer.Protocol/grid.proto)

## 本机验证结果

环境为 Unity 6000.3.23f1、.NET SDK 10.0.202 和 Windows x64 回环网络。Release 解决方案锁定依赖构建通过，零警告、零错误。下表中的服务端测试与 Unity 对局使用独立端口和验收目录。[结果、schema 与 Player 指纹](evidence/server-protobuf/summary.json)

| 执行项 | 结果 |
| --- | --- |
| 服务端完整回归 | 335/335 通过，零跳过。另从公开网关登录和建房，核对六个进程正常排空退出。 |
| 引擎项目本轮回归 | 271/271 通过，覆盖内核、宿主、CLI、表现与玩法等用例。 |
| GridGame Editor S6 | Domain Reload 开、关各 16/16 项 PlayMode 通过，Play 生命周期测试 2/2 通过。单机快慢两档与两种 Reload 设置共四条轨迹均与 CLI 的 16 个检查点一致。 |
| 两个独立 Editor 进程 | 两个编辑器工程分别启动一个客户端，经双网关完成六步对局。A 在 Tick 1 断线，换网关后以原身份回到原房间，连接代次递增，最后双方离房并退出 0。 |
| 两个 Windows x64 IL2CPP Player 进程 | 使用同一份原生构建完成相同对局。双方退出 0，六个服务进程正常退出。 |

在两种 Domain Reload、双 Editor 进程和双 Player 进程这四局中，每局均逐一核对双方的初始棋盘、断线恢复棋盘及六次 Tick 后的棋盘，共 16 份。核对包含棋子的实际渲染位置与可见性。每局 Worker 回放均由 CLI 重放，并与参考回放的 13 个检查点比对通过，胜者为 A。[对局驱动与比较入口](../scripts/server/verify_remote_clients.py)

## 公开帧开销

同一台 Windows Editor 主线程分别运行 JSON v1 与 Protobuf v2。下表每格按 **JSON v1 → Protobuf v2** 排列。帧长包含四字节前缀，时间为每次操作的平均微秒，分配为每次操作的托管字节数。

| 消息 | 帧长 B | 编码 μs | 解码 μs | 编码分配 B | 解码分配 B |
| --- | ---: | ---: | ---: | ---: | ---: |
| Ping | 80 → 15 | 44.712 → 14.328 | 33.880 → 9.814 | 2,627 → 107 | 1,695 → 122 |
| SubmitCommand | 287 → 68 | 151.993 → 31.369 | 146.343 → 14.149 | 9,838 → 160 | 4,039 → 421 |
| StateUpdate | 597 → 138 | 436.962 → 11.523 | 265.458 → 13.517 | 15,405 → 230 | 8,989 → 651 |
| RoomSnapshot | 702 → 174 | 301.312 → 22.204 | 213.392 → 21.923 | 16,958 → 306 | 10,329 → 1,143 |

两版使用相同的房间、命令、事件和棋盘内容。计时覆盖公开信封编解码和该层校验，玩法对象或字节在循环前准备，网络 I/O、玩法映射与渲染在测量范围外。每种消息预热 64 次，编码、解码各计时 4,096 次。分配单独使用 Unity Profiler 的主线程 `GC.Alloc` 样本，每项执行 8 次取平均。两版阳性对照均记录到 8 个 1,024 字节数组合计分配 8,448 字节。[JSON 原始 CSV](evidence/server-protobuf/json-v1.csv) · [Protobuf 原始 CSV](evidence/server-protobuf/protobuf-v2.csv)

四个固定样本的帧长缩小约 75%–81%。六进程 S5 回环实测中，CLI 从断线到恢复基线各采 4 次，JSON 的 P50/P99 为 127.7/264.4 ms，Protobuf 为 198.3/255.8 ms。两轮包含不同的随机重连退避，样本量不足以判断端到端重连是否提速。独立双 Editor 和双 Player 从发起连接到棋盘可操作分别观测到 65.6 ms 和 66.5 ms，各 1 次。S5 另以 128、256、2,048、8,192 字节的固定正文各测两轮传输，实际对局请求按自然帧长记录。[S5 方法与历史基线](server-s5-performance.md)

## 复现

在仓库根目录运行，每次选择新的 run-id。Unity 需要 Windows x64 IL2CPP 构建支持及本机有效授权。独立 Editor 验收会准备两个工程副本，Player 验收默认先从源码构建再启动两个进程。

```powershell
dotnet build AiNative.sln -c Release -p:RestoreLockedMode=true
python scripts/server/verify_server.py --run-id proto-server-01
python scripts/server/verify_unity.py --run-id proto-s6-01
python scripts/server/verify_remote_clients.py --clients editor --run-id proto-editors-01
python scripts/server/verify_remote_clients.py --clients il2cpp --run-id proto-player-01
```

各轮原始日志、测试 XML、棋盘记录、重连截图和 CLI 比较输出按运行类型保存在 `TestResults/server/<run-id>/`。Worker 的 `replay.json` 与 `network-trace.json` 在 `artifacts/server/<run-id>/rooms/`。本轮使用的 run-id 和 Player SHA-256 见[机器摘要](evidence/server-protobuf/summary.json)。

合入后的主线 `af47aed` 在 Windows 和 Linux 无头 CI 各通过 335 项服务器测试和 271 项引擎测试，零失败、零跳过，跨平台比较作业通过。以上 Unity 与 Player 对局均在本机 Windows x64 执行。Unity CI 与其他 Player 平台待验证。[主线运行 46610416038](https://github.com/amuroray742-png/ai_native_game_engine/actions/runs/46610416038)

复测编解码时，先运行 `python scripts/unity_grid.py prepare`，在关闭的 GridGame 工程上用 Unity CLI 启动下列方法，输出路径使用绝对路径。采样器在主线程 Profiler 帧可读后自行退出。重现 v1 时在提交 `8978ebd251e1ad1ec81bf2e4cfe19012ddddd512` 的独立检出中准备旧版插件，将归档的 v1 采样器复制到同一 Editor 目录并命名为 `GridWireBenchmark.cs`。[v2 采样器](../examples/unity/GridGame/Assets/Play/Editor/GridWireBenchmark.cs) · [v1 采样器](evidence/server-protobuf/GridWireBenchmark.v1.cs.txt)

```powershell
unity open examples/unity/GridGame --batchmode --args "-executeMethod AiNative.Examples.GridGame.Play.Editor.GridWireBenchmark.Run -wireBenchmarkOutput C:/temp/codec.csv -logFile C:/temp/codec.log"
```
