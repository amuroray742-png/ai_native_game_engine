# 第 01 批 · 架构整改前构建与测试基线

2026-12-16 在 Apple M4 Pro、macOS 26.7.3 arm64 上验证主线 [`dc46c19`](https://github.com/amuroray742-png/ai_native_game_engine/commit/dc46c1946950c536dcc589f7f9ce8d0afff4cba0)。**Debug 构建零警告、零错误，.NET 846 项和 Python 116 项通过，均无失败或跳过。** 格式工具另有 14 条加载诊断。Unity 的跳过项和补验按运行入口分别记录。

[结构化结果与逐项命令](evidence/architecture-baseline/2026-12-16-dc46c19-osx-arm64.json) · [整改计划](architecture-remediation.md#验证记录) · [验证分层](engineering-guidelines.md#验证分层)

## 被测版本与构建

- 采集时远端 `main` 与本地 `codex/architecture-decisions` 指向同一提交。用完整历史的独立检出构建，保留原工作区中尚未提交的设计文档。没有修改产品源码、测试、依赖声明或检查规则。
- 使用 .NET SDK 10.0.202、运行时 10.0.6、Python 3.14.7、Unity CLI 1.3.0 和 Unity Editor 6000.3.23f1。复用本地 NuGet 包缓存和锁定的第三方源码，按锁文件还原。截图验证器单测在临时目录使用 Pillow 13.0.0。
- Apple Clang 21.0.0、CMake 3.31.10 和 Ninja 1.13.2 从源码编译 Jolt 与 joltc。原生桥为 `osx-arm64`、Release、ABI 5、单精度。三个线程启动失败注入点均触发，恢复后存活线程、原生分配和世界均为 0。提交、补丁及动态库 SHA-256 见结构化结果。
- 首次 `dotnet build` 与原生构建有重叠，输出目录当时缺少动态库。测试前执行 `dotnet build --no-restore --no-incremental`，核对 Runner、GameServer、引擎测试与服务器测试四处动态库的 SHA-256 与原生清单一致。另取干净副本，先放入同一原生构建，再依次锁定还原、常规构建和检查格式。两份检出都构建 34 个项目，结束时 Git 工作区干净。

## 无头结果

| 范围 | 结果与统计口径 |
| --- | --- |
| .NET 全量 | 从 5 份 TRX 按程序集统计。引擎 306、服务器 415、输入 56、本地化 39、存档 30。专项重复执行不累加。 |
| 声明与格式 | [依赖检查](../scripts/check_architecture.py)通过。`dotnet format --verify-no-changes --no-restore` 退出码为 0。诊断模式加载 34 个项目，383 个文件中 0 个需要修改。 |
| Python | 边界与清理反例 17，基础模板 5、功能组合 11、游戏工具 4，配置 9、本地化 27、输入配置 6、Agent 10，接触测量与 UI 验证器 19、截图与退出验证器 8。包含本机补充用例，验证器单测不计作真实 Player 验收。 |
| [v2 进程](../scripts/verify_v2.py) | 115 次 CLI 调用均符合预期。退出码 0、1、2、3 分别有 98、1、13、3 次，负例逐条核对。原生损坏探针对截断与修改各检查 1,422 个偏移，结束时存活世界为 0。 |
| [存档 Full](../scripts/verify_saves.py) | 重跑 30 项存档测试。种子 42，固定样本 7、组合 14、变异 32，共 53 项通过。脚本明确跳过 Release 平台证据，`releaseReady=false`。 |
| [服务器专项](../scripts/server/verify_server.py) | 六进程就绪并正常关闭，旧启动身份停止请求被拒绝，测试客户端通过公开协议在本机完成登录和建房。复跑 415 项，核对 9 个关键用例及传输、房间负载和周转三份报告。 |

**已有诊断**　两份检出的 `dotnet format` 均对同一组 14 个项目报告“找到了项目引用但没有匹配的元数据引用”。完整项目名见结构化结果的 `format.projectReferencesWithoutMatchingMetadata`，本地日志为 `logs/format-diagnostic.log` 和 `logs/control-format.log`。语义分析覆盖是否受影响尚未确认，后续变更项目引用时需对照复核。

## Unity Editor

每次在独立工程运行。两款示例分别开启和关闭 Domain Reload。按实际产生的 NUnit XML 统计，同一用例在不同模式下重复运行，不跨行相加。

| 入口 | 测试结果 | 对照 |
| --- | --- | --- |
| [GridGame 单机](../scripts/unity_grid.py) | 每种模式 23 项 PlayMode 通过，各跳过 `TwoClientsFinishAcrossGateways` 1 项。另有 2 项 EditMode 通过 | 未提供网关。快慢表现共 4 条轨迹，每条 16 个检查点匹配 CLI。负例返回 `CheckpointMismatch`。 |
| [GridGame 双网关](../scripts/server/verify_unity.py) | 每种模式 24 项 PlayMode 全部通过，包含单机入口跳过的用例。另有 2 项 EditMode 通过 | 每种模式核对两端共 16 帧，双方均在 Tick 1 恢复，Worker 的 13 个检查点匹配 CLI。六个进程正常退出。 |
| [PhysicsSandbox](../scripts/verify_unity_physics.py) | 每种模式 63 项 PlayMode 与 28 项 EditMode 通过 | 种子 42，两个物理工作线程。匀速、补步、从 Tick 90 和 91 恢复共 8 条轨迹与 CLI 一致。 |
| [独立游戏模板](../scripts/verify_game_editor.py) | 默认设置下 4 项 PlayMode 全部通过 | 在框架外新建游戏并启用物理和联机。覆盖计分、Jolt 世界、网络与公开协议可用性、Runner 对照。 |

## 复现与后续对照

按[无头工作流](../.github/workflows/build.yml)和[项目验证入口](../README.md#验证)准备工具。使用有完整历史、`origin` 指向框架仓库的干净检出。按下列顺序执行核心对照，确保原生构建先完成。每轮使用新目录。

```sh
set -e
mkdir -p "$PWD/TestResults"
OUT=$(mktemp -d "$PWD/TestResults/baseline-$(git rev-parse --short HEAD)-XXXXXX")
python3 scripts/check_architecture.py
python3 scripts/build_native.py
dotnet restore --locked-mode
dotnet build --no-restore
dotnet test --no-build --no-restore --logger trx --results-directory "$OUT/unit"
dotnet format --verify-no-changes --no-restore --verbosity diagnostic --report "$OUT/format-report"
python3 scripts/verify_v2.py --output "$OUT/v2"
python3 scripts/verify_saves.py Full --no-build --output "$OUT/saves"
```

结构化结果的 `commands` 列出其余 Python、服务器和 Editor 命令、执行目录、退出码与耗时。默认在仓库根目录执行。服务器脚本每次选未占用的 `--run-id`，从 `TestResults/server/<run-id>` 取证。独立游戏的 `$GAME_DIR` 必须位于框架检出之外且尚不存在。本轮部分检查并行，使用本地缓存，耗时仅用于定位运行记录。

本机原始证据位于 `TestResults/baseline-dc46c19-20261216-192810/`。`logs/` 保存各命令的记录和输出，`unit/` 保存 TRX，`server/` 与 `grid-online/` 分别归档六进程专项和双网关报告。进入证据目录运行 `shasum -a 256 -c checksums.sha256` 核对关键文件。上述本地文件由 Git 忽略，仓库保留脱敏摘要、校验清单的摘要值和复现入口。

**下一批**　现有全量测试包含 [HostedRoomTests](../tests/AiNative.Server.Tests/Game/HostedRoomTests.cs) 16 项和 [HostFailureTests](../tests/AiNative.Tests/HostFailureTests.cs) 23 项。第 02 批先补[第二席观察失败与确认后投递故障](architecture-remediation.md#p0-02-房间提交与故障)反例，再对照本基线。现有通过结果不能关闭这两项假设。

**未覆盖**　本轮未运行 Windows／Linux CI、跨平台制品比较、独立 UI／Assets／Network Demo、实际 Player、移动设备及人工体验验收。尚无整改后回归或独立代码审查结论。
