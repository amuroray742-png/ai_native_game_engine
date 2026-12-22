# 第 08 批 · 架构整改与最终验收

2026-12-17 按[八批整改计划](architecture-remediation.md#退出条件)核对七轮决策、当前工作区和[第七批基线](architecture-batch-07.md)。本次可结束架构与代码整改。**工程验证部分通过，当前证据不足以批准发布。**

| 验收层次 | 结论 | 依据 |
| --- | --- | --- |
| 架构设计 | 通过 | Q1～Q65 及 Q49 的五项子决策均有明确边界和查阅入口。分开记录设计目标、已实现接口、历史证据和实际平台。 |
| 代码整改 | 通过 | P0 10/10、P1 12/12 完成。P2 6/7 完成，P2-07 已补本机证据和发布检查，保留平台余项。独立审查发现的引用、隔离、报告和测试目标问题已处理。 |
| 工程验证 | 部分通过 | 第七批核心回归通过，AssetsDemo 仍有 1 项 EditMode 失败。发布检查返回 2，仍缺设备与平台证据。 |

[机器记录与代码指纹](evidence/architecture-batch-08/2026-12-17-dc46c19-osx-arm64.json) · [验收总索引](acceptance-index.md) · [下一步优先级](roadmap.md)

## 反例先行

本地原始证据位于 `TestResults/remediation-08-dc46c19-20261217-1401/`。`red.patch` 保存第一组反例，`review-red.patch` 保留第一轮审查时的差异。以下数字含参数化子用例，不与全量通过数相加。

| 任务 | 整改前与审查中观察到的结果 | 最终处理 |
| --- | --- | --- |
| P1-09 | `logs/red-rules.log` 中 9 个测试产生 17 个失败断言。合法 GUID 被拒，禁止的示例、未安装包、环路和工具程序集可漏过。 | 核对实际工程、模板和 Unity 引用。最终 29 项架构测试通过。 |
| P1-11 | 规范尚未反映扩展后的检查范围。存档说明把 Quick 写成完全不读写文件，且把样本复现文件扩大到任意失败。 | 对照入口、实现、测试与发布报告，修正[存档说明](save.md#12-回归与发布报告)，核验链接和历史条目。 |
| P2-06 | `red-graph.xml` 中两个同名模块只有名称顺序，无法定位同一服务的提供者。 | [核心生命周期](../packages/com.ainative.unitycore/Tests/PlayMode/CoreLifecycleTests.cs) 22 项通过，含重新注册、重复名称和多服务。 |
| P2-07 | `logs/red-evidence.log` 中 10 个无效证据样本被接受，涉及混合失败、程序集缺失、错误阶段、篡改数据和版本。 | [归档验证](../scripts/test_save_evidence.py) 9 项通过。合成正反例只检验判定逻辑，不计为平台实测。 |

独立审查后又补两轮反例。`review-red` 的 21 个失败断言覆盖真实模板、探针泄漏、平台清单和计时记录。`closure-red` 的 3 项失败定位了未安装的 Input System、开发专用宏隐藏入口和增装后产生的循环。修复后在临时快照与原工作区分别运行 38 项架构和证据检查，均通过。

## 依赖和构建隔离

- [项目检查](../scripts/check_architecture.py)覆盖框架和 .NET 示例生产工程、规则与 Hosting、Runner、Server 和模板物理导入。对直接项目引用、受限 NuGet、程序集、友元及环路给出诊断。版本锁定另以 `dotnet restore --locked-mode` 核验。
- [Unity 检查](../scripts/check_unity_references.py)按独立项目解析本地程序集名称、元数据 GUID 和已登记的外部程序集。核对基础模板、存档、联机及二者组合，纳入生成器增装的引用。覆盖缺失包、测试与编辑器引用、受限 DLL、正式入口平台和编译宏。修正了本地化输入提示包未声明直接设备输入依赖的问题。
- AssetsDemo 原来从运行程序集引用构建编辑器包。现在由分组资产实现仅在 Editor 编译的 [IEditorAssetGroups](../packages/com.ainative.unitycore.assets/Runtime/IEditorAssetGroups.cs)，只交付创建模块、已发布路径与版本。两个示例入口无需访问构建器。Player 不包含该接口。
- UIDemo 和 AssetsDemo 的命令行验收、结果输出和故障注入限于相应的 Editor 或专项编译分支。构建方法只向专项构建传入 `AINATIVE_ACCEPTANCE`。[双编译脚本](../scripts/verify_demo_players.py)在独立副本调用[编译审计](../scripts/unity/DemoPlayerAudit.cs)，核对程序集与参数标记。两款 Demo 在 StandaloneOSX 的普通和验收两种设置共 4 次脚本编译通过。冷导入日志出现着色器子进程通信异常，最终两项编译标记均完整，未据此判定图形运行通过。
- [无头工作流](../.github/workflows/build.yml)增加证据反例，[Unity 工作流](../.github/workflows/unity.yml)增加双编译。两份工作流已解析 YAML，运行过对应本机命令，未触发远端 CI。静态检查只处理可识别的声明，无法代替任意 MSBuild 求值、C# 编译、动态加载审查或完整 Player 构建。

## 服务依赖诊断

`Core.Inst.DescribeModuleOrder()` 从已验证的[模块注册](../packages/com.ainative.unitycore/Runtime/ModuleManager.cs)按需生成多行文本。每行可定位启动次序、注册编号、声明的服务、消费的接口和实际提供者。编号能区分重复显示名，报告也解释就绪候选按注册先后选择。查询不调用模块代码、不修改注册表。参见[使用方式与有效期](unitycore-lifecycle.md#查看模块依赖)。

保留 `ModuleStartOrder` 及原有缺失、重复、环路诊断。没有额外的运行时图服务或编辑器面板。只有调用诊断时才格式化文本。

## 决策复核

对照[七轮决策](architecture-review.md#13-决策索引)和[工程规范](engineering-guidelines.md)，逐组核对实现与验证入口。历史报告继续描述对应批次的源码。

| 范围 | 当前依据 |
| --- | --- |
| Q1～Q3 | [仓库入口](../AGENTS.md)保留执行清单，规范区分必须、建议和人工审查。 |
| Q4～Q10 | [模板与宿主](architecture-batch-05.md)共享规则源码，显式升级保护定制内容，未引入面向所有早期源码的兼容承诺。 |
| Q11～Q19 | [服务端隔离与恢复](architecture-batch-02.md)、[宿主推进与关闭](architecture-batch-03.md)和[两款游戏](architecture-batch-06.md)继续由 .NET、CLI、存档和实际对局验证。 |
| Q20～Q29 | [可读性与派发测量](architecture-batch-07.md)保留有范围的格式检查，异常、清理和顺序另验。 |
| Q30～Q42 | [工程与部署](game-tools.md)区分安装、编译和部署，生产边界新增反例，发布条件独立判定。 |
| Q43～Q54 | [应用装配](architecture-batch-04.md)与本轮的依赖报告使用实际服务映射。[可选 FSM](public-capabilities.md#可选状态机)覆盖 Q49.1～Q49.5，基础游戏可不依赖它。 |
| Q55～Q65 | [公共能力](public-capabilities.md)、模板和两款游戏均有复验入口。平台余项由路线图和本报告跟踪。 |

## 与第七批比较

| 验证 | 第七批 | 第八批 |
| --- | --- | --- |
| 锁定还原、构建、格式 | 37 个项目，398 个文件 | 37 个项目，0 警告、0 错误，398 个文件零改写，保留相同的 14 条格式工具元数据诊断。 |
| .NET 全量 | 898 通过 | 两轮各 898 通过，失败与跳过均为 0。按程序集、用例名及重复次数比对，仅归一化路由测试产生的随机标识。 |
| Python | 140 通过 | 166 通过，其中边界组从 34 增至 60。 |
| 服务端 | 437 项、6 个角色 | 集成复跑 437 项通过，9 个关键场景，6 个角色正常关闭。球赛 Worker 空房启动退出通过。 |
| 原生及 v2 | 115 个进程 | 原生桥摘要、线程启动探针、进程结果和退出码一致，截断和变异各 1,422 个偏移，残留世界 0。 |
| 存档 Full | 53 样本、30 次单元复验 | 数量和结果一致，无失败。另跑 Release，报告缺项。 |
| 棋盘 | 每种重载设置单机 34 通过、1 跳过，双网关 35 通过 | 逐名和结果一致。单机跳过的联机用例在双网关运行。两套各 2 次 Play 周期通过，重连和 Worker 检查点一致。 |
| 球赛 | 每种设置 Play 103、退出 30 | 两种设置各 Play 104、退出 30 通过，各新增 1 个依赖诊断用例。8 组 CLI、补步及续跑结果一致。 |
| 生成工程 | 8 组、230 个检查点 | 8 组各 2 个 Unity 用例、4 个联机示例和 230 个检查点一致。组合模板 3 组各 5 个用例通过。 |

## 平台证据与未解决项

| 状态 | 证据及下一次验收条件 |
| --- | --- |
| 本机存储专项通过 | 在第七批代码上连续运行 302.22 秒，139 轮各 12 项，共 1,668 项通过。核对存储库和测试源码在第八批无变动，最终又执行 Full、Release。覆盖真实子进程中断、恢复及注入低空间和写满。五分钟测试不代表目标设备长时稳定性。 |
| AssetsDemo 部分通过 | 同一 macOS Editor、内置资源后端、开启域重载。第七批代码 Play 70 通过，EditMode 87 通过、27 失败。最终 Play 71 通过，EditMode 113 通过、1 失败。原通过项均保留，26 项转绿。构建夹具明确传当前平台和目标组，目录保护在 Windows 用联接，在 macOS 用符号链接。 |
| 着色器专项未通过 | `asset-final.xml` 唯一失败是 `ActualUrpFramesRecordRuntimeKeywordsAndSurvivePlayTransition`，原测试需要 Windows 构建支持。隔离副本改为本机目标时，Metal 图形管线在 `CreateGraphicsPSOJobFunc` 路径出现 SIGSEGV。分组运行、等待编译与异步卸载实验仍未解决，未将实验改动合入。需要在具备 Windows 目标的环境复验原断言，并独立调查 Metal 原生崩溃。 |
| 发布证据不足 | `release/report.json` 的 `result` 为 `incomplete`，`releaseReady` 为 `false`，退出码 2。尚缺本次版本 Windows Editor 与 x64 IL2CPP 存档验收、macOS 和 Linux Player、Android 与 iOS 真机、真实卷耗尽及受控断电、设备挂起与终止恢复。强持久化仍不支持。 |
| 未执行 | 本批未重新构建完整 Player，未跑目标设备长时负载、真实输入硬件、帧性能和跨平台在线验收，未复测第七批输入冷启动问题。前批或历史环境的证据不移作本批通过项。 |

## 版本与复验

环境为 macOS 26.7.3、Apple M4 Pro、.NET SDK 10.0.202、Python 3.14.7、Unity 6000.3.23f1 和 Unity CLI 1.3.0。为保护已有工作区，在临时本地克隆复原第七批树 `993b7890b23ec2237ee9549a03ebd783f87503b8`。集成验证树为 `4091ad16b02480fdbf9d0e2c087ba3bf9de3b8e3`，审查后的最终验证树为 `6c590f93318903297fed199f707d649de897bb1b`。两者差异记录在机器报告的 `verification.finalDelta`，涉及检查与证据脚本、Demo 控制和资源测试。主要游戏、生成器、存储与模拟源码相同。最终另验两款 Demo、声明反例、构建、全量 .NET 与存档。代码分别从 `dc46c19` 和第七批树重放补丁，均得到最终树，工作区代码摘要已核对。说明文档单独维护，用户仓库未提交。

仓库根目录运行 `python3 scripts/check_architecture.py`，在 `scripts` 目录运行 `python3 -m unittest -v test_check_architecture test_save_evidence`。脚本编译用 `python3 scripts/verify_demo_players.py TestResults/demo-scripts`，存档见[分级命令](save.md#12-回归与发布报告)。每次使用新的输出目录。原始命令、失败尝试、用例统计和版本指纹可查机器记录，临时路径以 `$TMP`、`$RUN`、`$SRC` 表示。
