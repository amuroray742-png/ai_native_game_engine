# 第 03 批 · 固定步、关闭与异步任务

2026-12-16 在 macOS arm64 上完成 [P0-04、P0-05 和 P1-08](architecture-remediation.md#八批实施顺序)。**[第 02 批](architecture-batch-02.md)已有的 876 项 .NET 测试全部保留，新增 2 项，878 项通过。** 两条 Unity 宿主路径共用固定步驱动。挂起异步关闭时，未执行的旧回调立即失效。服务端同时保留原始错误和收尾错误。

[机器可读结果、代码指纹与命令](evidence/architecture-batch-03/2026-12-16-dc46c19-osx-arm64.json) · [环境与首次失败](#环境与首次失败) · [复验入口](#复验入口)

## 先写反例

以第二批验证代码树 `d2323505649b1ec338997d73b2b876331f2a33dc` 为起点，先加入反例和测试装配，再改运行时。首轮两组有效运行共 13 项失败。后续补测含重复用例和更严格的断言，不与首轮相加。

| 证据 | 失败 / 执行 | 实际观察 |
| --- | --- | --- |
| `red-complete.xml` | 12 / 35 | 宿主 8 项失败，涉及重入、非法时间、故障后保存、切局、呈现和候选释放。Update、Timer 关闭各 1 项失败，租用取消和归还时关闭各 1 项失败。 |
| `red-server/` | 1 / 4 | Worker 启动失败且证据写入器释放失败时，未同时返回两项故障。 |
| `red-end-step.xml`、`review-extra.xml` | 1 / 1、5 / 18 | 提交后无法关闭或替换，清理异常互相覆盖，监听者切局后仍派发旧通知，终局呈现失败漏停输入。 |
| `review-finish-red.xml`、`review-server-red/` | 3 / 19、2 / 2 | 终局余量阻塞存档，观察或显示异常破坏终局处理，终态上报失败仍返回干净退出。 |

临时球赛工程的 `testables` 另启用 `com.ainative.unitycore.assets`，完整球赛回归使用仓库清单。最终 Unity 定向测试 **55 / 55**，含宿主 19、异步关闭 5、资源取消 17、Core 生命周期 13、开档期间解绑 1。服务端宿主、角色生命周期与链路定向测试 **19 / 19**。首次测试草稿中的泛型参数编译错误和服务端局部变量重名已经修正，编译失败不计入反例。

## 共享固定步驱动

- [FixedStepDriver](../packages/com.ainative.unity/Runtime/FixedStepDriver.cs) 管理累计时间、每帧四步上限和推进中的重入检查。[PlayHost](../packages/com.ainative.unity/Runtime/PlayHost.cs) 与 [GameSessionView](../packages/com.ainative.unity/Runtime/GameSessionView.cs) 保留强类型与 JSON 观察适配。手动回合仍由宿主显式推进。
- [同序列测试](../packages/com.ainative.unity/Tests/LocalCompletionTests.cs)逐帧比较零步、半步、暂停、恢复、长帧与零新增时间下的补步。拒绝非法时间和递归请求。提交后扣除一次时间，再调用呈现。切局或关闭取消原批次，显示异常停止本批，已提交修订仍有效。
- 部分输入可能入队、模拟推进或权威观察失败时，故障局停止使用。[模板存档入口](../templates/features/save/Unity/Assets/PlayerSave/PlayerSaveMenu.cs)对手动、自动和关卡配置保存统一检查 `CanSaveLocal`。读档暂停与快照捕获使用同一条件。终局丢弃不用的余步并通知结束。候选准备、原局释放及视图清理同时失败时保留各自异常。详见[固定步契约](framework-v2.md)和[存档约束](save.md)。

## 关闭中的回调

[异步关闭测试](../packages/com.ainative.unitycore/Tests/PlayMode/AsyncShutdownTests.cs)让首个 Update 或 Timer 回调连续请求关闭，故意挂起模块清理。[Core](../packages/com.ainative.unitycore/Runtime/Core.cs) 在等待前清空注册，剩余业务调用为零。释放等待后仍执行清理，重启仅运行新注册。原有回调排序与快照机制保留。

[AssetPool](../packages/com.ainative.unitycore.assets/Runtime/AssetPool.cs) 每次 `OnRent` 返回后复查取消、池和实例状态。归还时遇到关闭或失效立即停止组件派发并释放实例。[双组件反例](../packages/com.ainative.unitycore.assets/Tests/PlayMode/AssetCancellationTests.cs)核对第二个组件不会继续收到回调。球赛和 AssetsDemo 验证脚本还会检查关键用例是否实际执行。

## 异步任务与故障证据

- [RoleLifetime](../src/AiNative.Server/Lifecycle/RoleLifetime.cs) 按来源保留首次关键故障和各项清理失败，原异常只供本地诊断。[RoleHost](../src/AiNative.Server/Lifecycle/RoleHost.cs) 在同一宽限期内分别处理 Worker 请求排空、停止与证据清理。终态报告失败返回 `Clean=false`。连接建立后的早期失败也等待链路与心跳收尾。断开清理同时失败时合并异常，日志仅输出类型。[注入测试](../tests/AiNative.Server.Tests/Integration/HostProcessTests.cs)覆盖启动和报告故障。
- [NetworkDemo](../examples/unity/NetworkDemo/Assets/Tests/NetworkTests.cs) 两种重载模式均验证 DNS 取消后能立即重启、迟到结果不会重连、专用收发线程退出。macOS 上绑定而未监听的端口可能超时。拒绝连接测试先释放占位套接字，再连接该端口，保留取消、超时、拒绝三种断言。验证脚本增加 `--editor-only`，默认仍包含 Windows Player。
- [开档反例](../examples/unity/PhysicsSandbox/Assets/PlayTests/SandboxMenuTests.cs)在打开档案期间解绑视图，随后放行异步工作，验证旧菜单不会发布且重载只有一个新菜单。此项在修改前已通过。`NetworkModule` 和球赛应用的这些运行时路径无需修改。

## 对照第二批

| 项目 | 第 02 批 | 第 03 批 |
| --- | --- | --- |
| 锁定恢复、构建、架构与格式 | 34 个项目，构建 0 警告、0 错误 | 相同。格式复查覆盖 386 个文件，0 项需修改，仍有相同的 14 条项目引用诊断 |
| .NET 完整运行 | 876 通过 | 878 通过，0 失败、0 跳过。引擎 320、服务器 433、输入 56、本地化 39、存档 30 |
| Python | 11 组 116 项 | 11 组 116 项通过，模板工具另复跑 4 项 |
| 原生与 v2 | 115 个进程结果符合预期 | 逐项退出码和错误码一致。原生库哈希与线程启动失败探针一致，截断、变异各 1,422 个位置 |
| 存档 Full | 53 个样本，重复执行 30 项 | 相同，发布平台证据仍跳过 |
| 六角色服务器 | 6 个正常退出，9 个关键用例，重复执行 431 项 | 6 个正常退出，9 个关键用例，重复执行 433 项。另启球赛 6 进程，空房间的 2 份轨迹仅有表头 |
| 球赛，每种域重载 | 63 PlayMode、28 EditMode | 85 PlayMode、28 EditMode 全过。匀速、追帧、从 90 和 91 恢复分别核对 245、245、153、150 个检查点 |
| 离线棋盘，每种域重载 | 23 通过，1 跳过 | 相同。两种速度各比对 16 个检查点，另有 2 项编辑器循环通过 |
| 双网关棋盘，每种域重载 | 24 通过 | 相同，覆盖离线跳过的 `TwoClientsFinishAcrossGateways`。两席重连、16 帧、13 个 Worker 检查点匹配，另有 2 项编辑器循环通过 |
| 独立基础模板 | 4 项 PlayMode | 4 项通过 |

.NET 按程序集与完整用例名保留重复次数，仅对 47 个协议路由参数用例中的动态 UUID 归一化。Unity 按完整用例名与结果逐项核对。球赛每组多执行 22 项，其中 2 项是把 `com.ainative.unity` 加入 `testables` 后首次纳入的旧用例，另外 20 项为新增用例。定向复跑和生成项目的测试单独列示。

## 环境与首次失败

- macOS 26.7.3、Apple M4 Pro、.NET SDK 10.0.202、Unity 6000.3.23f1、Unity CLI 1.3.0。独立检出运行，未操作使用者已打开的工程。多 Editor 同时运行时，球赛出现 4 项输入失败且日志显示失焦。双网关关闭域重载的一轮在写完通过的 XML 后收到 `SIGILL`。两轮均按失败保留，随后完整串行运行并检查进程退出。未确认崩溃根因。
- **AssetsDemo 完整 EditMode 未通过。** 该项是本批扩展验证。示例按当前 Editor 目标生成 macOS 原生资源包后，两种重载的 PlayMode 各 62 项通过。开启重载的 112 项 EditMode 有 85 项通过、27 项失败，日志含禁止切换 WindowsStandaloneSupport 的错误。隔离副本保留同一份 macOS 资源包，将涉及的 6 个源文件换回第二批版本后，112 项名称和结果逐项相同。关闭重载另测时钟 19 项通过，未执行该模式的完整 EditMode。建议在具备 Windows 支持的环境复验。NetworkDemo 两种重载各通过 34 项 PlayMode 和 1 项 EditMode。
- 物理模板首次点击保存得到 `Not ready`，原测试串行重跑 2 项通过。[生成项目测试](../templates/challenge/ChallengePlayTests.cs)现会在原有 25 秒总期限内等到可保存或读档的边界，保留保存、场景重载、位置与继续操作断言。从空目录生成带存档的回合制、实时和实时物理工程，各 2 项 PlayMode 均通过，包含实际按钮交互与回放对照。
- Unity 与服务端由不同审查者静态复核。已处理终局余量、关闭和替换时多重故障、终态报告及链路收尾等意见。最后的模板等待条件也通过独立复核。真实网络连接故障与断开清理同一时刻失败仅做静态核查。未执行远端 CI、Windows、Linux、Player、移动设备或发布平台验收。

## 复验入口

[机器记录](evidence/architecture-batch-03/2026-12-16-dc46c19-osx-arm64.json)列出实际命令。`$RUN` 指本机忽略目录 `TestResults/remediation-03-dc46c19-20261216-201700/`，`$TMP` 指独立的临时检出与游戏父目录。所有快照都基于 `dc46c19`，只在临时检出中创建。`first` 与 `checked` 仅两个服务端文件有空白差异，`final` 仅在 `checked` 上修改生成的挑战测试。`verified/third.patch` 是相对第二批的代码与测试差异。

原始证据包括 `green-final.xml`、`review-server-green/`、`checked/unit/`、`checked/server/`、`physics-retry/`、`grid-online/`、`grid/` 和 `verified/`。首轮失败保留在 `physics/`、`grid-online-first/` 和 `save-physics/`。资源对照见 `assets-retry/control-On.xml` 和 `assets-retry/builtin-EditMode-reload-On.xml`。在结果目录执行 `shasum -a 256 -c checksums.sha256` 可核对报告和日志。
