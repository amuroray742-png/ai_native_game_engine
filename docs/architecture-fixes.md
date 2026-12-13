# 固定步、原生桥、诊断与宿主回归

2026-12-13 在 macOS 26.7.3、Apple M4 Pro、.NET SDK 10.0.202 和 Unity 6000.3.23f1 上验证。基线为 `41b98854ebbd92fbc6e1fb2396c849cfedf2a487`，本轮在未提交工作区执行。[被测源码指纹和结果](evidence/architecture-fixes/summary.json)记录变更文件、各批次和适用范围。

## 修复范围

- 桌面准备脚本和游戏脚手架共享原生清单校验。旧 ABI 4 即使与自己的 SHA-256 匹配也会被拒绝。实测 ABI 5 可以创建预测世界，缺库与 ABI 4 的进程均返回 `SupportsPrediction == false`。
- 单机电脑输入按模拟步采样，每个实际步开始前读取最近一次观察。种子 42、真人不操作，逐步推进与 4、4、3、3 循环补步在原先分歧的第 14 步已一致。本机 .NET 探针两局都结束于第 10,283 步。游戏可在批内停步，CLI 仍执行输入文件要求的所有推进。
- 两类固定步房间使用同一计时器。60 Hz 下时钟前移 200 毫秒，连续三次处理得到 4、8、12 步，冻结后恢复时重新计时。仍由房间线程串行操作世界。[时间契约](server-protocol.md)
- `RoomLatencyProbe` 只管理探测的单调时间、往返值和上行估计。会话仍持有连接代次、请求、序号、基线和恢复。TCP 发送队列继续沿用原有高水位告警与交付语义。
- `SandboxApplication` 在页面和预制体就绪后才允许开局。启动失败会清理本次资源，显示错误并允许重试。显式重试会重新读取资源目录。验收在隔离工程中移除 Sphere 地址，检查 Box 的租约已经释放，再恢复目录并重试。另覆盖 Core 初始化故障、UI 拒绝重复打开、切换场景和退出重进。
- GridGame 与 PhysicsSandbox 的命令行验收入口仅在 Editor 或带 `AINATIVE_ACCEPTANCE` 的构建中编译。普通 Player 对照采用相同桌面构建脚本，在隔离副本只去掉这次构建的额外符号，检查 IL2CPP 元数据中的类型名。

## 本机验收结果

| 检查 | 结果 |
| --- | --- |
| 无头 | 构建 0 错误、0 警告。引擎 303 项和服务器 414 项全部通过，零跳过。Python 边界、插件、包隔离和清理反例共 10 项通过。只读格式检查 275 个文件，0 个需要更改。 |
| 文件与原生桥 | 115 次真实 CLI 调用通过。原生损坏探针验证 1,422 个截断位置和 1,422 个修改位置，结束时存活世界数为 0。原生线程启动失败探针结束时工作线程、原生分配和世界数均为 0。 |
| 服务器 | 单独复验六进程登录、建房、停止与故障恢复，负载、传输和房间周转三份记录通过脚本核对。该轮重复运行的服务器测试未重复计数。 |
| GridGame | 接通双网关后，两种 Domain Reload 各通过 19 项 PlayMode，另有 2 项退出重入测试。四条单机轨迹均与 CLI 吻合。Editor 和 macOS 双 Player 重连后每局比对 16 个画面状态、13 个 Worker 检查点。 |
| PhysicsSandbox | 两种 Domain Reload 各通过 54 项 PlayMode、28 项 EditMode。均匀步、批量补步及从第 90、91 步恢复共 8 组 CLI 对照通过。单机 IL2CPP 退出后世界数为 0，四人联机在第 300～420 步的 41 个共同快照一致，完成重连、结算和停止。 |
| 普通包 | 两个 IL2CPP 验收包合计包含 9 个验收类型，去掉构建符号的普通包中都未检出。这次对照在最后的资源目录重试和压测高度断言调整前完成。 |

### 复验记录

一次关闭 Domain Reload 的运行在 Editor 的 Enlighten 线程崩溃，没有产生完整结果。随后用独立副本跑完两种配置，尚未确定首次崩溃的原因。另一次满场压测的额外跳跃最高只到 0.962 米，未达到原固定门槛。更新判据后普通开局与满场基准均完成四人重连、结算和快照一致性检查。普通开局仍检查超过 1 米，压测在 60 个中立物可能限制高度时检查服务端更新冷却、进入冷却且球心比点击前升高超过 1 厘米。此项只改变验收条件，不改跳跃规则。

`dotnet format` 仍有既有的项目引用元数据加载警告，GridGame 的 `GridRemoteController.cs` 存在既有的 CS8604 警告。

## 分配与诊断成本

Jolt 每个世界保留私有的刚体与接触读回数组。无接触时使用空结果，已交给表现或预测的历史帧仍独立持有。后台线程和原生分配不计入下表。

| 刚体 | .NET 修改前 | .NET 修改后 | Unity Editor 的 30 步 GC.Alloc 事件 |
| --- | ---: | ---: | ---: |
| 17 | 4,413 B/步 | 2,989 B/步 | 1,449 |
| 77 | 16,941 B/步 | 11,677 B/步 | 5,049 |

