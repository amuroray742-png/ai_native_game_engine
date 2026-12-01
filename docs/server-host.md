# 角色 Host 与部署配置

本机部署脚本按 Lobby → Auth → 两个 Worker → 两个 Gateway 启动并等待各角色 Ready。集成测试的 GatewayProcessCluster 按 Lobby → 两个 Worker → Auth → 两个 Gateway 启动。首次建房可能分到任一 Worker，因此夹具在开始业务测试前，额外等待每个 Worker 与 Auth、两个 Gateway 的两端均报告 `server-link-opened`。该状态事件的 `Peer` 标明通过认证的对端服务和启动 ID。网关对外 Ready 仍只要求连上可分配清单中的至少一个 Worker，并满足下文的控制服务条件。[本机脚本](../scripts/server/local_run.py) · [测试夹具](../tests/AiNative.Server.Tests/Integration/GatewayProcessCluster.cs)

手动启动单个角色时，由部署环境提供清单和证书路径。以下两个命令分别在各自终端中运行。

```powershell
dotnet run --project src/AiNative.Server.Host -- --role lobby --service lobby-1 --deployment deployment.json --certificate lobby-1.pfx --control-stdin
dotnet run --project src/AiNative.Server.Host -- --role auth --service auth-1 --deployment deployment.json --certificate auth-1.pfx --control-stdin
```

Auth 的部署预算 `maxSessions` 默认 512。Lobby 按部署清单核对 Worker 的服务身份、版本、配置摘要和线程上限。Gateway 的客户端监听使用部署清单中的 clientPort。测试夹具自动生成临时证书和清单。[六进程验收与复现](server-s4-acceptance.md)

## S4 Gateway 和命令行客户端

每个网关在独立终端运行，第二个网关使用自己的 serviceId 和证书。

```powershell
dotnet run --project src/AiNative.Server.Host -- --role gateway --service gateway-1 --deployment deployment.json --certificate gateway-1.pfx --control-stdin
dotnet run --project src/AiNative.Server.Host -- --role gateway --service gateway-2 --deployment deployment.json --certificate gateway-2.pfx --control-stdin
```

Gateway 在收到 Lobby 的可分配 Worker 清单、连上其中至少一个匹配的 Worker 进程并连通 Auth 后报告 Ready。所有 Worker 排空时拒绝新身份。持原令牌的玩家在原房间仍可达时可以恢复，包括刚重启的 Gateway。对网关输入 `drain` 后停止接受新连接，已连接客户端收到 GatewayDraining。最后一个客户端断开或等待满 120 秒后进程退出。

启动一个测试客户端，每行输入一条 JSON。示例部署中 gateway-1 的 clientPort 为 18082，使用动态端口时查看该次运行的清单。CLI 将这些 JSON 行转换为 Protobuf 公开消息。

```powershell
dotnet run --project tests/AiNative.Server.TestClient
```

```jsonl
{"op":"connect","host":"127.0.0.1","port":18082}
{"op":"hello","requestId":"first","resume":false}
{"op":"receive"}
```

收到 Welcome 后，令牌保存在此客户端进程中。用 `disconnect` 断开后可用 `connect` 连接另一网关，再用 `hello` 并设置 `resume` 为 true。若 Welcome 带有 activeMatch，发送 ResumeRoom 并等待 RoomSnapshot 后再发玩法命令。

## S5 本机运维

运行 `python scripts/server/start_local.py` 启动六个角色，用输出的运行清单调用 `python scripts/server/stop_local.py <清单>`。整组停止时，网关先停止接入，大厅通过本地 `quiesce` 命令停止新分配并报告 allocation-draining。先停止 Worker，再退出其余服务。预置端口、依赖、独立运行及证据命令见[本机部署说明](../examples/server/GridGame/README.md)。

## S2 GridGame Worker

