# S6 GridGame 双人联机验收

本页保留网络 v1 的 Windows Editor 结果。协议切换后的双 Editor、双 Windows x64 IL2CPP Player 对局与 Worker 回放另见[Protobuf v2 验收](server-protobuf-acceptance.md)。

2026-11-30，Windows x64，Unity 6000.3.23f1。Multiplayer Play Mode 2.0.2 启动主玩家 A 和虚拟玩家 B，每个客户端在独立的 Unity 进程里运行 `GridGameRemote` 场景，通过 TCP 连接本机六进程服务器。

## Multiplayer Play Mode 双进程结果

`mppm-live` 中，主 Editor PID 为 **22052**，插件启动的 Player 2 PID 为 **54616**。两端各自读取 `CurrentPlayer.IsMainEditor`，结果分别为 true 和 false。Worker 收到同一房间内两个不同玩家的 6 条操作。

A 在 Tick 1 从 Gateway 1 断开，经 Gateway 2 以原身份恢复，连接代次从 1 升到 2。B 先看到等待重连，随后恢复对局。双方各采集 8 条棋盘记录，两端均在 Tick 6 显示 A 获胜。16 条记录与独立 CLI 相符，Worker 回放的 13 个检查点全部匹配。两个 Editor 和六个服务均已退出。[机器结果](evidence/server-s6/mppm-summary.json) · [A 端重连截图](evidence/server-s6/resumed-A.png) · [B 端重连截图](evidence/server-s6/resumed-B.png)

## 对局与重连

2026-12-01 在 Windows 的两个独立 MPPM 客户端复测了 Player 2 重连后切回主窗口的情况。旧设置下，Player 2 恢复到 Tick 1 后退到后台，连续三次没有回复心跳。网关在最后一次回包后 30.02 秒断开，Player 2 显示 `TransportError`。

GridGame 现已启用 **Run In Background**。复测使用工程设置，验收驱动未覆盖后台选项。Player 2 从 Gateway 2 换到 Gateway 1，保留 B 席位，在后台等待 42 秒后仍处于 Running。轮到 B 时，它成功攻击并结束回合，双方在 Tick 6 显示 A 获胜。双方 16 条棋盘记录与 CLI 一致，Worker 回放匹配 13 个检查点。[本次复测记录](evidence/server-s6/p2-background-summary.json)

常规回归 `p2-bg-02` 的两种 Domain Reload 设置各通过 16 项 PlayMode 测试，2 项 EditMode 测试通过，两局回放均与 CLI 一致。此前 `p2-background-regression` 的 Editor 测试也全部通过，但 Worker 停机报告 `EvidenceIncomplete`，缺少一局回放。该次归档失败的原因尚未确定。

| 时刻 | 检查结果 |
| --- | --- |
| Tick 0 | A 在 Gateway 1 建房，B 经 Gateway 2 加入。双方看到相同的初始棋盘。 |
| Tick 1 | A 向右移动到 (1, 0)，随后断开连接。B 看到等待重连；A 从 Gateway 2 登录，取得原身份、原席位、请求序号 1 和新连接代次。双方在同一 Tick 恢复，移动动画只播放一次。 |
| Tick 2–5 | A 攻击并结束回合，B 反击并结束回合。每步对照双方的行动方、回合、行动点、生命值及实际 SpriteRenderer 的位置和可见性。 |
| Tick 6 | A 再次攻击，B 的棋子从画面消失。双方显示 A 获胜，并能正常离房。 |

每局采集双方初始画面、6 次动作后的画面和重连画面，共 16 条棋盘记录。独立 CLI 用同一场景、种子 42 和[六条指令](../examples/server/GridGame/grid.duel.commands.json)生成基准。验收另取本局 Worker 实际归档的日志，核对 A 的前后两条指令来自不同 Gateway；Worker 严格回放后，再用 CLI 比较全部 13 个检查点。[重连画面](evidence/server-s6/remote-resumed.png)

客户端收到完整快照后再开放输入。连续 Tick 驱动动画，重复和旧连接消息被丢弃，缺 Tick 时暂停输入并请求一次新快照。排序测试单独注入这些次序，以及棋子 ID 或阵营突变的异常更新。

## Player 2 服务端日志验证

在两个独立的 Multiplayer Play Mode Editor 中，Player 2 从 Gateway 2 断开。旧网关记录 `peer-closed`，新网关 Gateway 1 接受同一玩家的第 2 代连接，Worker 在原房间 Tick 1 发送恢复基线。随后 Player 2 的两条指令分别推进到 Tick 4、5，双方在 Tick 6 结束对局。16 次棋盘观察与 CLI 一致，Worker 回放的 13 个检查点全部匹配，六个进程干净退出。[三个进程的原始事件与测试摘要](evidence/server-s6/player2-server-logs.json)

## 单 Editor 自动回归

`s6-final` 在 Domain Reload 开、关两轮各通过 16/16 项 PlayMode 测试，两局均由 A 在 Tick 6 获胜。单机快慢播放共四份回放，每份与 CLI 匹配 16 个检查点；重复进出 Play 的 EditMode 测试通过。六个服务均正常退出。[两局比较与停机记录](evidence/server-s6/remote-summary.json)

独立审查发现并修复了排序测试的快照字段偏差，以及异常单位 ID 可能使棋子渲染失败的问题。修复后执行上述 Editor 验收。另行运行的 .NET 引擎测试 271/271、服务器测试 329/329 通过，TRX 存于 `TestResults/server/s6-dotnet/`。

六进程关闭后，单独执行原单机入口 `python scripts/unity_grid.py verify --output TestResults/server/s6-offline`。两种设置各通过 15 项，各跳过 1 项需要真实 Gateway 的对局测试。重入检查与四组单机回放比较全部通过。

## 复现

要双开 MPPM 客户端，按 [GridGame 双人联机](../examples/unity/GridGame/README.md#双人联机)配置一个主 Editor 和一个 Additional Editor。本次自动操作的双进程原始日志、逐步棋盘和截图位于 `TestResults/server/mppm-live/`。

要复跑单 Editor 双场景的自动回归，在已安装该版本 Windows Editor、Unity CLI、.NET 和 OpenSSL 的机器上，从仓库根目录运行以下命令。每次使用新的 run-id。

```powershell
python scripts/server/verify_unity.py --run-id s6-local-01
```

该命令准备插件、构建隔离工程、启动六个服务，在 Domain Reload 开／关两种设置下运行联机与单机测试，最后停止服务。两次运行的 XML、截图、CLI 比较及汇总在 `TestResults/server/<run-id>/`，每局 Worker 原始回放在 `artifacts/server/<run-id>/rooms/<worker>/<room-id>/`。手动操作见 [GridGame 试玩](../examples/unity/GridGame/README.md#双人联机)。

本次范围为 Windows Editor 的本机回环、自动操作和手动选择重连网关。独立 Player、IL2CPP、跨机部署、人工试玩和远端 CI 仍待验证。
