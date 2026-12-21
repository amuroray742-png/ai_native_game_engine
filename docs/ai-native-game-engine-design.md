# AI Native 游戏引擎设计思路

[配置管理](configuration.md)由独立工具处理 Excel 与 JSON，纯 C# 配置库负责摘要校验和只读数据。宿主把已经验证的玩法值装配为 v2 场景。

[本地化](localization.md)把客户端译文和参数校验放在词表中。每个 Unity 应用独立保存语言选择，切换语言只刷新表现，模拟和协议沿用原值。

模拟、时间、快照和回放遵循[通用框架 v2 契约](framework-v2.md)。GridGame 与 PhysicsSandbox 球赛都有 Unity 和 CLI 入口。历史阶段 4 的记录注明了当时使用的 Windows Player 和玩法版本。[GridGame 宿主](unity-play-host.md) · [PhysicsSandbox 球赛](../examples/unity/PhysicsSandbox/README.md) · [阶段 4 交付](phase-4-delivery.md)

长期设计与[架构与代码规范](engineering-guidelines.md)共同约束后续实现。取舍见[架构决策](architecture-review.md)，从 `dc46c19` 到目标的具体差距见[整改计划](architecture-remediation.md)。边界变化必须同步契约、验证与验收说明。

第一人称移动、拖动环顾、坐姿限位和沿墙滑动共用可选的 [3C 模块](../packages/com.ainative.unitycore.3c/README.md)。游戏提供输入权限、碰撞数据和联机位置裁定。

## 1. 目标与取舍

工程为不同类型游戏提供可观察、可操作、可复现、可验证的玩法内核与工具链。通用性来自明确的游戏实现与宿主装配边界，不把网格、攻击、回合或刚体强加给所有游戏。GridGame 和 PhysicsSandbox 分别验证手动回合制与固定频率实时物理。

模拟内核 AiNative.Core 保持纯 C#，不依赖 Unity、文件、网络、JSON、物理实现或任何 Example。物理由需要它的游戏显式调用。Unity 表现层可以通过[可选 FMOD 模块](../packages/com.ainative.unitycore.audio/README.md)播放音效和音乐，游戏负责声音资源与触发时机。通用 ECS、模拟系统调度与插件发现均在当前范围之外。Unity 应用侧由 Assets 管理资源，uGUI 模块基于 UnityCore 与 Assets 管理窗口和输入，两款游戏均已接入。[资源契约](unitycore-assets.md) · [UI 契约与验收](unitycore-ui.md)

