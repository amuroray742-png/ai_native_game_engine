# P2-07 同提交 Windows 图形验收

2026-12-22，Windows 10 LTSC 2021（19044）x64，Core i7-13700K，RTX 3070（驱动 621.24），Unity 6000.3.31f1（52445af23368），Direct3D 11。全部检查使用主线 `1835511`。**本轮计划内的检查通过，存档发布条件未满足。** [机器记录](evidence/p2-07-windows-2026-12-22.json)包含各组用例数、报告与 Player 摘要、压测分布、存档计时和发布检查缺口。

## 结论

| 状态 | 范围 |
| --- | --- |
| 通过 | 无头回归、两款游戏的双域重载、AssetsDemo 双后端与双渲染路径、D3D11 严格匹配、两款游戏的 IL2CPP Player、双网关重连、四人球赛、存档普通版与验收版 Player |
| 证据不足 | 存档 Release 退出码 2，`result=incomplete`，`releaseReady=false`，`failures` 为空。缺 windows-x64 的 allocation、disk-full、suspend、terminate |
| 超出观察目标 | 64 个存档点的发布 P95 为 273.49 毫秒，目标为 250 毫秒 |
| 跳过 | 1 项脚本测试，当前账户没有创建符号链接的权限（WinError 1314）。离线棋盘每种域重载各跳过 1 项联机用例，已由双网关运行补齐 |
| 未测 | 见[未覆盖范围](#未覆盖范围) |

## 无头回归

- 锁定还原、架构检查和格式检查通过，构建 0 警告、0 错误。1,012 项 .NET 测试通过，零失败、零跳过。
- [v2 验收](../scripts/verify_v2.py)完成 115 个真实 CLI 进程和原生损坏探针。存档 Full 通过。
- 边界与证据类脚本测试 121 项，通过 120 项、跳过 1 项。配置、本地化、输入配置、Agent、建项和功能组合另有 75 项通过。`test_game_tools.py` 未运行，CI 仅在 Linux 执行该项。

## Editor

| 范围 | 每种域重载的结果 |
| --- | --- |
| [GridGame 双网关](../scripts/server/verify_unity.py) | 43 项通过，另有 2 项重复进入检查。画面、重连快照和 Worker 回放与 CLI 一致 |
| [GridGame 离线](../scripts/unity_grid.py) | 42 项通过、1 项因缺网关跳过，另有 2 项重复进入检查。四条轨迹与 CLI 一致 |
| [PhysicsSandbox](../scripts/unity_physics.py) | 113 项 PlayMode、30 项退出测试通过。常规推进与第 90、91 步续跑共八组比较与 CLI 一致 |
| [AssetsDemo](../scripts/verify_unity_assets.py) | Builtin、SBP 与 Forward、Forward+ 的每种组合各通过 117 项 EditMode、71 项 PlayMode，两种重载合计 1,504 次 |
| [Shader 收集](../scripts/verify_shader_collection.py) | 收集 9 项，两种后端的生命周期各 9 项，两种重载合计 54 次 |

重复进入检查在每次运行中只执行一轮，不按域重载重复。

## Player

- **AssetsDemo** 的两种后端、两种渲染路径各构建 Mono 与 IL2CPP，共 8 个 Player，冒烟、像素检查和中途销毁均通过。启动后与首次加载后的注入失败按预期返回退出码 1。
- **[变体严格匹配](../scripts/verify_shader_variant_demo.py)** 在 Mono 和 IL2CPP 上各测两种后端的保留、裁掉、恢复，共 12 个 Player。裁掉的 4 个包各报告 2 条预期的 `PROBE_GREEN` 缺失，其余 8 个没有缺失。变体演示此前只有 Mono 的 Windows 记录。
- **GridGame 与 PhysicsSandbox** 的 IL2CPP Player 均为 x64 验收构建，含自动验收驱动。单机获胜、返回菜单、重开和清理通过。球赛跑到第 300 步，覆盖电脑席、跳跃、存档、恢复和重新进入，退出后物理世界数为 0。部署的 Jolt 库与构建清单一致。

## 联机

三项均复用上面的 IL2CPP Player，运行时没有并行构建。六个服务均正常退出，客户端日志无异常。

- **棋盘双客户端**　双方在第 1 步恢复，16 帧与 13 个 Worker 检查点匹配，A 获胜。重连至可操作 83.61 毫秒，只有一次样本。
- **四人球赛**　客户端 3 断线重连，第 300～420 步的 41 份共同快照在四端一致。常规局和压测局各通过一次。
- **四人压测**　每席 20 次跳跃，80 次均由服务端在目标步执行。

| 网络条件 | 跳跃数 | 按键至可见 P50 / P95（毫秒） | 首个预测姿态落在目标步 | 峰值位置误差 P95（毫米） |
| --- | ---: | ---: | ---: | ---: |
| 局域网 | 40 | 1.05 / 2.07 | 40 | 0.00 |
| 上行 60、下行 80 毫秒 | 20 | 1.22 / 19.10 | 16 | 0.00 |
| 下行 350、抖动 30 毫秒 | 20 | 1.08 / 17.87 | 18 | 1,563.54 |

**高延迟组出现大幅校正。** 20 次跳跃中有 3 次峰值误差为 1.53～1.65 米，出现在起跳目标步之后第 20～25 步，各持续 2～3 个预测采样，其余 17 次不超过 10 毫米。脚本没有为该指标设门槛，原因尚未定位。[Mac 复验](p2-07-macos.md)的上行 60、下行 80 毫秒组也有一次约 1.05 米的峰值，两者是否同因未确认。

四席帧间隔 P50 为 16.70 毫秒，P95 为 18.12～18.21 毫秒，P99 为 33.21～48.54 毫秒，最长一帧 150.16～215.61 毫秒。单进程 Unity 已分配内存最高约 98.9 MiB，托管堆最高约 27.6 MiB，两者不能相加。四个客户端与六个服务在同机运行约两分钟，不代表单开表现或长时稳定性。每帧 GC 分配计数不可用。

## 存档

[采集脚本](../scripts/verify_save_player.py)新建带存档的单机工程，5 项 Editor 检查通过。普通版首次建档通过，验收版完成 V1 升级、重启续玩、锁档重试和计时。两版的程序集清单和探针隔离均通过。

每点 256 KiB，只改第一点，每组 40 次。旧基线为 2026-12-17 在 23f1 上的 `18836cd`，见[多存档点基线](save-tools.md#多存档点基线)。

| 存档点 | 旧基线 P50 / P95（毫秒） | 本轮 P50 / P95（毫秒） | P95 变化 |
| ---: | ---: | ---: | ---: |
| 1 | 14.90 / 18.85 | 21.61 / 23.50 | +24.7% |
| 8 | 69.78 / 79.10 | 48.96 / 52.13 | −34.1% |
| 32 | 247.97 / 260.29 | 139.68 / 142.94 | −45.1% |
| 64 | 488.68 / 506.36 | 267.13 / 273.49 | −46.0% |

8 点及以上明显缩短，32 点已低于观察目标，64 点仍超出 23.49 毫秒。单点变慢 4.65 毫秒。两轮的 Unity 版本和提交都不同，本轮只有一次运行，不能把差值全部归因于[增量发布优化](save-publish-macos.md)。全量和增量端到端 P95 分别为 113.16、59.22 毫秒，在目标内。分配计数返回全零，记为不可用。

**Mac 的设备记录不能与本轮合并判定。** Mac 四项设备记录绑定 `3a43af1`，此后存档代码和模板有改动。Release 要求各目标的证据来自同一提交，需要在选定的发布提交上重新采集。

## 失败与处理

- **原生库首次构建失败。** 本机 MSVC 原地更新后，旧的预编译头报 C1853。将被忽略的 `artifacts/native-build/win-x64` 改名保留，从空目录重建后通过，源码未改。
- **Forward+ 矩阵重跑。** 首次与 Forward 并行启动时，本机另有占用约 34 GB 内存的生图任务。为避免内存耗尽，在渲染路径设置阶段主动停止，未产生测试结果，之后从头完整运行。
- **后台负载。** 该生图任务与部分 Editor 测试、Forward 矩阵及 Shader 收集重叠。这些检查只判断功能，未采用其耗时。联机压测和存档计时在它结束后运行。

## 未覆盖范围

- windows-x64 的满盘、挂起、强制终止设备记录和分配跟踪，以及断电。
- 两款游戏的 Windows 普通发行包。现有构建入口只提供 Mac 版本，本轮仅由棋盘脚本检查了 Player 程序集隔离。
- UIDemo、NetworkDemo、Input 专项、`verify_game_editor.py` 的生成游戏，以及 `verify_server.py` 的六进程负载。
- 人工试玩、实体手柄、移动设备、第二台 Windows 设备、长时负载和多机部署。
- 仓库的 [Unity 工作流](../.github/workflows/unity.yml)。没有登记自托管执行机，`UNITY_CI_ENABLED` 未设置，该作业仍会跳过。本轮为本机结果。

## 复验

在干净检出的仓库根目录运行，各输出目录、运行 ID 和存档工程路径必须是新的。棋盘、球赛和联机窗口需要桌面可见且未锁屏。计时项应单独运行。

```powershell
python scripts/build_native.py
python scripts/server/verify_unity.py --run-id win-duel
python scripts/unity_grid.py verify --output TestResults/win/grid
python scripts/unity_physics.py verify --output TestResults/win/physics
python scripts/verify_unity_assets.py TestResults/win/assets --backend both --renderers both --baseline-fixture --players
python scripts/verify_shader_collection.py TestResults/win/collection
python scripts/verify_shader_variant_demo.py TestResults/win/variants --backend both
python scripts/verify_shader_variant_demo.py TestResults/win/variants-il2cpp --backend both --il2cpp
python scripts/verify_unity_players.py TestResults/win/players --backends Il2Cpp
python scripts/server/verify_remote_clients.py --clients il2cpp --run-id win-clients
python scripts/server/verify_physics_clients.py --arena-benchmark --run-id win-arena
python scripts/server/compare_arena_prediction.py TestResults/server/win-arena --output TestResults/server/win-arena/prediction.json
python scripts/verify_save_player.py C:/temp/SaveCheckUnique --archive TestResults/win/save-player
python scripts/verify_saves.py Release --player-project TestResults/win/save-player --target windows-x64 --durability normal --output TestResults/win/save-release
```

两条联机命令可用 `--built-player` 复用已构建的程序。原始日志、截图和构建目录保留在本机，不随本文提交。