服务端指定场景、种子、部署身份和证书。部署条目的 gameId、gameVersion 与 configurationDigest 必须匹配场景。摘要使用 `JsonData.Hash(module.ReadConfiguration(configuration))`。启动示例中的清单和 PFX 路径由部署环境提供。

```powershell
dotnet run --project examples/server/GridGame/AiNative.Examples.GameServer -- --role game --service worker-1 --deployment deployment.json --certificate worker-1.pfx --scenario examples/data/grid.scenario.json --seed 42 --control-stdin
```

Worker 主动连接清单中的 Lobby，通过双向 TLS 取得 controlEpoch，并发送 RegisterWorker。只有原 Lobby 对同一 operationId 回复 Ok，进程才报告 Ready。Auth 和 Gateway 通过经过认证的内部连接发送绑定、基线和命令请求。Worker 校验内部信封与 GridGame Protobuf 命令正文，再将类型化请求交给房间线程。stop、Ctrl+C 或标准输入结束会停止接纳、关闭房间并释放连接。与 Lobby 断链后，Worker 暂停玩法和新入席。原进程在 15 秒内完成原 epoch 的清单对账和双方确认即可继续，超时退出。

启用 --control-stdin 后，向 Worker 输入 drain 会停止新分配并向 Lobby 报告容量。现有房间可继续，最后一个房间结束后进程退出。自然排空期限为 30 分钟，stop 可提前进入关闭阶段。

受控验收时可加 `--evidence-dir <目录>`。每个房间以 roomId 为目录，保存 replay.json 和 network-trace.json。使用相同 Worker 构建执行严格回放：

```powershell
dotnet run --project examples/server/GridGame/AiNative.Examples.GameServer -- replay --input <房间目录/replay.json>
```

本机复验入口会启动真实 Worker 子进程并创建临时证书，由测试对端承担 Lobby、Auth、Gateway 的协议交互。复验无需独立部署这些业务服务。

```powershell
dotnet test tests/AiNative.Server.Tests/AiNative.Server.Tests.csproj --filter FullyQualifiedName~GameWorkerProcessTests
```

## 配置与运行

部署清单 JSON 使用 version=1 和 services 数组。每个实例的字段如下，未知/重复字段拒绝。配置只保存非敏感身份与预算，临时证书、密码、PID、bootId 不写入配置。

| 字段 | 规则 |
| --- | --- |
| serviceId | 唯一 ASCII 标识，长度 1–128 |
| role | gateway/auth/lobby/game |
| address | 明确 IP 地址，禁止通配；IPv4 映射地址归一后检查冲突 |
| certificateSha256 | 唯一叶证书 SHA-256 指纹，64 位 hex |
| internalPort | Auth/Lobby/Game 必填，Gateway 不配置 |
| clientPort | 仅 Gateway 必填，供客户端连接 |
| gameId/gameVersion/configurationDigest | 仅 Game 必填，摘要严格为小写 SHA-256 |
| budgets | 可省略，使用 ServerBudgets 待测初值；可以覆盖其中字段 |

首期唯一 Auth/Lobby；至少一个 Gateway/Worker。Lobby 目录上限须覆盖所有 Worker 房间上限，主动连接额度须覆盖静态出站拓扑。证书文件由运行环境提供，含私钥且 pin 与部署清单匹配。S1 没有自动生成生产证书的脚本，测试夹具只生成临时证书。

```powershell
dotnet run --project src/AiNative.Server.Host -- --deployment <deployment.json> --service lobby-1 --role lobby --validate
dotnet run --project src/AiNative.Server.Host -- --deployment <deployment.json> --service lobby-1 --role lobby --certificate <run-directory/lobby.pfx>
```

加密证书密码只通过 `--password-env <环境变量名>` 读取，不接收命令行密码值。`--validate` 只检查配置和角色选择，不打开证书/端口。启动失败 stderr 只输出错误类别，不打印凭证或完整输入。

