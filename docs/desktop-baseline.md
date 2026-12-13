# 独立游戏与桌面 Player 验收

独立游戏的 Jolt 依赖支持 Windows x64、Linux x64 和 macOS ARM64。后者需要原生 arm64 的 Python 和 .NET，使用 Xcode 命令行工具、CMake 和 Ninja。Windows 和 Linux 的 Unity 插件目录是 x86_64，macOS 为 macOS。Unity、Runner、Server 使用同一套按平台、框架提交、ABI、上游版本和库摘要校验的产物。跨架构恢复仍遵循 [v2 环境契约](framework-v2.md)。

已有游戏更新子模块和 global.json 后执行 `python Framework/scripts/game.py prepare`。仅当旧版加载器和 MSBuild 文件的内容符合原始指纹时，才逐个迁移相应文件。若此前改过或移动过文件，请对照 [Runner 目录](../templates/features/physics/Runner) 保留自定义逻辑并补齐 dylib 和 osx-arm64。重新构建并实测一次物理步后提交游戏仓库的变动。

## 复验顺序

在固定的提交上执行，使用未占用的输出路径。不要在录制和回放之间改变构建输入。

```sh
python scripts/build_native.py
python scripts/test_game_features.py
python scripts/verify_game_editor.py ../template-editor-run
python scripts/server/verify_unity.py --run-id grid-check
python scripts/unity_physics.py verify --output TestResults/physics-check
python scripts/server/verify_remote_clients.py --clients macos --run-id grid-player
python scripts/server/verify_physics_clients.py --arena-benchmark --run-id arena-performance
python scripts/server/compare_arena_prediction.py TestResults/server/arena-performance --output TestResults/server/arena-performance/prediction.json
python scripts/server/verify_server.py --run-id server-load
```

Windows 双客户端使用 `--clients il2cpp`。独立游戏 Editor 验证会在框架外创建项目，覆盖菜单和按钮、真实 Jolt 世界、公开联机协议。GitHub 托管的 macOS 作业只验证无头脚手架。Windows Unity 工作流依然只在已配置授权执行机的可信主线运行，另见 [执行机条件](architecture-fixes.md#ci-启用条件)。

## 性能口径

四个 IL2CPP 客户端分别导出 startup、timing、bench 和 forecast CSV。汇总前核对每席 20 次跳跃与预测记录对应的逐帧 Tick 后缀。旧版无整帧数据的历史报告仍可单独汇总预测部分，当前验收包缺样本会报错。

- 启动计时从 Unity 应用计时起点到主菜单可见，再记录大厅准备、连接至 Welcome、建房或加入至基线就绪、同步至可操作。包含同机等待其他玩家和脚本的时间。
- intervalMs 是两次游戏相机渲染回调的实时间隔。FrameTimingManager 返回延迟的 CPU 和 GPU 帧样本，只取有新时间戳且为正数的读数。用于比较分布，不能按当行 Tick 归因。
- managedBytes 和 unityBytes 分别记录托管堆使用量和 Unity 已分配量。包括验收探针、轨迹和缓冲区，不能相加或直接归因于物理。worlds 是活跃的 Jolt 世界数量。每世界初始临时分配器为 16 MiB，允许额外分配，完整原生内存需要平台剖析。
- collections 为第零代回收次数的变化。gcAllocBytes 和 gcPauseNs 来自 ProfilerRecorder 的每帧 GC 分配与 GC.Collect 标记，后者只反映该标记耗时。计数器不可用时分位数为 null。保留原始 CSV 检查起止与峰值。普通 Player 不编译采样驱动。
- 服务端的 s5-grid-load.json 按 1、2、4 房间记录请求及延迟，角色 CPU 和内存覆盖整轮负载。s5-room-turnover.json 单独记录房间周转。只在相同设备、构建配置、负载、采样时长下比较。一次四人基准覆盖约两分钟，长期稳定性和生产容量需单独测量。

首次测量用于建立基线，暂不设跨机性能门槛。

## 2026-12-13 Mac 本地记录

Apple M4 Pro、macOS 26.7.3、.NET 10.0.202、Unity 6000.3.23f1、Metal。代码版本 `c3e201d`，IL2CPP 增量复用本轮隔离副本，重新编译最后调整的两个采样驱动。独立游戏 8 项 Python 测试和 3 项 PlayMode 通过。GridGame 双网关和 Worker 回放对照通过。首次并发构建期间出现 EnvironmentMismatch，固定构建后重跑通过。PhysicsSandbox 双 Domain Reload 及 8 组 CLI 对照通过。

[四人采样结果](evidence/desktop-baseline/arena-macos.json)来自同机四个 Player，每席 20 次跳跃，第 300～420 步共 41 个共同快照一致。各席记录 14,674～14,717 个画面间隔，首次可操作时间约 2.47～2.49 秒。CPU 帧 P95 约 8.79～8.90 ms，GPU 帧 P95 约 1.50～1.61 ms。此次同时运行其他开发验证，结果仅用于检查采样和建立本机初值。GC 分配计数器未返回有效数据，回收次数增加但 GC.Collect 标记始终为 0，无法据此判断真实停顿。Windows 授权执行机待配。
