# 当前验收总索引

[架构整改前构建与测试基线](architecture-baseline.md)记录 2026-12-16 主线 `dc46c19` 的 macOS arm64 本机结果、格式检查警告和未覆盖平台。下文各模块的历史结论仍按原提交与环境读取。

[第 02 批代码整改与基线对照](architecture-batch-02.md)记录通用房间故障、快照与回放隔离、球赛诊断以及独立审查后的回归结果。

[第 03 批代码整改与基线对照](architecture-batch-03.md)记录两条 Unity 宿主路径、异步关闭、资源池及服务端故障验证。AssetsDemo 扩展 EditMode 的 27 项既有失败和 Editor 串行复验另列。

[第 04 批代码整改与基线对照](architecture-batch-04.md)记录稳定依赖排序、应用装配、两种域重载与档案偏好隔离的实测结果。

[第 05 批代码整改与基线对照](architecture-batch-05.md)记录模板拆分、程序集与插件部署、生成游戏的 Runner 和 Unity 对照，以及独立审查后的复验。

[第 06 批代码整改与基线对照](architecture-batch-06.md)记录棋盘读档、球赛试调与跳跃、Player 隔离和生成工程复验。

[第 07 批代码整改与基线对照](architecture-batch-07.md)记录 FSM、房间回执、回调测量、输入、3C 和模板升级，以及对第六批的逐项比较。