默认 Ctrl+C 触发关闭。测试或本地编排可显式加 `--control-stdin`，通过该子进程专用 stdin 发送 status、drain 或 stop；stdin EOF 也关闭。它不是远程管理端口。Worker 排空时继续处理现有房间，Gateway 排空时停止接入并通知在线客户端。整组停止由运维脚本协调。

## 文件日志

通用 Host 和 GridGame Worker 均支持 `--log-dir <目录>` 和 `--log-level <级别>`。默认目录为部署清单旁的 `logs`，默认级别为 Info，可选 Trace、Debug、Info、Warn、Error、Fatal、Off。每行 JSON 带 UTC 时间、serviceId、bootId 和事件名。连接事件可按 playerId、roomId、connectionId 和 connectionGeneration 关联。

每个服务有独立子目录。小写字母、数字、连字符组成的 ID 使用 `service-<id>`，其他 ID 使用 `id-<SHA-256>` 兼容大小写不敏感的文件系统。NLog 每天或累计约 64 MiB 时切分文件，最多保留 14 天和 32 份归档；在打开或滚动文件时清理。进程退出后，运行目录由部署者管理。控制命令的标准输出仍供脚本读取。

每个进程有 4096 条异步日志额度。队列满时计数，首次写盘失败通过 stderr 输出 `LogWriteFailed`；关闭时刷新，发生丢弃或写入失败则输出 `LogLossSummary`。六进程严格验收核对日志完整性。凭证、证书和协议正文禁止写入日志。

## 生命周期与认证链路

RoleLifetime 区分 Starting、Live、Ready、Draining、Stopping、Stopped、Faulted。Auth 和 Lobby 在业务入口启用后进入 Ready，Worker 需完成注册，Gateway 需满足前述链路条件。资源在启动时显式登记，逆序清理，所有清理共享一个角色级截止时间。回调必须非阻塞并返回 Task，不能在监督线程同步 Join 房间。超时记录资源名、返回不干净结果并观察迟到异常；不把强杀当正常释放。

Lobby 产生随机控制 epoch 并监听内部端点。Auth/Gateway 首先认证连接 Lobby，取得可信 epoch，然后才启动其他内部链路；Auth 先监听，不等待尚未启动的 Worker。其他对端连接在后台按有上限的随机退避重试，不重放已发业务。静态拓扑与角色授权见[架构](server-architecture.md)。同一对端只保留一条活动链路，旧连接尚未清理时拒绝第二条，避免并行路径破坏顺序。Worker 按上述期限尝试控制恢复。控制服务重启时，运维入口先停整组旧进程，再启动新 epoch。

内部 Socket 显式 NoDelay=true。接纳前取得总连接与 TLS 握手额度，失败即关闭本次 Socket；认证成功后释放握手额度，连接真正收尾后释放连接额度。接入内部 LinkHello 和 ServerLink；新增 LinkPing/LinkPong 只做进程传输心跳，不代表玩家在线、业务提交或 Worker 注册成功。已装配的 Worker、Gateway、Auth 或 Lobby 按角色处理业务消息，缺少业务处理器时记录 business-not-ready。

BeginDrain 取消新监听/重试接纳；关闭阶段停止发送接单并等待链路任务，截止时取消和关闭剩余流。停机日志保留 serviceId、bootId、状态及事件名，不含 token、私钥或原始消息正文。输出失败使角色进入故障，不能声明干净停止。

## 验证范围

S1 记录覆盖角色选择、监听与启动顺序、生命周期期限和关闭。后续六进程夹具及运维脚本验证实际业务就绪、故障隔离、排空与资源回收。[S1 验收](server-s1-acceptance.md) · [S5 验收](server-s5-acceptance.md)

双客户端在 Windows Editor 和 Windows x64 IL2CPP Player 上验证了跨网关恢复与回放一致性。多机和公网部署仍待独立验收。[Protobuf v2 迁移记录](server-protobuf-acceptance.md)
