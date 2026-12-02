# 本机六进程 GridGame

在仓库根目录运行。前置条件为 global.json 指定的 .NET SDK、Python 3.9+ 和 PATH 中的 OpenSSL 1.1.1+。程序只监听 IPv4 回环。每次运行使用独立目录、服务进程和临时双向 TLS 证书。

## 启动和停止

```powershell
python scripts/server/start_local.py --run-id manual-01
python scripts/server/stop_local.py artifacts/server/manual-01/manifest.json
```

启动脚本锁定恢复并构建服务器测试项目，从而同时准备 Host、GameServer 和 CLI 客户端。已有 Debug 构建可加 `--no-build`。省略 `--run-id` 会生成新 ID。脚本依次等待 Lobby、Auth、两个 Worker、两个 Gateway 报告 Ready，再打印清单路径。需要同时运行另一组时可加 `--dynamic-ports`，实际端口见该次运行的 deployment.json。集成测试夹具在 Lobby 后先启动两个 Worker，再启动 Auth 和网关；开发联调请沿用本节脚本的顺序。[两种启动入口](../../../docs/server-host.md)

[部署模板](deployment.json) 保存服务身份、端点和场景摘要。启动时用各身份的临时证书填入 certificateSha256，将可执行的部署清单写入 artifacts/server/&lt;run-id&gt;。固定端口如下。

| 服务 | 回环端口 |
| --- | --- |
| gateway-1、gateway-2 | 18082、18083 |
| auth-1、lobby-1 | 18100、18101 |
| worker-1、worker-2 | 18201、18202 |

网关使用 Protobuf 公开协议 v2，服务间通过双向 TLS 交换独立的内部 v2 消息。客户端和所有角色一起升级。Worker 装配 examples/data/grid.scenario.json，种子为 42。[客户端登录与房间恢复](../../../docs/server-host.md) · [线协议](../../../docs/server-protocol.md)

启动脚本返回后，本轮监督进程持有各子进程的句柄和专属 stdin。停止脚本发送清单中的 serviceId、PID、启动后观察到的 bootId、dotnet 路径和入口程序集。监督进程与自己启动的子进程逐项核对后，通过原句柄关闭。它先等待网关停止接入、Lobby 停止新分配，再依次停止 Worker、Gateway、Auth、Lobby。启动中途失败也会逐个回收本轮已启动的进程。控制角色意外退出会终止该组旧 epoch。超时强制退出会在清单内记为清理失败。

每个 run-id 只能使用一次。manifest.json 记录 Ready 身份、排空事件、退出码和是否强制停止。服务状态日志和错误日志保存在同一运行目录，关闭时删除临时 PFX。停止请求可重复执行。

## 连接和查日志

在 Unity 打开 GridGame 主菜单场景，通过 Multiplayer Play Mode 启动 Player 2，在两个窗口选择「联机游戏」。主窗口连接 Gateway 1（默认 18082）并建房，Player 2 连接 Gateway 2（默认 18083）并使用房间码加入。完整操作见[双人联机说明](../../unity/GridGame/README.md#双人联机)。

每个服务将事件按行写入运行目录下的 `logs/service-<serviceId>/`。查一次重连时，先在新网关找到 `player-reconnected` 的 `playerId`，再汇总该玩家在所有进程的事件。以下命令在仓库根目录运行。

```powershell
$events = Get-ChildItem artifacts/server/manual-01/logs -Recurse -Filter *.jsonl | Get-Content | ConvertFrom-Json
$player = ($events | Where-Object event -eq player-reconnected | Sort-Object utc | Select-Object -Last 1).playerId
$events | Where-Object playerId -eq $player | Sort-Object utc | Format-Table utc,serviceId,event,reason,connectionGeneration,tick
```

旧网关的 `player-disconnected` 记录关闭原因，新网关记录重连成功，Worker 的 `room-synchronized` 记录恢复时的 Tick。[日志参数和保留期限](../../../docs/server-host.md#文件日志)

## 联调和回归

```powershell
python scripts/server/verify_server.py --run-id verify-01
```

验收脚本独占新的一组回环端口，从公开网关执行真实登录、建房和离线，然后核对三条排空通知和六个角色的退出结果。随后运行完整服务器测试项目，测试进程通过 `AINATIVE_SERVER_EVIDENCE` 获得证据目录的绝对路径。脚本核对 TRX 中各项 S5 故障、分区与性能测试均已执行，并读取传输、对局负载和房间周转三份测量报告检查样本。本轮摘要、测量记录、TRX 和测试日志保存在 TestResults/server/&lt;run-id&gt;。临时证书和玩家令牌不进入验收报告。