[第 08 批和架构最终验收](architecture-batch-08.md)给出设计、代码和工程验证结论。覆盖范围以该批的实际工作区指纹、平台和[未解决项](architecture-batch-08.md#平台证据与未解决项)为准。历史记录继续按各自被测版本解释。

[AssetsDemo 第一轮复验](assets-shader-auto-collection.md#2026-12-17-macos-metal-复验)与[第二轮稳定性记录](assets-shader-auto-collection.md#第二轮工程稳定性复验)按各自范围读取。macOS 冷导入路径对照、生产资源释放和强退验证已完成。两种域重载各通过 114 项 EditMode、71 项 PlayMode、6 项收集测试。两后端共 28 项新增生命周期检查通过。[第二轮实测摘要](evidence/assets-shader-auto-collection/2026-12-17-stability-02.json)

[第三轮 macOS Player 预验收](assets-metal-player.md)完成 ARM64 IL2CPP 普通版交互、专项版渲染、120 轮混合循环、退出和重启对照。正常重启没有集合累积。持续强退有内存成本，Editor 首次出现一次未定位的回收失败。全新副本复验通过。[第三轮机器记录](evidence/assets-shader-auto-collection/2026-12-17-stability-03.json)

[第四轮资源回收专项](assets-metal-reclamation.md)复现了异步加载请求终结前扫描的残留，12 项收集和 32 项生命周期检查通过。严格匹配复查发现第三轮合并包缺失变体，历史长测仅作资源诊断。默认部署与单独实录对照通过本机专项验证。多次卸载后重新预热出现原生对象增长，正式发布暂缓。[第四轮机器记录](evidence/assets-shader-auto-collection/2026-12-17-stability-04.json)

[第五轮原生内存专项](assets-metal-native.md)完成合并候选与 URP 目标管线对齐。两种域重载和两种构建后端的四包严格匹配通过。最终 SBP 包完成 1,440 轮，累计有效循环 7,550.59 秒，零缺失。期间发生系统睡眠和唤醒。定位到工作线程自动释放池中的 Metal 相关对象增长，复用批次能减少重复创建。原生内存未见平台期，维持暂缓发布。[第五轮机器记录](evidence/assets-shader-auto-collection/2026-12-17-stability-05.json)

[第六轮 Metal 预热复用与补丁对照](assets-metal-reuse.md)在同一台 M4 Pro 上完成 23f1、31f1 各两组连续两小时长测，每组 6,001 次请求。23f1 持有与重载组物理占用分别增加 8.17、122.67 MiB。31f1 重载组增加 4.97 MiB，原生数组数量仍上升。9f1 读取空集合，未进入长测。未覆盖第二台设备，正式发布暂缓。[第六轮机器记录](evidence/assets-shader-auto-collection/2026-12-18-stability-06.json)

[Unity 6000.3.31f1 工程升级](unity-6000.3.31f1.md)记录五个示例、单机模板和 CI 的版本切换、macOS 回归及待验证平台。第六轮及以前的验收按各自原版本读取。

[主线存档合入后的 P2-07 Mac 复验](p2-07-macos.md)覆盖双域重载、真实网关、原生 Player、满盘与进程恢复。发布证据仍不完整。[机器记录](evidence/p2-07-macos-2026-12-21.json)

[P2-07 同提交 Windows 图形验收](p2-07-windows.md)在主线 `1835511` 上覆盖双域重载、D3D11 严格匹配、两款游戏的 IL2CPP Player、双网关重连、四人压测和存档 Player。64 点发布 P95 为 273.49 毫秒，超出观察目标。仍缺 Windows 四项存档设备记录。[机器记录](evidence/p2-07-windows-2026-12-22.json)

[Mac 存档增量发布优化](save-publish-macos.md)覆盖同机三轮对照、发布阶段计时和完整性回归。[机器记录](evidence/save-publish-macos-2026-12-21.json)

[Mac 存档周期维护复验](save-maintenance-macos.md)覆盖 64 点、默认每十次更新维护一次的三轮实测。总体发布 P95 为 343.70 毫秒，超过观察目标。[机器记录](evidence/save-maintenance-macos-2026-12-21.json) · [逐笔数据](evidence/save-maintenance-macos-2026-12-21.csv)

[Mac 存档周期维护优化](save-maintenance-optimized-macos.md)覆盖三代校验分段计时、1,200 次发布和完整性复验。64 点默认维护下的整体发布 P95 为 201.92 毫秒。[机器记录](evidence/save-maintenance-optimized-macos-2026-12-21.json) · [逐笔数据](evidence/save-maintenance-optimized-macos-2026-12-21.csv)

[Mac 普通 IL2CPP Player 满盘验收](save-disk-full-macos.md)在 `af37ef2` 上验证原提交保护和释放空间后重试。当时 Release 仅接受 Mac 的 player 和 disk-full。[机器记录](evidence/save-disk-full-macos-2026-12-21/summary.json)

[Mac 普通包发奖与恢复](save-awards-macos.md)在 `3a43af1` 上核对强退重启、真实系统睡眠唤醒及再次读旧点。两条路径均只入账一次。同包复验满盘，四项 Mac 设备记录获 Release 接受。仍缺同提交 Windows 基线。[机器记录](evidence/save-awards-macos-2026-12-21/summary.json)

[Mac 存档一小时长测](save-soak-macos.md)在 `faf2d67` 的单个验收进程完成 16,370 笔发布。64 点全程 P95 为 205.74 毫秒，托管堆已用量中位数稳定，进程物理占用末段小幅上移。[机器记录](evidence/save-soak-macos-2026-12-21/summary.json) · [分钟趋势](evidence/save-soak-macos-2026-12-21/trend.svg)

[Mac 存档周期性尖峰对照](save-spikes-macos.md)在 `2b18ac8` 同一验收包完成两轮一小时。后台应用运行时 72,620 笔发布 P95 为 42.78 毫秒、11 笔超过 250 毫秒。退出后 73,300 笔 P95 为 42.63 毫秒、无超过 250 毫秒的发布。[运行时记录](evidence/save-spikes-macos-2026-12-21/hour/summary.json) · [退出后记录](evidence/save-spikes-macos-2026-12-21/control/summary.json) · [分钟趋势](evidence/save-spikes-macos-2026-12-21/trend.svg)

[Mac 可控后台压力复验](save-pressure-macos.md)用 `ef8064c` 的 64 点验收包与 `26046d1` 控制器核对每次 33.75 GiB 复制。两组各 1,200 笔，后台进程继承启动级别时有 4 笔超过 250 毫秒，Utility 组为 0。正式存储实现与其他应用的调度未改动。[机器记录](evidence/save-pressure-macos-2026-12-22/comparison.json)

[配置构建与运行时验收](configuration.md#验收)

[玩家存档复验与 Windows 实测基线](save.md#12-回归与发布报告) · [按目标平台检查发布证据](save-tools.md#分平台发布判定)

[客户端本地化](localization.md#验收)记录初版与用法。[扩展验收](localization-acceptance.md)覆盖两款示例、离线启动、同局刷新、审核、模型模拟、阿语画面与规模测试。

第四阶段 Input 的两款游戏、回放层级、改键写回、压力测量与待验设备见[输入工具及验收](input-tools.md)。

[独立游戏与桌面性能验收入口](desktop-baseline.md)

智能体会话见[输入缩减与对局验证](agent-play.md#开发验证)。

独立项目见[模板、Runner 与 Unity 对照验收](game-tools.md#验收范围)。

本页按能力列出实现、对应版本的验收环境与待补证据。复现当前玩法从[项目入口](../README.md)开始，下一轮交付与测量顺序见[工程路线图](roadmap.md)。

2026-12-13 的[固定步、原生桥、诊断与宿主回归](architecture-fixes.md)记录本次 macOS ARM64 工作区的验证结果和复现方法。

## 1. 索引基准与状态含义

整理基线为 2026-12-01 的主线 `af47aed`。该提交的 Windows 与 Linux 无头作业各通过 271 项引擎测试、335 项服务器测试，零失败、零跳过，平台比较作业通过。Unity 验收来自各模块列出的本机记录；本次文档整理复核了代码、工作流及已有报告。[主线 CI 运行](https://github.com/amuroray742-png/ai_native_game_engine/actions/runs/46610416038) · [工作流定义](../.github/workflows/build.yml)

表中日期、提交或源码指纹标识**实际被测版本**。Windows Editor、Player 构建后端、远端无头作业及人工体验分别记录。回归新版本时，按变更影响选择矩阵，并在新记录中说明覆盖范围。

### 2026-12-11 四人球赛延迟波动与往返延迟显示

Windows x64，Unity 6000.3.23f1，IL2CPP。四个客户端完成开局、跳跃、掉线重连和结算，第 300～420 步的 41 份共同快照一致。其中一端在比赛中设置上行 60 ms、下行 80 ms、波动 ±20 ms，一次实测往返为 149 ms，顶部读数与该次探测一致。单机冒烟通过。该版 `GameAssembly.dll` 的 SHA-256 为 `d244ab207bfec31b4698cc4d5b6ffcde5177bff1742c28b1acaf0388e60f8d9d`。

球赛 32 项 PlayMode 测试通过，覆盖大厅滑条、首次测量、过期回复、超时重试和恢复。公共模拟器另通过 1 项 EditMode 测试，用固定时钟和随机样本逐条核对双向波动、最低 0 ms 和交付顺序。[Windows 验收数据](evidence/windows-clients/20261211-arena-network-jitter/summary.json) · [模拟器回归用例](../packages/com.ainative.unity.multiplayer/Tests/RoomLatencySimulatorTests.cs) · [试玩和复验入口](../examples/unity/PhysicsSandbox/README.md#联机球赛)

### 2026-12-11 四人球赛玩家球连续碰撞

Windows 双客户端各加上行 60、下行 80 毫秒。只给玩家球启用 LinearCast 后，高速迎面撞的服务端最大穿入由 29.19 厘米降到 0.57 厘米，画面由 29.19 厘米降到 0.63 厘米。三局临撞拐开均无服务端碰撞或画面相交。[逐局验收记录](evidence/windows-clients/20261211-player-linear-cast/README.md)

### 2026-12-11 四人球赛高速迎面撞与临撞拐开

两台 Windows 客户端各加上行 60、下行 80 毫秒，比较提前追帧前后的接触帧差、间隙、穿入，以及拐开时 B 的画面速度和回拉距离。[验收数据与逐画面记录](evidence/windows-clients/20261211-adaptive-approach/README.md)

### 2026-12-11 四人球赛再次追球

Windows 双客户端让 B 匀速移动，测量 A 分开后再追上时两版的画面速度、播放速度和接触帧差。[速度与接触对照、逐画面记录](evidence/windows-clients/20261211-rechase/README.md)

### 2026-12-10 四人球赛提前显示碰撞

Windows 双客户端对照迎面撞、从后追和贴墙反复推，分别记录渲染接触与 Jolt 接触的帧差、球面间隙和重叠深度。[接触时序与原始轨迹](evidence/windows-clients/20261210-anticipated-contact/README.md)

### 2026-12-10 球赛墙边校正、预测预算与分离过渡

球赛接入公共预测预算和分离播放算法，新游戏联机模板也可配置每个画面帧的预测步数。Windows 验收分别记录两客户端墙边校正前后的单帧位移、最终误差，以及四客户端实际前推和重算的步数。[验收记录与原始轨迹](evidence/windows-clients/20261210-playback-handoff/README.md) · [接入方法](realtime-prediction.md#每个画面帧的预测预算)

### 2026-12-10 公共快照播放器

Windows 双客户端在零模拟延迟、上行 60 毫秒与下行 80 毫秒两种设置下分别完成持续推球和撞后反向，每组两局。两端共 3,735 个连续渲染帧，网络播放帧和 B 球显示帧均无倒退。按服务器运动方向核对，A 画面中的 B 球逆向位移为 0 毫米。静止段的收敛和偏离单独记录。[验收记录与原始轨迹](evidence/windows-clients/20261210-snapshot-playback/README.md) · [公共播放器接入](realtime-prediction.md#按延迟播放权威快照)

### 2026-12-10 服务端目标步输入与 Unity 双向延迟模拟

基于主线 `597801d` 的 Windows x64 验收通过。球赛回归中，同方向、同力度的迟到采样产生 0 步回算。故意漏掉第 3 步的松键后，第 9 步的补发让服务器停止施力，第 1 步的跳跃只触发一次。另用整数世界验证两个席位同时迟到且输入有变化时只恢复一次检查点。[球赛用例](../tests/AiNative.Server.Tests/Game/ArenaRoomGameTests.cs) · [公共队列用例](../tests/AiNative.Server.Tests/Game/TargetStepInputQueueTests.cs)

四个独立的 Windows IL2CPP 客户端完成开局、操控、重连和胜负结算，其中一个通过局内滑条增加上行 60 毫秒、下行 80 毫秒。第 300 至 420 步的 41 份共同快照在四端完全一致。引擎 287 项、服务端 411 项测试全部通过。Unity 6000.3.23f1 在两种 Domain Reload 设置下各通过 37 项 PlayMode、26 项 EditMode 测试。8 组 Unity 与 CLI 的回放对照均一致。本机锁定还原依赖时，将既有的 `NU1903` 保留为告警。[验收数据与源码指纹](evidence/shared-multiplayer/20261210-target-input-latency/summary.json) · [复现命令](../examples/unity/PhysicsSandbox/README.md#验证)

### 2026-12-10 单机与联机统一为球赛

桌面单机通过主菜单开始，一人对三个电脑玩家。CLI 的 `physics-sandbox` 场景与存档采用游戏版本 3。本次在 Windows x64 上通过 287 项引擎测试、406 项服务端测试和 112 次真实 CLI 调用。Unity 6000.3.23f1 开启和关闭 Domain Reload 各通过 36 项 PlayMode、26 项 EditMode 测试，8 组球赛回放与 CLI 逐步吻合。IL2CPP Player 从菜单开局，三个电脑席位有输入，第 300 步掉落 3 个中立物体，退出后 Jolt 世界数为 0，再次开局恢复 5 点生命。四个独立客户端在第 300～420 步收到的 41 个共同快照完全一致，完成重连与胜负结算。Linux 实跑和两系统间的比较留待本版 CI。Windows 锁定还原时将已有的 `NU1903` 保留为告警。[Windows 验收数据](evidence/windows-clients/20261210-arena-only/summary.json) · [复现方法](../examples/unity/PhysicsSandbox/README.md#验证)。下方数据对应各条记录注明的被测版本。已删除源码的链接固定到迁移前的 `3154e12`，便于查阅当时的入口。

### 2026-12-10 四人球赛碰撞分离时的画面回拉

Windows 双客户端在本机直连，各跑两局持续推动和撞后反向。B 被向前推动期间，四局画面累计回退均为 0 毫米。两次过渡途中重碰，重碰首帧的位置跳变均为 0 毫米。[验收口径、原始轨迹与复现方法](evidence/windows-clients/20261210-contact-playback/README.md)

### 2026-12-09 四人球赛调速、同一步校正与接触分离

以 PR #74 的 Windows Player 为对照，两版各跑四个独立客户端和 80 次起跳。新版有 95.3% 的可预测快照沿用原物理世界；四席实际执行 28,659 个正常前推步和 2,983 个补算步。本地和服务端各有 80/80 次在原目标步起跳。三组的每画面帧预测耗时 P95 从 1.08～1.72 毫秒降至 0.24～0.29 毫秒。下行 350 毫秒带抖动时，采样到画面起跳的 P95 从 2.30 升至 18.05 毫秒。[分组实测、原始记录与复验方法](evidence/windows-clients/20261209-paced-prediction/README.md)

该版本通过 Windows Release 的 290 项引擎和 443 项服务端测试，以及 Unity 6000.3.23f1 图形 Editor 的 68 项 PlayMode 测试。新增用例覆盖时钟在延迟突变时逐渐加减速、同位置但速度改变时触发补算、三球接触链、分离中途重碰，以及自定义曲线在两个运动位置之间的实际权重。

### 2026-12-09 四人球赛本机按输入目标步起跳

在同一 Windows x64 主机上顺序运行旧、新 IL2CPP Player，每版四个客户端、每席 20 次起跳，使用同一版本的服务端、种子 42 和三组网络设置。两版服务端各将 80/80 次起跳归入输入目标步。客户端首次预测恰好落在目标步的次数从 2/80 增至 80/80。两版各有 41 份共同快照逐份一致，断线重连和终局均通过。

| 网络条件 | 起跳画面延迟 P95（毫秒，旧 → 新） | 每次起跳的同一步位置误差峰值 P95（毫米，旧 → 新） | 每画面帧预测耗时 P95（毫秒，旧 → 新） |
| --- | ---: | ---: | ---: |
| 本机直连 | 3.76 → 2.91 | 191.58 → 0.044 | 0.005 → 1.002 |
| 上行 60 ms、下行 80 ms | 4.40 → 1.68 | 97.19 → 0.031 | 0.007 → 1.315 |
| 下行 350 ms，抖动 ±30 ms | 3.45 → 1.63 | 191.58 → <0.001 | 0.128 → 1.187 |

场上有 60 个中立物时，新版三组每帧预测耗时 P95 分别为 1.057、1.390、1.194 毫秒。两场采样期间服务端分别补算 28 和 26 步。这是按相同按键脚本实跑的两局，各自的消息到达时刻会有变化。Android 本地预测留待下一阶段。[测量口径、版本指纹与原始记录](evidence/windows-clients/20261209-target-prediction/README.md) · [玩法接入](realtime-prediction.md#四人球赛按目标步预测)

Windows x64 Release 通过 290 项引擎测试和 442 项服务端测试。Unity 6000.3.23f1 图形 Editor 的 65 项 PlayMode 测试全部通过，包含输入预约在第 55、60 步的边界用例。首次用 batchmode 运行时，旧有的存档恢复截图用例等待截图超时；按项目的图形 Editor 方式重跑后，两张截图均已生成。原始采样包解压后重新统计，逐字节复现了归档的对照结果。

### 2026-12-09 球赛视角、跳跃和单人陪测

基于 `b03b637` 的本地工作区。Windows x64 Release 通过 290 项引擎测试、441 项服务端测试，Unity 6000.3.23f1 通过 64 项 PlayMode 测试，均为零失败、零跳过。迟到的跳跃与准时输入产生相同的完整快照。第 16 步跳起，冷却期内的重复输入没有延长冷却，第 316 步可再次起跳。PlayMode 检查了转向与跳跃共用一条输入、后续摇杆帧不携带跳跃。[服务端回算测试](../tests/AiNative.Server.Tests/Game/ArenaRoomGameTests.cs) · [Unity 输入测试](https://github.com/amuroray742-png/ai_native_game_engine/blob/3154e126ac4ecad16afc9f25930590d8062d26eb/examples/unity/PhysicsSandbox/Assets/PlayTests/SandboxPredictionPlayTests.cs)

`arena-controls-final` 运行使用四个独立的 Windows IL2CPP Player 和两个网关。客户端在局内将上行调到 60 ms、下行调到 80 ms，点击跳跃后收到球心高度超过 1 米的权威快照；开启随机操作后观察到非零摇杆，关闭后收到零摇杆。第 300～420 步的 41 份共同快照逐份一致，单客户端断线重连和终局检查通过。截图可见 52° 斜视、四个 3×3 洞口、跳跃按钮和网络延迟入口。Player 的 `GameAssembly.dll` SHA-256 为 `23ce663489d0357f5084ddfcd60d93bafce41aa23e84056a12ce212397860591`。[四客户端驱动](../examples/unity/PhysicsSandbox/Assets/Play/ArenaClientSmoke.cs) · [试玩与复验](../examples/unity/PhysicsSandbox/README.md#联机球赛)

Android ARM64 IL2CPP APK 构建通过，两个资源包的 SHA-256 与 Android 资源目录一致。APK 的 SHA-256 为 `3474d0c5c36cbb842c2d5dfbba8bf23d364285bc46e37d07e6ad4832cd5666fd`，真机触屏体验待实测。

加入帧号后，`arena-frame-hud` 用四个 Windows IL2CPP 客户端验证了空闲与重连后数字继续更新，胜负确定后两个数字停在同一步。截图中客户端为 425 帧，最近收到的服务端快照为 426 帧。四端第 300～420 步的 41 份共同快照一致。Unity PlayMode 64 项通过，其中预测用例在服务端快照为第 0 帧时读到了本机预测的第 3 帧。该版 Windows `GameAssembly.dll` SHA-256 为 `97693ccf435c75226d38bc941cfea9722fa526902f503531c8136ff6785c3a51`。Android ARM64 APK 构建通过，SHA-256 为 `303c2e9f8e21628623343440e00308576e9222b62e0caa69b9e064a2c4d4cf76`，真机显示待验。[帧号说明](../examples/unity/PhysicsSandbox/README.md#联机球赛)

`arena-frame-delta` 用四个 Windows IL2CPP 客户端复验帧差显示。对局截图中客户端 426 帧、已收服务端 429 帧，界面显示 `-3`。重连后数字继续更新，终局帧差为 `0`。Android ARM64 APK 构建通过，真机显示待验。[四客户端验收用例](../examples/unity/PhysicsSandbox/Assets/Play/ArenaClientSmoke.cs)

`arena-input-target-final` 用四个 Windows IL2CPP 客户端和独立构建的服务端验证了输入目标帧。截图中客户端画面为 468 帧，已收服务端快照为 471 帧，输入目标为 475 帧，两个差值分别是 `-3` 和 `+4`。重连后目标继续更新，终局显示 `—`。14 项输入相关 .NET 测试和 64 项 Unity PlayMode 测试全部通过。PlayMode 对照了跳跃和紧接着转向的两条命令，两次预览值都等于命令携带的目标帧。Android ARM64 APK 构建通过，真机显示待验。[输入测试](https://github.com/amuroray742-png/ai_native_game_engine/blob/3154e126ac4ecad16afc9f25930590d8062d26eb/examples/unity/PhysicsSandbox/Assets/PlayTests/SandboxPredictionPlayTests.cs)

### 2026-12-09 PhysicsSandbox 四人联机球赛

工作区基于 `07c23d9`，本次验收源码为 `42038da`。Windows x64 Release 通过 290 项引擎测试和 440 项服务端测试，Unity 6000.3.23f1 通过 64 项 PlayMode 测试，均为零失败、零跳过。

- **物理与掉落。** 真实 Jolt 场地验证了四席独立施力、松手后的惯性、五次落洞淘汰和同一步最后两球落洞平局。第 300 步首次掉落。四个玩家球在场时仍能容纳 60 个中立物，空位不足会截断当批数量，落洞销毁后下批能补位。恢复检查点后，掉落和碰撞结果可重现。[物理规则测试](../tests/AiNative.Tests/ArenaSimulationTests.cs)
- **迟到转向。** 用例将回看窗口设为 1 秒。第 800 步已显示最后一条生命耗尽，第 801 步才收到目标为第 756 步的反向输入。回算后恢复一条生命，比赛继续，第 866 步整份快照与准时收到转向的房间完全相同。另一组用例跨过随机掉落步回算，并检查与服务器预测一致的迟到输入没有引发回算。默认窗口仍为 400 毫秒。[服务端回算测试](../tests/AiNative.Server.Tests/Game/ArenaRoomGameTests.cs)
- **四个 Windows 客户端。** 四个独立的 x64 IL2CPP Player 通过两个网关进入同一局。各自移动并松手，一端断线期间其余三端继续推进，重连后控制原球。第 300～420 步共 41 份共同快照逐份一致，末帧 SHA-256 为 `d65bc67e975a81759547131775441b946b57008e8417991f222494efb0c0d663`。最后由 1P 获胜，六个服务进程正常停止。本次运行名为 `arena-final-four`，Player 的 `GameAssembly.dll` SHA-256 为 `98a9dee6bd32376c6064e3abd616e17406b7833d3aaee341a42b88c321712a4d`。[四客户端复验方法](../examples/unity/PhysicsSandbox/README.md#windows-四客户端球赛验证)
- **Android。** 已生成 ARM64 IL2CPP 联机 APK，确认联网权限、启动入口、Android 资源目录以及两个资源包的大小和 SHA-256。APK 的 SHA-256 为 `94d27aaf42bb8656991bfeaf171ce788510afcd8fe85e633f71160ae585982b2`。PlayMode 在模拟 APK 目录结构中加载了球场界面和刚体资源。本机没有连接真机，模拟器缺少硬件加速驱动，纯软件模式在启动中退出，Android 设备上的启动和触屏手感待实测。[构建与试玩](../examples/unity/PhysicsSandbox/README.md#android-球赛) · [打包资源测试](../examples/unity/PhysicsSandbox/Assets/PlayTests/ArenaPackagedAssetsTests.cs)

### 2026-12-09 持续按键补发与松手确认

本次工作区基于 `d4e675f`。60 Hz 的用例在第 1 步同时按住前进并推一次球，第 7 步只补发前进。第 9 步的松手帧被故意丢弃，第 15 步的全零帧让服务器停止前进。延迟到第 22 步才交付该帧的成功回执，期间第 21 步又发了一次全零，确认后直到第 40 步均无操作消息。全过程只执行了一次推球。[输入包、服务器位移与推力次数断言](../tests/AiNative.Tests/ButtonInputSenderTests.cs)

另有一组用真实 Jolt 沙盒房间丢弃第 3 步的松手输入，第 9 步收到补发后，箱子的最终位姿和速度与准时在第 9 步停止持续施力的对照逐项一致。Unity PlayMode 用 3 步间隔读取现场状态，覆盖漏掉松键通知、空帧遭拒后继续补发、稍早的空帧获确认后停发，以及同一个键的目标改变。[Jolt 房间用例](https://github.com/amuroray742-png/ai_native_game_engine/blob/3154e126ac4ecad16afc9f25930590d8062d26eb/tests/AiNative.Server.Tests/Game/SandboxInputFrameTests.cs) · [Unity 实际发包用例](https://github.com/amuroray742-png/ai_native_game_engine/blob/3154e126ac4ecad16afc9f25930590d8062d26eb/examples/unity/PhysicsSandbox/Assets/PlayTests/SandboxPredictionPlayTests.cs)

Windows x64 Release 通过 282 项引擎测试和 424 项服务端测试，Unity 6000.3.23f1 通过 44 项沙盒 PlayMode 测试。Windows x64 IL2CPP 双客户端在 `sandbox-button-refresh-20261209` 运行中到达第 376 步，权威状态一致，两端位置误差为零。重连、第二局及服务停机通过。`GameAssembly.dll` 的 SHA-256 为 `beb470f7ffc348c10a7df1cfcb5deab11f07c012f1f3c74bd90a9b75510b0e70`。[双客户端复验方法](https://github.com/amuroray742-png/ai_native_game_engine/blob/3154e126ac4ecad16afc9f25930590d8062d26eb/examples/unity/PhysicsSandbox/README.md#windows-双客户端验证)

### 2026-12-08 物理沙盒按目标步推箱子

Windows x64 Release、Jolt、60 Hz，同一个动态箱子，每组按 X 推 8 次。旧版运行主线 `8a02981`，在回算返回处增加计数。新版运行该提交上的本次工作区。两组使用同样的点击步和到包步，每 3 步发布快照，下行 2 步，客户端根据 5 步估计往返时间预约执行，额外留 2 步。点击时刻取样到服务器实际施力并结算为止，不含回执下行。

| 模拟上行 | 旧版共回算 | 新版共回算 | 旧版平均点击到生效（物理步换算） | 新版平均点击到生效（物理步换算） |
| --- | ---: | ---: | ---: | ---: |
| 稳定 50 ms | 44 步 | 0 步 | 50.0 ms | 83.3 ms |
| 波动 50–133 ms | 55 步 | 9 步 | 72.9 ms | 95.8 ms |

同进程用单调时钟从点击采样量到结算回调，稳定组平均 54.12 → 83.98 ms，波动组平均 74.03 → 96.30 ms。该对照在新版代码上同时运行旧格式和目标步格式。另从原主线独立跑旧格式，稳定组和波动组分别回算 44、55 步，每次施力所在的步都与同进程旧格式一致。毫秒实测会随 Windows 调度有所波动。

波动组 8 次上行耗时依次为 3、3、8、3、4、8、3、3 步。新版两次最慢的输入都在点击后第 8 步生效，与旧版相同。回算数只统计以前已经算过、这次重新执行的物理步，包含从检查点恢复后必须重跑的步。两席同时输入、迟到但与预测相同、同一帧多个按键、持续键松开及目标无效均有单独用例。[可复现的对照测试](https://github.com/amuroray742-png/ai_native_game_engine/blob/3154e126ac4ecad16afc9f25930590d8062d26eb/tests/AiNative.Server.Tests/Game/SandboxInputFrameTests.cs) · [输入时钟与按键约定](realtime-prediction.md)

Windows 上 `dotnet test AiNative.sln -c Release --no-restore` 通过 279 项引擎测试和 423 项服务端测试，零失败、零跳过。Unity 6000.3.23f1 通过沙盒 43 项 PlayMode 测试，含同一次采样按两键只发一个目标步命令。Windows x64 IL2CPP、Direct3D 11 双客户端运行 `sandbox-input-frames-release`，两端在第 254 步的权威状态一致，位置误差均为零。另一段测试把模拟上行从 350 ms 突增到 500 ms，输入比目标步晚到 9 步，另一端收到修订并显示后续箱子运动。单机、重连、第二局及服务停机通过。`GameAssembly.dll` 的 SHA-256 为 `6062360123ae07432140dade256e8d67cd2c4d0f994b0655315ffcf4887b6fbe`。[Unity 测试](https://github.com/amuroray742-png/ai_native_game_engine/blob/3154e126ac4ecad16afc9f25930590d8062d26eb/examples/unity/PhysicsSandbox/Assets/PlayTests/SandboxPredictionPlayTests.cs) · [双客户端复验](https://github.com/amuroray742-png/ai_native_game_engine/blob/3154e126ac4ecad16afc9f25930590d8062d26eb/examples/unity/PhysicsSandbox/README.md#windows-双客户端验证)

### 2026-12-08 客户端预测与房间回算独立开关

基于 `487f8ce` 的 Windows x64 工作区，用同一笔第 1 步点击、第 8 步到达的推球测试四种组合。预测开启时球在回执前移动。窗口为零时推力在第 8 步执行，窗口为 400 毫秒时补到第 1 步。四组各收到一次回执，最终物理状态分别与对应的按时执行对照一致。另用两个先后分配的房间核对设置在分配时固定。[四组合对照](https://github.com/amuroray742-png/ai_native_game_engine/blob/3154e126ac4ecad16afc9f25930590d8062d26eb/tests/AiNative.Server.Tests/Game/SandboxRollbackTests.cs) · [房间配置隔离](../tests/AiNative.Server.Tests/Game/RealtimeRoomLifecycleTests.cs)

Unity 6000.3.23f1 的 41 项沙盒 PlayMode 用例全部通过。真实对局菜单可以在推球等待回执时关、开预测。最新快照已包含第一笔推球和另一个箱子的移动时，恢复预测保留该移动，并只重放剩余输入。新游戏模板的联机运行时脚本另用该 Editor 的 C# 编译器和项目程序集编译通过。[Unity 切换与回执测试](https://github.com/amuroray742-png/ai_native_game_engine/blob/3154e126ac4ecad16afc9f25930590d8062d26eb/examples/unity/PhysicsSandbox/Assets/PlayTests/SandboxPredictionPlayTests.cs)

Windows 上 `dotnet test AiNative.sln --no-restore` 通过 279 项引擎测试和 410 项服务端测试。用 `python scripts/server/verify_physics_clients.py --prediction --run-id sandbox-switches-20261208` 重新构建 Windows x64 IL2CPP Player，默认窗口下两个独立客户端在第 361 步取得相同权威状态，双方位置误差均为零。重连、第二个房间和服务停机通过。该次 `GameAssembly.dll` 的 SHA-256 为 `1723396e1c9f322dbbf6e366e94511f4c8379d9d9a252a524914f18ec410dc95`。[双客户端复现步骤](https://github.com/amuroray742-png/ai_native_game_engine/blob/3154e126ac4ecad16afc9f25930590d8062d26eb/examples/unity/PhysicsSandbox/README.md#windows-双客户端验证)

Windows x64 Release 对比了 `487f8ce` 的原沙盒历史和本次公共组件。场景为 64 个动态球、60 步窗口、检查点间隔 6 步，第 84 步收到第 24 步的推力。先预热一次，再交替运行两种实现各 10 次。双方都从第 18 步检查点重放 66 步，保留 11 个检查点，物理状态字节合计 156,783（仅计物理载荷），发布的 6,288 字节世界快照逐字节一致。单次回算耗时原实现平均 4.83 ms、最大 7.51 ms，公共实现平均 4.61 ms、最大 7.22 ms。这些数值对应本机这一固定场景。[沙盒适配](https://github.com/amuroray742-png/ai_native_game_engine/blob/3154e126ac4ecad16afc9f25930590d8062d26eb/examples/server/PhysicsSandbox/AiNative.PhysicsSandbox.Server/SandboxPushHistory.cs) · [公共组件](../src/AiNative.Server.Rooms/FixedStepRollback.cs)

### 2026-12-08 沙盒推球回看与命中改判

基于 `88ed8b1` 的本次工作区在 Windows x64 通过全部 398 项服务端测试。窗口用例覆盖 0、16、17、199、400、1000 毫秒及无效配置。两席房间在第 21 步向双方发布碰撞，第 24 步补入 B 在第 2 步推开箱子的操作。两席随后都读到落空，最终位姿和速度与按时执行一致，A 重发原请求仍取得第 12 步的回执。[窗口与按时执行对照](https://github.com/amuroray742-png/ai_native_game_engine/blob/3154e126ac4ecad16afc9f25930590d8062d26eb/tests/AiNative.Server.Tests/Game/SandboxRollbackTests.cs) · [两席命中改判用例](https://github.com/amuroray742-png/ai_native_game_engine/blob/3154e126ac4ecad16afc9f25930590d8062d26eb/tests/AiNative.Server.Tests/Game/SandboxRoomTests.cs)

另用默认 400 毫秒配置执行 `python scripts/server/verify_physics_clients.py --prediction --run-id sandbox-rewind-20261208`。Unity 6000.3.23f1 重新构建 Windows x64 IL2CPP Player，两端在模拟延迟下推球，最终同在第 365 步，位置误差为零。单机存读档、联机重连与第二局通过。该次 Player 的 `GameAssembly.dll` SHA-256 为 `065558ce47260a0bcb65198a59964581e459af3c9eda899576c5c6fc83ef548f`。[双客户端复现步骤](https://github.com/amuroray742-png/ai_native_game_engine/blob/3154e126ac4ecad16afc9f25930590d8062d26eb/examples/unity/PhysicsSandbox/README.md#windows-双客户端验证)

### 2026-12-08 公共联机能力复验

在 Windows x64 和 Unity 6000.3.23f1 上验证本轮提取。279 项引擎测试、387 项服务器测试全部通过，包含新玩法在一步中自行暂停，以及房间带着未结输入关闭的场景。棋盘的两个 IL2CPP Player 断线恢复后，16 份客户端观察和 13 个 Worker 检查点与 CLI 一致。沙盒在 350 毫秒模拟延迟下双人推球，最终两端都停在第 358 步，位置误差为零。沙盒开启与关闭域重载各通过 55 项 PlayMode 和 26 项 EditMode，10 组 CLI 对照通过。独立生成的游戏通过 3 项 PlayMode 测试。[被测版本、Player 指纹与复现入口](evidence/shared-multiplayer/20261208/summary.json)

### 2026-12-07 Windows 新版复验

主线 `30e1e80` 的 Windows、Linux CI 各通过 278 项引擎测试、376 项服务器测试和 108 次独立 CLI 调用。已核对两平台 TRX 及比较制品，五组回放均为 `HostTracesMatched`。[主线 CI](https://github.com/amuroray742-png/ai_native_game_engine/actions/runs/47300778498)

本机使用 Windows 10 x64、Unity 6000.3.23f1 和 Direct3D 11。GridGame 首轮完成对局后，客人退出时仍访问了已销毁的棋盘。修复后，Windows IL2CPP 单机能结算、返回菜单并再开一局。双 Player 和双独立 Editor 都在断线换网关后完成对局，每轮两端的 16 份棋盘记录和服务器回放的 13 个检查点都与 CLI 相符。双独立 Editor 另修正了首次进入 Play 模式的时机，两侧退出日志均通过异常检查。开启和关闭域重载各通过 18 项 PlayMode，另通过 2 项 EditMode，四组快慢表现轨迹与 CLI 一致。[GridGame 复验入口](../examples/unity/GridGame/README.md) · [被测文件与结果](evidence/windows-clients/20261207/summary.json)

PhysicsSandbox 在 `30e1e80` 上开启和关闭域重载各通过 55 项 PlayMode、26 项 EditMode，10 组轨迹与 CLI 一致。双 Player 首轮发现联机测试读取邀请码文件时与写入方冲突，改为写完后再发布。用同一个修复后 IL2CPP 包执行两轮单机和双人联机，覆盖存读档、运行中及暂停时换网关、交换房主再开局、模拟延迟下随机推球和连续四次推球。两轮双方在同一服务器步的最终位置误差均为零，六个本地服务均正常退出。[Windows 操作步骤及逐帧记录](https://github.com/amuroray742-png/ai_native_game_engine/blob/3154e126ac4ecad16afc9f25930590d8062d26eb/examples/unity/PhysicsSandbox/README.md#windows-双客户端验证)

Unity 结果来自本机自动操作。合并提交的 CI 与本次工作区的 Unity 修复分别保留版本和指纹，本轮未做人工试玩。

### 统一游戏模板与联机房间

2026-12-03，Apple M4 Pro、macOS 26.7.3、Unity 6000.3.23f1 和 .NET SDK 10.0.202。外部游戏的规则从每次加 1 改为加 2 后，Unity 场景、Runner 和服务端演示都算出了新分数。直接创建联机游戏、给定制单机游戏添加联机、换目录递归克隆后执行 `prepare` 三条路径，都各用两个独立 Mac 玩家进程建房、加入、执行操作、离房，再交换房主开第二局。测试同时替换过房间预制体上的建房按钮，并在旧版生成器的原始项目升级后通过了 PlayMode。每组结束后检查了四个本地服务正常关闭。[三条路径的版本、程序指纹和逐玩家结果](evidence/unified-template/20261203/summary.json) · [复验脚本](../scripts/test_generated_room_clients.py)

定制项目从 10 分开始，新增接受数量参数的 Deduct 操作。A、B 依次扣 2 分时，两端都显示 10 → 8 → 6。另用真实网络重复提交 A 的序号 1，服务端返回了相同的第 1 步回执，B 刷新仍为 8。随后 B 用自己的序号 1 扣分，双方在第 2 步看到 6。[网关回执及双方权威快照](evidence/unified-template/20261203/deduct-retry.json)

房间回归检查了四人到齐自动开始、达到最低人数由房主开始、锁定名单、掉线和正式退出、按加入顺序移交房主、初始即结束时保留第 0 步。私牌用例解码了双方实际收到的协议字节。固定步预测另外用两个带延迟的 Mac 客户端验证了球和箱子在回执前移动，并量化了校正效果。[房间测试](../tests/AiNative.Server.Tests/Game/HostedRoomTests.cs) · [双人碰撞实测](evidence/physics-sandbox-macos/20261203/realtime-prediction.json)

本次在 `73c5805` 通过 273 项引擎测试、363 项服务端测试。Mac 通过 3 项基础生成器测试和 6 项功能测试。选装 Jolt 的脚手架矩阵在 `8195dfa`、Ubuntu 24.04.4 x64 容器中通过全部 6 项，容器运行在 Apple Silicon 上。Windows x64 本次未复验。GridGame 双 Mac 玩家对局及 Worker 回放与 CLI 一致，PhysicsSandbox 在两种域重载设置下的 PlayMode、EditMode 和读档续局比较通过。

### PhysicsSandbox 统一菜单与 macOS 双人沙盒

两个 Mac 客户端的自动测试给上行请求增加了 350 毫秒延迟。A 单独推球后，B 收到修订快照时，服务器上的球已移动 6.34 厘米，B 画面里的球在这一帧的位移为 0。约 8 毫秒后 B 看到球动，约 59 毫秒后看到箱子动。Unity PlayMode 另验证了碰撞链平滑追赶、无关物体照常显示，以及另一位玩家接手推球时的本地响应。[程序指纹及实测数据](evidence/physics-sandbox-macos/20261203/observer-catchup.json)

2026-12-03 在同一局打开两个 Mac 客户端人工复测。A 增加 350 毫秒上行延迟，B 直连本地服务器。试玩确认推球和箱子的表现符合预期。

2026-12-03 在 `d0d35e2` 加本次回滚改动的工作区重新构建了 Mac IL2CPP 客户端。双人同时推球、上行额外延迟 350 毫秒时，A 在 99.6 毫秒看到箱子移动，383.7 毫秒收到回执。两人最终停在第 228 步，画面位置与服务器快照的误差均为 0。Unity PlayMode 另验证了球同时撞动两个箱子和三个箱子的连锁碰撞；两次都只给 A 发送过推球前的服务器快照。[被测版本、程序指纹及实测数据](evidence/physics-sandbox-macos/20261203/push-rollback.json) · [服务器回滚及窗口边界](https://github.com/amuroray742-png/ai_native_game_engine/blob/3154e126ac4ecad16afc9f25930590d8062d26eb/docs/realtime-prediction.md#晚到的推球怎样补算)

在 Apple M4 Pro、macOS 26.7.3、Unity 6000.3.23f1 上打包并运行了 arm64 IL2CPP 客户端。交付的应用先从主菜单进入单机，完成暂停、输入、存档、读档和返回。随后打开两个客户端，通过联机界面建房、加入并共同操作物体。房主可以暂停、继续和重开，客人的重开请求被服务器拒绝。分别在运行中和暂停时断开连接并切换网关，双方看到同一份恢复结果。第一局离房后双方回到大厅，原客人建房，原房主加入了第二局。[应用和源码指纹](evidence/physics-sandbox-macos/20261203/summary.json) · [主菜单](evidence/physics-sandbox-macos/20261203/menu.png) · [双人沙盒](evidence/physics-sandbox-macos/20261203/shared-world.png) · [复现步骤](https://github.com/amuroray742-png/ai_native_game_engine/blob/3154e126ac4ecad16afc9f25930590d8062d26eb/examples/unity/PhysicsSandbox/README.md)

2026-12-03 在本机用两个 Mac 客户端人工试玩，确认可以建房、加入，离房后也能再开第二局。

PhysicsSandbox 在开启、关闭 Domain Reload 时各通过 29 项 PlayMode 和 26 项 EditMode 测试，10 组回放与 CLI 逐 Tick 对照通过。本机 .NET 引擎和服务器测试分别通过 273 项和 341 项。共用的联机代码也用 GridGame 双 Editor 和两个 Mac 客户端复测，双方棋盘与 CLI 的 16 份记录、Worker 的 13 个检查点吻合。该轮使用 Mac。其后的 Windows 客户端及 Windows／Linux 无头验证见[12 月 7 日复验](#2026-12-07-windows-新版复验)。

### GridGame 统一菜单与 macOS 客户端

2026-12-02 在 Apple Silicon Mac、Unity 6000.3.23f1 上验证了中文菜单、单机和双人联机。Mac Editor 开启、关闭 Domain Reload 各通过 18 项 PlayMode 检查，另有 2 项 EditMode 检查。四组单机记录各与 CLI 的 16 个检查点一致。两名联机客户端在每轮均完成跨网关恢复和对局。

同一个 arm64、IL2CPP、Metal 的 `.app` 先独立完成移动、攻击、结束回合、重开和返回菜单，再启动两个进程，通过联机 UI 创建和加入房间，在第 1 步断开后换网关重连。双方 16 份棋盘记录和 Worker 回放的 13 个检查点与 CLI 相符。取消离房后可以继续对局，在第二场进行中确认离房后对方收到结束通知。两个客户端正常退出，六个服务均正常停机。输入框由程序填入，UI 按钮用 Unity 事件操作。最终包补充了等待启动画面淡出后再截图的处理，并重新执行了单机和联机验证。后续 Windows 编辑器和客户端结果见[12 月 7 日复验](#2026-12-07-windows-新版复验)。[源码与制品指纹、实测结果](evidence/gridgame-macos/20261202/summary.json) · [菜单截图](evidence/gridgame-macos/20261202/menu.png) · [联机窗口](evidence/gridgame-macos/20261202/lobby.png) · [复现命令](../examples/unity/GridGame/README.md#在-mac-上打包和测试)

同日在 Mac 上复验了胜负后的自动返回。单机显示胜方 3 秒后回到主菜单，可以重新开局。联机双方都看到胜方后自动回到仍保持连接的大厅，随后成功建房、加入第二局。复测还覆盖了对手最后一击时已打开离房确认框，以及在终局断线后重连。两种 Domain Reload 设置各通过 18 项 PlayMode 检查，2 项 EditMode 检查通过。[结算修复的实测记录和客户端指纹](evidence/gridgame-macos/20261202-result-return/summary.json)

### 独立单机游戏模板

2026-12-01 在 Windows、.NET SDK 10.0.202、Unity 6000.3.23f1 验证了 `3462d7d`。从框架仓库外生成游戏，PlayMode 测试向 Main 场景的按钮发送点击，分数从 0 变为 1。只改游戏规则的一行后分数变为 2。将游戏递归克隆到另一路径，按 README 准备 DLL，点击仍得 2。三轮 CLI 的分数、回放与读档续局均符合预期，框架子模块保持干净。迁移使用本地 Git 对象提供被测提交。无头用例已加入 Windows/Linux 工作流，本次结果来自本机。[操作步骤](../templates/singleplayer/README.md) · [仓库迁移测试](../scripts/test_new_game.py) · [场景测试](../templates/singleplayer/Unity/Assets/Tests/ScorePlayTests.cs)

### 可选物理与联机依赖

2026-12-01 在 Windows x64 和 Ubuntu 24.04.3 x64（WSL 1）本机验证了 `7c1f003`。每个平台均通过 5 项脚手架用例和 3 项原模板用例。覆盖四种新建组合、两种添加顺序、PR #54 项目升级、跨目录克隆恢复、冲突重试和写入失败回滚。测试实际推进 Jolt 世界，往返编解码公开 Protobuf 消息，并用游戏 Runner 提供的身份和配置摘要生成并校验本机部署清单。复现命令为 `python scripts/test_game_features.py` 和 `python scripts/test_new_game.py`。[无头矩阵](../scripts/test_game_features.py)

同一提交在 Windows Unity 6000.3.23f1 通过 3 项 PlayMode 检查。本次先将单机规则改为每次加 2，再添加两种依赖。原场景点击后显示 2，Jolt 步进和网络协议往返均通过。运行 `python scripts/verify_game_editor.py <框架仓库外的新目录>` 可在新游戏上复验这三项检查。[Editor 验收](../scripts/verify_game_editor.py)

### GridGame 联机服务器

| 交付 | 实现与已验证范围 | 版本、环境与证据 |
| --- | --- | --- |
| S1 协议与角色基础 | Actor、分帧、双向 TLS、ServerLink、配置、Host 启停 | 2026-11-26 本机 .NET 与独立审计。[S1](server-s1-acceptance.md) |
| S2 Worker 与房间 | 独立 GameWorker、房间专用线程、命令去重、关闭与释放 | 2026-11-29 本机 Worker 子进程和 TLS 测试对端。[S2](server-s2-acceptance.md) |
| S3 身份与目录 | Auth、Lobby 与两个 Worker 分配房间、预留席位和绑定身份；未知结果另用可控时序验证 | 2026-11-30 Windows 四进程。[S3](server-s3-acceptance.md) |
| S4 双网关恢复 | CLI 客户端跨 Gateway 恢复原局，回包丢失后重发命令命中缓存 | 2026-11-30 Windows 六进程。[S4](server-s4-acceptance.md) |
| S5 运维、故障与负载 | 单 Worker 故障隔离、控制链路对账、旧 epoch 拒绝、满容量释放与并发重连 | 2026-11-30 Windows 本机六进程，短时负载使用 JSON v1。[S5](server-s5-acceptance.md) · [历史性能基线](server-s5-performance.md) |
| S6 Unity 联机 | 双客户端完成对局，换网关后棋盘与 Worker、CLI 回放一致，单机回归通过 | 2026-11-30 Windows Editor，含 Multiplayer Play Mode 双进程。[S6](server-s6-acceptance.md) |
| Protobuf v2 迁移 | 公开、内部与玩法三份 schema；双 Editor 和双 IL2CPP Player 跨网关恢复，每局核对 16 份棋盘和 13 个 Worker 回放检查点 | 2026-12-01 Windows x64 回环，Unity 6000.3.23f1。公开帧编解码测量及重连小样本见[迁移验收](server-protobuf-acceptance.md)，被测 DLL、Player 和 schema 见[机器摘要](evidence/server-protobuf/summary.json) |

部署与玩家操作见[本机六进程](../examples/server/GridGame/README.md)，字段、序号及版本升级规则见[线协议](server-protocol.md)。2026-12-01 的 Windows 六进程同负载复测完成六对运行、48 次恢复，并分别补测新 CLI 首次及重复登录、入房。详见[实测报告及原始记录](server-protocol-load-comparison.md)。多机与长期容量的启动条件见[路线图](roadmap.md)。

## 2. 模拟内核、物理与 Unity 宿主

| 能力／状态 | 已归档验证范围 | 版本与证据入口 | 未覆盖或待补 |
| --- | --- | --- | --- |
| Core／Hosting／Headless | 在主线无头 CI 验证规则、快照、回放、CLI 及原生损坏探针；2026-11-09 Windows 专项另有故障分类、恢复与编码边界的回归 | [主线 CI](https://github.com/amuroray742-png/ai_native_game_engine/actions/runs/46610416038)、[修复与复现](review-fixes-20261109.md)、[专项指纹](evidence/review-fixes-20261109/summary.json) | 严格恢复仍要求同构建与同环境 |
| ABI 4 托管物理分层：已实现／有历史验收 | 2026-11-04 Windows／Linux CI 各 236 项测试、108 次 CLI，两类原生探针与五组平台比较 | 被测提交 `f746ead912ebb160643c9939e9ce838d11ee344f`；[迁移记录与 CI 41837315399](managed-physics-migration.md) | 原生 Add 内存耗尽回滚未做注入验收；该固定提交结果不替代后续代码验证 |
| GridGame Unity Play：已实现／有历史验收 | 2026-11-10 URP Windows Editor：双 Domain Reload、同域重入、棋盘颜色像素；四条快慢表现轨迹各与 CLI 的 16 检查点一致 | [URP 记录](assets-enhancement-urp.md)及[源码指纹](evidence/assets-enhancement-urp/package-sources.json)；基础契约与历史证据见 [Play 宿主](unity-play-host.md) | Windows IL2CPP Player 已完成人工试玩，见[Windows 人工验收](phase-4-delivery.md#windows-人工验收)。本轮 macOS 菜单与 Player 见[统一入口实测](#gridgame-统一菜单与-macos-客户端) |
| PhysicsSandbox Unity Play：已实现／有历史验收 | 2026-11-10 URP Windows Editor：双重载各 27 项及退出／重入；暂停输入、Tick 90／91 恢复与十组 CLI 比较 | [URP 记录](assets-enhancement-urp.md)及[源码指纹](evidence/assets-enhancement-urp/package-sources.json)；基础场景与通过条件见 [PhysicsSandbox](phase-3-physics-sandbox-unity-plan.md) | Windows IL2CPP Player 已完成暂停、存读档人工试玩，见[Windows 人工验收](phase-4-delivery.md#windows-人工验收)。新菜单和双人沙盒见 [macOS 验收](#physicssandbox-统一菜单与-macos-双人沙盒) |
| UnityCore Audio | 2026-12-02 Windows x64、Unity 6000.3.23f1、FMOD for Unity 2.02.30。独立工程开启和关闭 Domain Reload，各通过两项 PlayMode 测试，Windows x64 Mono Player 同样两项通过、零跳过，覆盖仅注册 IAudio、经接口播放真实 Bank 的音效叠加、音乐换曲与停止、关闭和重启 | [接入与复验](../packages/com.ainative.unitycore.audio/README.md)、[接口重构复验](evidence/unitycore-audio/20261202/interface-registration.json)、[初版记录](evidence/unitycore-audio/20261202/summary.json) | 人工听感、IL2CPP 与其他平台待验 |
| UnityCore Network / NetworkDemo | 2026-11-26 独立 NetworkDemo 在 Windows Editor 双 Domain Reload 各通过 34 项 PlayMode 和 1 项退出重入测试，Windows x64 IL2CPP Player 验证 HTTP 配置、TCP 推送、断开与重连 | [包契约](../packages/com.ainative.unitycore.network/README.md)、[回环与指纹](evidence/unitycore-network/20261126-standalone/summary.json)、[缓冲、队列与关闭的分轮记录](v2-acceptance.md#networkdemo-工程拆分2026-11-26) | 场景限定本机回环，其他平台、公网条件和 Unity CI 待验 |
| UnityCore：已实现／有历史验收 | 2026-11-09 生命周期、取消、关闭、调度及双重载回归；后续日志专项另记；异步关闭与 Assets 的集成还由资源回归覆盖 | [生命周期分轮记录](unitycore-lifecycle.md)、[回归摘要](evidence/unitycore/simplify-20261109/summary.json)、[Assets 集成记录](unitycore-assets.md) | 日志专项不是完整生命周期回归；独立包测试与示例集成不能互相替代 |
| UnityCore UI / UIDemo | 2026-11-16 Windows Mono／IL2CPP 实测加载和退出动画期间关窗；11-17 两后端各 14 组自动交互通过；11-26 独立 UIDemo 双重载共 328 次 Editor 检查通过 | [关窗记录](evidence/unitycore-ui/shutdown-20261116/summary.json)、[Player 构建与结果](evidence/unitycore-ui/merged-players-20261117/summary.json)、[Editor 回归](v2-acceptance.md#networkdemo-工程拆分2026-11-26) | Player 证据限定 Windows x64／D3D11。强杀、设备安全区和其他平台需单独验证 |

恢复与回放要求同构建、同环境及同物理线程配置；跨平台 `compare` 匹配仅证明两份记录相符，不扩大为跨平台快照互通。历史 v2 基线、协议行为映射和旧阶段入口保留在 [v2 验收](v2-acceptance.md)，不作为当前全仓通过声明。

## 3. Assets、构建部署与 Shader

统一环境以各轮记录为准，主要为 Unity 6000.3.23f1、Windows x64、URP 17.3.0、SBP 2.6.2。Builtin 在此指 Bundle 构建后端，不等于 Built-in 渲染管线。

| 能力／状态 | 已归档验证范围 | 版本与证据入口 | 未覆盖或待补 |
| --- | --- | --- | --- |
| Assets 句柄、作用域、共享请求、实例／池／场景：已实现／有历史验收 | 2026-11-10 模式所有权复审：双重载各 96 EditMode／45 PlayMode，SBP Mono／IL2CPP Player；后续资源增强及 Shader 轮次另有回归 | [所有权复审说明](unitycore-assets.md#模式切换所有权复审)、[摘要](evidence/unitycore-assets/mode-ownership-review/summary.json)、[源码指纹](evidence/unitycore-assets/mode-ownership-review/sources.json) | 不将较早 Player 结果视为最新源码全矩阵通过；长期压力和性能预算未验收 |
| 双后端构建、版本与发布：已实现／有历史验收 | 2026-11-10 两后端构建、配置持久化、取消、发布及保存失败等；最终 80 EditMode／45 PlayMode | [SBP 契约](unitycore-assets-sbp.md)、[版本记录](unitycore-assets.md#构建版本与输出目录)、[摘要](evidence/unitycore-assets/build-version/summary.json)、[源码指纹](evidence/unitycore-assets/build-version/sources.json) | 不承诺 Player 内置内容与 Bundle 全局零重复；原生 BuildReport 文件映射歧义尚缺单独注入测试，见 [复审记录](unitycore-assets-review.md) |
| 精简部署与裁剪证据：已实现／有历史验收 | 2026-11-10 两后端×双重载；Builtin／SBP 各 Mono／IL2CPP，共四个 Player；白名单目录、批处理和菜单 API | [部署契约及验收](unitycore-assets-deployment.md)、[摘要](evidence/unitycore-assets/deployment/summary.json)、[源码指纹](evidence/unitycore-assets/deployment/sources.json) | SBP 的 Inspector 部署与标准 Build Profiles 构建已通过，见[Windows 人工验收](phase-4-delivery.md#windows-人工验收)；Builtin 标准入口须有匹配 Manifest；进程崩溃不保证跨目录事务恢复 |
| URP 与资源增强：已实现／有历史验收 | 2026-11-10 Forward／Forward+×两后端×双重载；两渲染配置×两后端×Mono／IL2CPP 八个 Windows D3D11 Player；无 URP 夹具兼容性与最终补测另记 | [分轮结果与补测边界](assets-enhancement-urp.md)、[摘要](evidence/assets-enhancement-urp/summary.json)、[矩阵指纹](evidence/assets-enhancement-urp/package-sources.json)、[交付指纹](evidence/assets-enhancement-urp/current-sources.json) | 部分最终变更只做针对性补测；早期日志含 JobTempAlloc，须结合下一行，不宣称原矩阵全进程无警告 |
| JobTempAlloc 工程规避与日志门禁：已实现／有历史验收 | 2026-11-11 Forward、关闭 Domain Reload：104 EditMode／55 PlayMode；两后端新 Bundle 与两个 Mono D3D11 Player；最终完整日志无目标警告 | [定位与适用边界](assets-jobtempalloc.md)、[摘要](evidence/assets-jobtempalloc/summary.json)、[源码指纹](evidence/assets-jobtempalloc/sources.json) | 是锁定 Editor 下的工程规避，不是 Unity 原生修复；未重跑 IL2CPP、Forward+、双重载全矩阵 |
| Shader 自动收集与合并：已实现／有历史验收 | 2026-11-11 Editor D3D11：110 EditMode／55 PlayMode；双重载各六项专项；Forward／Forward+ 实际像素；两后端真实集合加载与 WarmUp | [收集契约及验收](assets-shader-auto-collection.md)、[摘要](evidence/assets-shader-auto-collection/summary.json)、[源码指纹](evidence/assets-shader-auto-collection/sources.json) | 没有 Player 端采集导出；不覆盖未执行的动态分支；该轮未重跑 Player／IL2CPP |
| ShaderVariantDemo：已实现／有历史验收 | 2026-11-12 Windows Mono／D3D11／Forward：两后端×保留／裁掉／恢复六个 Player；双重载各三项专项；110 EditMode／55 PlayMode 基准回归 | [最新专项记录](assets-shader-variant-demo.md)、[摘要](evidence/assets-shader-variant-demo/summary.json)、[源码指纹](evidence/assets-shader-variant-demo/sources.json) | 未覆盖 IL2CPP／Forward+；通过控制器 API，不是鼠标自动化；不替代全 Assets 最新矩阵 |

测试数量仅帮助定位原报告，不作跨轮累计完成度。`--baseline-fixture` 使用 Git HEAD 中的 ResourceGroups 替换隔离副本配置，因此基准回归不等于用户当前本地配置已通过；核对夹具时应同时查运行记录和输出的 `fixture-source.asset`，不能只看开发工程配置。

## 4. 自动门禁与阶段收口

| 项目 | 现状 | 退出条件／证据要求 |
| --- | --- | --- |
| 无头 CI | [工作流](../.github/workflows/build.yml)覆盖 Windows／Linux 原生构建、锁定恢复、构建、测试、只读格式、真实 CLI、Python 清理错误负对照及平台比较 | `af47aed` 的三个作业均通过。[主线运行](https://github.com/amuroray742-png/ai_native_game_engine/actions/runs/46610416038) |
| Unity CI | 已提供[按条件启用的 Windows 工作流](../.github/workflows/unity.yml)，覆盖编辑器、桌面 Player、联机和周期测量 | 需配置授权执行机并启用，尚无本版本远端运行证据。[条件与本机实测](architecture-fixes.md) |
| 阶段 1／2／2.5 | 已有历史验收，当前执行统一 v2 | 查 [v2 索引](v2-acceptance.md)及其历史链接，不使用退役 v1 命令验证当前版本 |
| 阶段 3 | 两个模拟示例已有 Windows Editor 证据；2026-11-18 补充 Windows Mono／IL2CPP Player 自动检查，见[本轮记录](phase-4-delivery.md#本轮执行记录2026-11-18) | Windows IL2CPP 人工体验通过。GridGame 另有[macOS 实测](#gridgame-统一菜单与-macos-客户端) |
| 阶段 4 | 已收口。[三类案例索引](phase-4-delivery.md)涵盖数值调整、规则变更与 Bug 修复，三项 Windows 人工验收与独立复核通过 | 每例可追溯到对应版本和验证范围。[A5 成本基线](phase-4-delivery.md#a5-成本基线)记录 Bootstrap 所有权问题的红绿复现及四项实测指标 |
| 阶段 5 扩展 | 双人 GridGame 联机已实施并验收，详见[联机分阶段证据](#gridgame-联机服务器) | 高可用、更多平台、ECS／GAS 等扩展需产品需求或测量依据。[后续工作](roadmap.md) |

远端平台制品按当前工作流保留七天，不能假定旧下载链接仍可用。仓库历史 ZIP、源码指纹及机器摘要提供定位信息；本地 `TestResults/` 路径仅帮助原机器定位，不是跨机器可用的交付链接。本次未重新校验历史归档哈希或远端制品可下载性。

## 5. 验收事项与剩余工作

A2–A5 在 2026-11-18 的阶段 4 收口。A1 按每次交付执行，A6 的本机联机性能对照已完成，生产容量仍待目标明确后验收。[性能对照](server-protocol-load-comparison.md)

| 编号 | 事项 | 收口依据 |
| --- | --- | --- |
| A1 | 为拟交付版本执行受影响范围的验证并对齐版本 | 记录提交／未提交源码指纹、配置、环境、实际命令、成功与失败材料；未跑的矩阵继续明确保留 |
| A2 | AssetsDemo 入口失败／销毁清理 | 阶段 4 交付统一关闭 Core，Mono／IL2CPP Player 的失败注入与销毁检查见[本轮记录](phase-4-delivery.md#本轮执行记录2026-11-18)；独立复核已确认三项审查问题关闭 |
| A3 | 两个模拟示例的 Player／IL2CPP 与人工体验 | Windows Mono／IL2CPP 自动 Player 输入、暂停／恢复与退出结果见[本轮记录](phase-4-delivery.md#本轮执行记录2026-11-18)；原生桥部署和身份已核对；用户已完成两个 IL2CPP Player 的操作验收，见[Windows 人工验收](phase-4-delivery.md#windows-人工验收) |
| A4 | 构建部署 GUI 实操 | 用户已在 Inspector 构建、部署资源并通过标准 Build Profiles 构建 Player，清理检查通过。见[Windows 人工验收](phase-4-delivery.md#windows-人工验收) |
| A5 | 第 4 阶段三类交付索引及成本基线 | 三类案例、独立审查、人工验收及[首次成本测量](phase-4-delivery.md#a5-成本基线)已归档，包含逐步命令、红绿 XML、构建产物指纹和复现入口 |
| A6 | 性能、压力及发布范围决策 | 先确定目标资源规模、场景、时长与预算，再测量；不将功能用例或少量对象内存采样当作性能验收 |

## 6. 当前复现入口

以下只是命令入口，不表示本次已执行。均在仓库根目录运行；证据目录必须不存在，具体前置条件见 [CLAUDE.md](../CLAUDE.md)及各模块记录。需要匹配被测版本，不能用当前脚本直接冒充历史版本重验。

```sh
# 无头回归主要命令；完整 CI 步骤见工作流，物理依赖 CMake／Ninja 和 C++ 工具链
python scripts/build_native.py
dotnet restore --locked-mode
dotnet build --no-restore
dotnet test --no-build --no-restore --logger trx --results-directory TestResults/acceptance-unit-new
dotnet format --verify-no-changes --no-restore
python scripts/verify_v2.py --output TestResults/acceptance-v2-new

# 两个模拟示例：Windows Editor，verify 内部执行 prepare
python scripts/unity_grid.py verify --output TestResults/acceptance-grid-new
python scripts/unity_physics.py verify --output TestResults/acceptance-physics-new

# Assets：默认 Editor 基准；完整矩阵额外要求 Windows IL2CPP 工具链
python scripts/verify_unity_assets.py TestResults/acceptance-assets-editor-new --baseline-fixture
python scripts/verify_unity_assets.py TestResults/acceptance-assets-matrix-new --backend both --renderers both --baseline-fixture --players

# 实际图形绘制专项，不是无图形验收
python scripts/verify_shader_collection.py TestResults/acceptance-shader-collection-new
python scripts/verify_shader_variant_demo.py TestResults/acceptance-shader-variant-new --backend both
```

Unity 使用 6000.3.31f1 和有效授权。Shader 变体专项严格限定 Mono／D3D11／Forward，自动收集专项是 Editor 验证；两者不能互相扩大覆盖范围。核对完整进程日志中的错误及 JobTempAlloc／TLS 警告，不能只看 XML 或成功 JSON。

联机复现使用不同 run-id，分别覆盖[六进程启停与故障](../examples/server/GridGame/README.md)、[双 Editor 与双 IL2CPP Player](server-protobuf-acceptance.md#复现)。Unity 包的专项入口见 [UIDemo](../examples/unity/UIDemo/README.md)、[NetworkDemo](../examples/unity/NetworkDemo/README.md)及 [AssetsDemo](../examples/unity/AssetsDemo/README.md)。

## 7. 更新规则

1. 新验收先写入对应模块记录及机器证据，再更新本索引的范围和链接。
2. 每轮记录被测版本／指纹、配置、平台与后端、实际执行项、失败与跳过项、证据位置；专项与完整矩阵分别记录。
3. 新增或改变能力而未执行相关验证时，标为待验证；不改写旧记录为新版本通过，不修改 `docs/evidence/` 和 `docs/contracts/phase-2/` 历史证据。
4. 契约变化同步维护模块文档；本页只作导航和状态索引，不复制完整 API 契约。