.NET Release 只测 `ArenaHost.AdvanceTick` 所在线程。四席位、种子 42、两个物理线程，掉落间隔 10 步、每批上限 12，中立物上限分别为 0 和 60。预热 250 步后取 600 步分配差值，两组交替测两轮。Editor 端用 `ProfilerRecorder` 采集同一线程上的分配事件，另设阳性对照。该环境的线程分配字节计数不可用，事件数不能换算为 Player 字节数。

将 `examples/data/physics.commands.json` 末尾追加 960 次 `advance`，共 1,200 步、1,204 个操作。使用 Release Runner、种子 42 各执行两次，均未指定输出文件。下表统计 stdout 的字节数和 macOS `/usr/bin/time -l` 的进程峰值常驻内存。四种模式的最后状态摘要一致。

| `run --trace` | stdout 字节 | 两次峰值常驻内存 |
| --- | ---: | ---: |
| `full`，默认 | 14,916,825 | 271.6～276.6 MiB |
| `digest` | 252,438 | 75.7～76.1 MiB |
| `interval:60` | 345,578 | 71.6～76.8 MiB |
| `tail:8` | 167,272 | 69.2～75.5 MiB |

每种模式都执行状态校验。需要逐步重放或跨宿主比较时继续使用完整 v2 回放。定位首次偏差可用摘要，保留恢复点可用周期快照，只需要最近的可信操作可用尾部记录。[字段及续跑方法](framework-v2.md#cli-和比较语义)

### 四人 IL2CPP 延迟测量

同一台 Mac 启动四个独立 Player，每个客户端跳跃 20 次。共 80 次跳跃全部具备可见运动、预测位置与权威采样。时间列只统计场上有 60 个中立物时每个渲染帧的预测 CPU 时间，最大重算步数取整个采样窗口。

| 模拟条件 | 跳跃次数 | 预测 P95 | 预测 P99 | 单帧最多重算 |
| --- | ---: | ---: | ---: | ---: |
| 直连，两名玩家 | 40 | 0.0848 ms | 0.1862 ms | 2 步 |
| 上行 60 ms、下行 80 ms | 20 | 0.0828 ms | 0.1653 ms | 12 步 |
| 下行 350 ms、抖动 ±30 ms | 20 | 0.0840 ms | 0.1595 ms | 26 步 |

高延迟下单帧可能集中重算，下一轮应对照目标设备的整帧预算。本次保留原有预测预算和回算窗口。

## 复现与验收

从仓库根目录运行，证据目录和运行名需为新值。桌面环境需安装对应的 Editor、Unity CLI、原生编译工具链和 IL2CPP 支持。

```sh
python scripts/check_architecture.py
python -m unittest discover -s scripts -p 'test_check_architecture.py'
python -m unittest discover -s scripts -p 'test_unity_*.py'
python scripts/build_native.py
dotnet restore --locked-mode
dotnet build --no-restore
dotnet test --no-build --no-restore
dotnet format --verify-no-changes --no-restore
python scripts/verify_v2.py --output TestResults/v2-check
python scripts/server/verify_server.py --no-build --run-id server-check
python scripts/server/verify_unity.py --run-id grid-editor-check
python scripts/unity_physics.py verify --output TestResults/physics-check
python scripts/server/verify_remote_clients.py --clients macos --run-id grid-player-check
python scripts/server/verify_physics_clients.py --arena --run-id arena-check
python scripts/server/verify_physics_clients.py --arena-benchmark --run-id prediction-check
python scripts/server/compare_arena_prediction.py TestResults/server/prediction-check --output TestResults/prediction.json
```

Windows 上将 GridGame 的 `--clients macos` 换成 `--clients il2cpp`。球赛预测汇总以四个 Player 的逐帧记录和服务端权威采样为依据，分别计算直连、上下行延迟、下行抖动三组的预测 CPU 时间 P95、P99 和单帧最大步数。计时仅覆盖预测逻辑，完整渲染帧耗时与设备上限需要另测。

## CI 启用条件

[无头工作流](../.github/workflows/build.yml)在 Windows 和 Linux 加入项目、Unity 运行时显式引用和原生清单反例检查。改动边界时同步审查 [check_architecture.py](../scripts/check_architecture.py) 中的直接依赖。

[Unity 工作流](../.github/workflows/unity.yml)仅在 `main` 且仓库变量 `UNITY_CI_ENABLED=true` 时运行。执行机标签为 `self-hosted`、`Windows`、`X64`、`unity-6000.3.23f1`。需可交互的已登录图形桌面、匹配且已授权的 Editor、Windows IL2CPP 模块、Unity CLI、PowerShell 7、CMake、Ninja 和 Visual Studio C++ 工具链。执行账户需能在工作盘根目录创建短路径隔离工程。

- 主线相关代码推送会运行双 Domain Reload、GridGame 双网关、PhysicsSandbox 回放对照、UI、Network 和 Assets 验收。
- 手动运行可选择 `players`，增加两款游戏的 Windows IL2CPP、截图、多人重连与预测测量。
- 每周六北京时间 03:00 运行含 Player 在内的矩阵，追加服务端六进程故障恢复、负载和房间周转检查。证据保留七天，结束时移除本次创建的隔离文件夹。

本次只在本机解析工作流并运行适用的检查。Windows 自托管机、远端 GitHub Actions、Linux 平台比较、Android 真机和长时间生产负载均未在本轮验证。