GridGame 和 PhysicsSandbox 都通过 Gateway、Auth、Lobby、GameWorker 分进程联机。房间共用准入、离房和跨网关恢复，PhysicsSandbox 的专用 Worker 在房间线程推进 Jolt，Unity 客户端结合本地预测和权威快照插值显示球场。Actor 各自拥有业务状态，Worker 的每个房间独占线程推进权威模拟。S1–S6 已验证角色基础、房间分配、故障隔离与跨网关恢复；迁移后的 Protobuf v2 双客户端在 Windows Editor 和 IL2CPP Player 中完成对局。[服务器架构](server-architecture.md) · [分阶段证据](acceptance-index.md#gridgame-联机服务器) · [迁移验收](server-protobuf-acceptance.md)

固定步游戏可以分别接入两项能力。客户端的 `RealtimePrediction` 支持局中关闭和恢复本机预测。服务端的 `FixedStepRollback` 按房间保存检查点、补入迟到输入并重放，由玩法负责发布修订后的结果。客户端可以用公共的 `ButtonInputSender` 在持续键变化时提交，并按可配置的步数补发到松手获得确认。球赛接入公共的 `TargetStepInputQueue`，按席位缓存目标步输入。同一批迟到输入只在与已用状态有差异时触发一次回算。球赛创建房间时固定窗口，各玩家可以分别选择是否预测。[本地预测](realtime-prediction.md) · [服务端回算](server-rollback.md)

Unity 应用侧的 [Network 包](../packages/com.ainative.unitycore.network/README.md)管理 HTTP 请求与 TCP 消息连接。应用层按完整消息消费数据，游戏宿主拥有命令解释和推进权。Unity 联机会话可通过 [RoomLatencySimulator](../packages/com.ainative.unity.multiplayer/Runtime/RoomLatencySimulator.cs) 分别模拟上行和下行延迟，球赛用它驱动手动测试和自动验收。

PhysicsSandbox 桌面单机由一名玩家和三个电脑对手参赛，联机由 2～4 名玩家参赛。`RoomWorkerService.CreateRealtimeMatch` 在房主开始后固定参赛席位，每人控制自己的球。玩家掉线时只撤销该席位的输入。服务器重演移动、随机掉落和生命变化，并在回算窗口结束时确认最终胜负。单机、CLI 与联机共用球场、掉洞、生命、跳跃和中立物规则。[球赛协议](server-protocol.md#physicssandbox-实时房间)

Unity 联机包的 [RoomInvitation](../packages/com.ainative.unity.multiplayer/Runtime/RoomInvitation.cs) 和 [RoomEndpoint](../packages/com.ainative.unity.multiplayer/Runtime/RoomEndpoint.cs) 供两个示例及新游戏模板解析房间码和地址。棋盘沿用两段码，球赛与模板带游戏 ID。双客户端验收通过 [TwoClientRun](../packages/com.ainative.unity.multiplayer/Acceptance/TwoClientRun.cs) 原子发布邀请码并等待双方完成指定步骤。示例的 Editor 构建入口将场景与准备动作传给 [StandaloneAcceptanceBuild](../packages/com.ainative.unitycore.assets/Editor/StandaloneAcceptanceBuild.cs)，由它设置后端、图形 API、构建 Player 并恢复工程设置。

Unity 应用层另有 `AiNative.UnityCore`，用于显式模块装配、日志和表现回调调度。仅其 `Core` 允许应用级单例，模块由该实例拥有，在明确的依赖绑定阶段按接口查询服务。该例外不扩展到纯 C# 内核与玩法，也不接管每局 PlayHost、物理世界或权威 Tick。[UnityCore 生命周期](unitycore-lifecycle.md)

新增 Hosting 是为了让两个游戏共享协议、记录和表现辅助；新增 Physics 是为了隔离游戏规则与原生实现；保留专属协议适配是为了让共享库不认识游戏字段。可移植库保持 netstandard2.1/C# 9，工具使用 .NET 10。

## 2. 架构与所有权

下图表示现有示例的核心依赖。箭头从使用者指向被依赖方。运行时服务的启动顺序另按服务提供者优先计算。

```mermaid
flowchart TD
    Runner[Example Runner 显式装配] --> Headless[Headless 文件与 CLI]
    Headless --> Hosting[Hosting 协议与验证]
    Hosting --> Core[Core 泛型运行时]
    Runner --> GridAdapter[GridGame.Hosting]
    Scene[GridGame Play 场景] --> GridAdapter
    Scene --> PlayHost[AiNative.Unity]
    PlayHost --> Hosting
    Runner --> PhysicsAdapter[PhysicsSandbox.Hosting]
    ArenaMatch[LocalArenaMatch] --> PlayHost
    ArenaMatch --> PhysicsAdapter
    ArenaMatch --> Jolt
    GridAdapter --> Hosting
    GridAdapter --> Grid[GridGame 规则]
    Grid --> Core
    PhysicsAdapter --> Hosting
    PhysicsAdapter --> Sandbox[PhysicsSandbox 规则]
    Sandbox --> Core
    Sandbox --> Physics[Physics 契约]
    Runner --> Jolt[Physics.Jolt]
    Jolt --> Physics
    Jolt --> Native[原生 Jolt 桥接]
```

游戏模块创建/恢复完整运行时，宿主不自行配对会话和规则。运行时独占游戏实例，物理示例独占物理世界。Dispose 幂等，释放后操作失败；候选恢复完全验证后才可替换旧对局。没有跨对局的可变玩法静态状态；Jolt 全局类型注册仅由原生世界引用计数管理。

独立游戏通过 Git 子模块锁定框架。游戏仓库拥有规则、场景和模块注册，Unity 和 CLI 编译同一份规则源码。框架创建的所有 Unity 游戏都由 `Game.Play` 引用 UnityCore。规则和命令行程序保持纯 C#。脚手架按游戏的 `game.json` 准备可选的 Jolt 和联机依赖，创建后仍能逐项添加。服务端接入工程与部署配置归游戏仓库维护。[新项目模板](../templates/singleplayer/README.md)

每个接入 Unity 的 Example Game 拥有独立工程，位于 `examples/unity/<Game>/`。该游戏独立维护 `Assets/`、`Packages/`、`ProjectSettings/` 和插件集合。GridGame 工程只装配 GridGame，PhysicsSandbox 在自己的工程装配 Jolt。两者复用 Core、Hosting 和无头验收工具，玩法及表现代码归各自示例。

### 应用装配目标

游戏入口显式创建本游戏的服务。应用持有 UnityCore，场景持有视图和相机，对局持有规则运行时，窗口持有 Presenter 和租约。可选的档案及存档槽会话可跨场景和多局。UI、Assets、输入、语言和存档之间的业务协作由游戏编排。单个模块无需知道整个游戏流程。

采用[显式服务依赖与稳定拓扑排序](architecture-review.md#q44-服务依赖排序)。提供者先启动，依赖者先释放。保留各模块并行初始化自身资源，全部完成后才绑定依赖。[第 04 批](architecture-batch-04.md)已移除 `ModuleOrder` 和依赖静态事件的装配流程。[第 05 批](architecture-batch-05.md)将独立游戏的 `Game.Rules` 与 `Game.Hosting` 分开。规则只依赖 Core 和可选的物理契约，游戏宿主装配具体工厂。两个 Unity 宿主已共用[内部固定步驱动](architecture-batch-03.md#共享固定步驱动)。[模块报告](unitycore-lifecycle.md#查看模块依赖)按实际注册说明服务提供者与启动顺序。依赖边界由[声明检查、实际编译和行为回归](architecture-batch-08.md#依赖和构建隔离)共同核对。模板及示例的迁移范围见[整改计划](architecture-remediation.md)。

### 2.1 时间、输入与故障

[Input](input.md) 在模拟之外采样玩家操作，独立处理权限与缓冲。游戏将操作转换为命令，宿主沿用现有的 Submit 与 Advance。动作的事件序号、输入快照和输入时间各自独立于模拟记录。

输入序号、已处理输入数、模拟 Tick、玩法回合相互独立。Submit 只排队。Advance 按序消费调用开始时全部输入，然后调用游戏推进一次，再发布绑定 Tick 的不可变观察、有序输入结果和事件。空输入也推进；调用期间不可重入。Core 不读系统时间。

时间设置在创建时固定并进入记录。GridGame 的手动模式步长为零，回合由 EndTurn 规则决定。PhysicsSandbox 以 60 Hz 推进，每步依次处理输入、执行一次 Jolt 更新、消费排好序的碰撞事件。Unity 宿主每个渲染帧最多补四步，输入归入提交后下一个尚未执行的 Tick。支持暂停的固定步宿主会保留待处理输入和已有积压，继续后的第一步按提交序号消费队列。

业务拒绝不修改该输入的状态、不消耗随机数，后续输入与物理仍执行。意外异常使运行时进入故障状态，不能继续推进或保存；CLI 保留最后可信检查点，不把故障步骤算作已完成。

### 2.2 三类状态

观察是面向消费者的隔离投影，每 Tick 不强制导出完整世界。表现数据由适配维护，插值、镜头、动画不裁定权威规则。恢复状态包含全部影响后续执行的信息，在明确保存/验证时捕获。

顺序表现队列适合回合动画；实时缓冲只保留相邻两帧观察，输入结果与事件另行排队，覆盖画面帧不会丢事件。两者使用对局身份和 Tick；Reset 后旧回调失效。宿主在应用回调前检查有效性并负责相机/UI 刷新，截图对应指定 Tick，不要求实时世界永久停止表现活动。

### 2.3 保存与复现

[玩家存档](save.md)已接入计分模板、GridGame 和 PhysicsSandbox。存储、迁移、Unity 适配和开发工具分层，宿主决定何时导出。迁移长期进度、从关卡起点重开、精确续局各有独立语义。精确续局仍须匹配 v2 快照条件，平台证据见[存档回归报告](save.md#12-回归与发布报告)。

正式对局持有自己的配置。局中试调使用独立实验记录，实验状态不能写回普通玩家进度。安装候选局与更新最近续玩位置分别报告。宿主实现和反例见[试调隔离](architecture-remediation.md#p0-06-试调与存档)及[续玩位置](architecture-remediation.md#p0-07-已安装对局与续玩位置)。

保存只允许健康、输入队列为空、物理更新和碰撞消费完成的边界；保存不自动执行队列。通用外层包含协议/游戏版本、规范配置、时间、计数、随机与环境；具体状态和结果由模块编码校验。

Jolt 锁定 5.6.0 提交 e77f175595e64cb44218cc9d9d56fc365ad0e36a，单精度、固定工作线程数（0 为调用线程执行）、每 Tick 一次更新。底层 C 接口使用固定版本 joltc，C# 物理适配负责实体映射、快照元数据和候选恢复编排，原生层保留内部状态、资源清理与批量事件。每世界临时内存使用上游 joltc 接口，见 [物理分层迁移](managed-physics-migration.md)。完整状态保存对象定义、稳定 ID 分配、原生 Body ID 与内部模拟缓存，不能仅保存位姿速度。原生回调收集 BodyID 事件，更新结束后由 C# 映射、排序并交由规则消费；工作线程不回调 C# 玩法。

环境身份覆盖实际加载程序集、原生库、编译设置和恢复安全补丁。恢复/replay 严格匹配环境；compare 只比较同配置、同起点、同操作的证据，可来自不同环境。摘要排除环境标签、对局身份、表现状态，包含时间、计数、随机和完整游戏/物理状态。物理二进制差异明确定位到 physics 部分。

首批 Windows x64、Linux x64 各自保证同构建、同环境、同物理线程配置复现；跨平台比较单独记录，不据匹配扩大兼容承诺。统一 v2，无 v1 执行器或静默转换，旧材料需要重新生成。

## 3. Agent 能力与验证

CLI 提供 games / describe / run / inspect / replay / compare。输入先严格校验；协议错误、业务拒绝、模拟故障和比较分歧有独立语义。文件发布禁止覆盖已有目标，失败保留已发布制品并报告准确清单。各宿主自行读取文件和环境，Editor 和 Headless 共用 Hosting 的场景校验、记录与比较协议。

Windows 与 Linux 无头作业覆盖规则、随机状态、快照连续性、资源释放及真实 CLI，随后独立比较两平台制品。两个游戏另在 Windows Editor 核对宿主轨迹；单机 Player、人工试玩和双人联机分别登记被测构建和范围。[验收总索引](acceptance-index.md)

## 4. Agent 工作流与项目知识

### 4.1 角色与交付顺序

**需求澄清 → 调研与计划 → 实现 → 独立审查 → 自动验证 → 人工体验验收 → 知识沉淀**。

实现过程中可以提前运行检查；独立审查后的最终改动必须通过自动验证。若审查引入新改动，重新执行受影响检查。

| 角色 | 职责 | 交付证据 |
| --- | --- | --- |
| 人 | 明确玩法意图、范围与取舍，处理架构决策，验收体验 | 目标、接受条件、决策结论 |
| 主 Agent | 收集上下文、形成计划、拆分边界、组织验证 | 任务卡、接口约定、集成结果 |
| 实现 Agent | 在约定范围内修改，运行相关验证 | 改动摘要、测试结果、复现入口 |
| 独立 Reviewer | 对照需求、边界和证据审查，识别遗漏和风险 | 问题清单与处理结论 |
| 自动门禁 | 执行编译、静态检查及相关测试 | 可重复执行的检查结果 |

写代码的 Agent 不承担最终独立审查。Reviewer 可以由另一 Agent 或人承担。并行仅用于边界明确、互不冲突且有实际收益的任务；涉及共享状态契约时先统一接口，再分派实现。并行任务使用独立工作区，集成后运行组合验证，不能仅拼接各自的通过声明。

### 4.2 任务与证据的最小模板

每项任务至少记录：

- 目标与动机，以及明确不处理的事项。
- 影响模块、依赖与必须遵循的架构边界。
- 可观察的验收条件、固定场景和复现入口。
- 实现与审查责任、尝试预算、需由人决定的事项。

交付至少记录：改动摘要、执行过的检查及结果、关联版本、必要的状态或视觉差分、未解决问题。不能将未执行检查写成通过，也不能仅凭编译成功关闭玩法任务。

默认同一失败允许三轮“假设、修改、验证”；每轮保存证据并缩小问题范围。预算用尽、无法复现、需要改变架构边界或验收目标时，由人决定下一步。失败材料至少包含场景、版本、命令序列、预期与实际结果；日志仅作为补充，避免大量无关内容污染上下文。

### 4.3 仓库知识与门禁

[AGENTS.md](../AGENTS.md) 提供执行入口，[CONTEXT.md](../CONTEXT.md) 解释领域术语。工程规范维护开发规则，模块契约定义对外行为，路线图安排先后，整改计划跟踪差距，验收索引记录实测版本。检查具体代码与配置后再判断现状。

每次工作结束，把已经验证的经验沉淀为规则、决策或回归案例，注明适用范围和变更原因。假设与待查信息必须明确标注，不能进入规范后被误认作事实。二进制截图等大型证据可存放在后续 CI 制品中，仓库保留可定位的索引与复现方式。

按[验证分层](engineering-guidelines.md#验证分层)选取 L0～L6，分别报告设计结论、代码整改与平台验证。历史报告按原口径保留。

根据影响范围选择检查层级，公共契约变化要覆盖所有相关宿主。测试通过是交付必要条件，不能替代需求与体验验收。初期使用命令行和仓库文件完成闭环；工单平台、外部项目管理和自动发布是后续独立集成，不是首版前置依赖。

## 5. 落地顺序

下表保留初始阶段划分，当前顺序见[工程路线图](roadmap.md)。阶段按证据推进，不预先承诺工期。阶段 0 的文档完成只代表设计基线建立，不代表实现或行为验证已经通过。

| 阶段 | 建设内容 | 退出条件 |
| --- | --- | --- |
| 0：设计基线 | 模块边界、最小接口、验证场景与任务规则 | 每项核心能力都有责任模块和验证方式，范围与接口无矛盾 |
| 1：无头玩法闭环 | 整数网格、移动、攻击、回合和胜负、确定性随机源 | 不启动 Unity 可完成一局；非法命令不修改玩法状态 |
| 2：复现与 Agent 工具 | CLI、查询、快照、回放、摘要与版本检查 | 同条件重复执行一致；保存恢复后连续运行一致；不兼容输入明确拒绝 |
| 2.5：通用框架 v2 | 两种时间模型、共享宿主、GridGame 与真实 Jolt Example | 两个游戏通过同一工具链；独立审查和双平台证据见 v2 验收索引 |
| 3：Unity 表现适配 | 输入转命令、状态呈现、动画、截图 | 两种宿主执行相同命令序列得到一致核心状态，表现速度不改变规则结果 |
| 4：Agent 交付闭环 | 任务模板、独立审查、CI 门禁与证据归档 | 数值调整、规则变更、Bug 修复各完成一次完整交付，均有可复现证据 |
| 5：扩展决策 | 更多实时玩法、联网、体素、ECS/GAS、Rust 的按需评估 | 每项扩展有产品需求或性能测量支持，独立形成设计与验收条件 |

首个验证游戏采用固定小型网格、双方单位和障碍物，支持移动、攻击、结束回合和胜负判定。重点验证规则边界与开发闭环；美术用最小占位资源，复杂寻路、技能树和内容生产不进入首轮。

扩展的启动依据如下：

- 更多实时玩法：使用 v2 固定步长与显式输入采样契约，按产品需求补充规则。
- GridGame 与 PhysicsSandbox 均已接入联机。JSON v1 与 Protobuf v2 的[六进程同负载对照](server-protocol-load-comparison.md)已完成。生产高可用与持久恢复各有启动条件。[工程路线图](roadmap.md) · [服务器演进设计](server-architecture.md#12-实施顺序与验收)
- 体素：产品需要可编辑空间，先验证世界数据量与修改语义。
- [可选纯 C# 状态机](../src/AiNative.Fsm/StateMachine.cs)依照 [Q49](architecture-review.md#q49-统一状态机)提供[独立示例](../examples/AiNative.Fsm.Sample/Program.cs)。由使用者持有并显式驱动，首版同步转换，恢复不重放进入副作用。基础模拟与简单游戏无需依赖它。
- ECS、GAS 及通用业务系统等到具体规模、维护成本或执行瓶颈有证据再评估。
- Rust：剖析证实 C# 热点无法通过更简单的局部改进解决，再评估互操作和维护成本。

## 6. 验收场景与收益测量

以下是各阶段实现必须验证的行为；已完成项与测试证据见阶段验收记录。快照、跨进程恢复和回放的本地证据见第二阶段 P2-T3–T5 记录；P2-T6 的[验收入口与证据索引](phase-2-acceptance.md)已有本地及远端 CI 证据，上传制品已核验。GridGame 的快慢表现对照见 [GridGame Play 验收](unity-play-host.md)。旧自由沙盒的暂停与读档记录见[阶段 3 历史验收](phase-3-physics-sandbox-unity-plan.md)。当前球赛另有[CLI、Editor 和 Windows Player 验证入口](../examples/unity/PhysicsSandbox/README.md#验证)。

| 场景 | 预期结果 |
| --- | --- |
| 无头完成一局 | 固定输入序列产生预期胜负，运行不依赖 Unity |
| 非法移动或攻击 | 越界、阻挡、无效目标或回合不合法时明确拒绝，不变更玩法状态与随机状态 |
| 重复执行 | 相同场景、版本、种子和命令序列在各检查点产生相同摘要 |
| 存读档连续性 | 执行前半段、保存、恢复、继续，与不中断执行的最终状态和随机状态一致 |
| 版本不匹配 | 不兼容的规则、配置或快照格式在替换当前状态前被拒绝 |
| 查询无副作用 | 查询前后权威状态摘要一致，返回数据不能成为外部修改通道 |
| 回放分歧 | 修改一个输入后能报告首个分歧及字段级差异，不只返回失败布尔值 |
| 宿主一致性 | 无头和 Unity 使用相同规则及输入时得到一致权威状态 |
| 表现独立性 | 改变动画速度、渲染帧率或关闭音效不改变玩法结果 |
| 配置应用 | 非法配置不发布，合法玩法配置在下一局选用，现有正式对局保持原值 |
| CLI 失败语义 | 错误输入和执行故障返回明确失败结果，机器输出不混入非结构化日志 |
| Agent 交付 | 数值、规则、Bug 三类任务均经过独立审查和相关检查，证据能重新生成 |

记录构建耗时、测试耗时、问题复现时间和人工介入次数，按同类任务和固定环境比较。另记录性能场景的运行耗时与内存，以及证据不足或回放失败的原因。首次测量用于建立基线，之后才设定合理改进目标。

不将 Token 消耗、代码行数或并行 Agent 数作为生产力目标；不承诺“十倍加速”或百人在线。测量重点是达到可验收结果的成本，以及结果能否可靠复现。

## 7. 参考来源与采用边界

1. [《你的游戏本身就是脚手架：如何让 AI Agent 读懂游戏并十倍加速迭代？》](https://zhuanlan.zhihu.com/p/2094179592684816169)：提供可复现状态、命令、无头模拟、外部化配置与反馈闭环的思路。本文将这些作为设计原则；单一 Fat Struct、具体工具能力与性能数字不直接照搬。
2. [LumioGames GitHub 主页](https://github.com/LumioGames)及其[主页 README](https://github.com/LumioGames/.github/blob/main/profile/README.md)：提供分层架构、Agent 分工、独立审查和仓库知识沉淀的参考。本项目首版不采用其多人在线体素范围或 Rust/C# 双层实现路线。

上述材料是设计参考，不据此推断二者存在实现关系或来源关系。外部项目主页中的愿景与阶段性测试不等于本仓库的能力证明。本文技术能力均需按阶段实现并取得验收证据，不能从第一阶段验证推断其余能力已完成。
