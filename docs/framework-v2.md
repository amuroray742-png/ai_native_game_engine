# 通用框架 v2 契约

本文件是当前契约，验证状态单列在[v2 验收索引](v2-acceptance.md)。v1 文档及材料仅保留历史证据，执行入口统一 v2，不静默迁移。

GridGame 和 PhysicsSandbox 单机由各自宿主通过 PlayHost 推进，联机由 GameWorker 的房间线程装配游戏、执行输入和推进 Tick。Gateway、Auth、Lobby 分别负责接入、身份和目录，远程客户端按权威观察恢复画面。公开与服务间连接使用独立版本的 Protobuf v2，CLI、场景、快照和回放仍按本文 JSON 文件契约读写。[服务器架构](server-architecture.md) · [线协议](server-protocol.md) · [验收总索引](acceptance-index.md)

## 公共边界

| 边界 | 职责及所有权 |
| --- | --- |
| Core 的 SimulationRuntime&lt;TCommand,TObservation,TState&gt; | 独占 IGameSimulation 与随机源；Create/Restore、Submit、Advance、Capture/GetState、ExportState、Dispose |
| IGameSimulation | Execute 处理单输入，Advance 推进游戏一次，GetState 提供隔离观察，ExportState 捕获完整游戏状态；Dispose 释放游戏资源 |
| TickResult&lt;TObservation&gt; | Tick、按序 InputResult、按序 GameEvent、该 Tick 的不可变 Observation；观察持有不可序列化的实例身份 |
| Hosting 的 IGameModule | Id/Version/Timing、Description、显式 CodeTypes/NativeLibraries、配置/命令/状态编解码和结果验证；Create/Restore 返回完整 IHostedGame |
| IHostedGame | 面向工具的完整运行时，不暴露规则/会话的配对；状态通过 JsonElement 隔离 |
| IPhysicsWorld / IPhysicsWorldFactory | 明确创建/恢复/释放世界；刚体操作、Step、查询、Capture；元数据离线校验与原生候选恢复分开 |

生成游戏的 Unity、Runner 与 Worker 共享同一份规则源码。联机 Worker 在房间线程按接收席位产生观察和事件。规则可通过 IPlayerGameInput 获取可信席位，通过 IPlayerGameView 决定个人可见内容，通过 IGameCompletion 表示自然结束。游戏的完整存档只用于读档和回放。[模板接入与房间设置](../templates/features/multiplayer/docs/multiplayer.md)

接口用于两个真实游戏共享边界；模拟、Hosting、Physics 与 Headless 没有反射扫描、Service Locator、自动插件发现或通用系统调度。Headless 是可复用库，Examples.Runner 是显式装配入口。框架项目不得引用 Example。

Unity 应用服务允许单独的、有边界的例外：`AiNative.UnityCore.Core` 是兼容层唯一的应用级单例，模块在场景装配或 `AfterInitialize(ICore)` 阶段按接口绑定依赖，运行阶段使用已绑定引用。该包的帧回调与定时器仅服务表现和应用工作，不替代 PlayHost 的模拟时钟；无头、回放、存档以及各对局所有权维持本契约。[生命周期及公开 API](unitycore-lifecycle.md)

## 时间、错误与保存边界

Unity 侧的 [Assets 资源包](unitycore-assets.md) 单向依赖 UnityCore，拥有本地资源、实例、池和场景；其异步关闭扩展不改变模拟时间、状态、文件协议和每局 PlayHost 所有权。

Unity 应用层的 [Network 包](../packages/com.ainative.unitycore.network/README.md)随 UnityCore 管理连接与请求。默认同时注册 HTTP 和 TCP，也可用 `NetworkModule.HttpOnly()` 或 `NetworkModule.TcpOnly()` 单独注册对应服务。外部 HTTP 实现可直接构造 `HttpResponse`，传入的响应头和正文由实现方交给调用方。每条 TCP 连接的 Socket 由独立的收、发线程处理，发送任务数和待写字节持续超过任一水位时告警并继续接单，默认水位分别为 256 和 4 MiB。默认单条正文上限为 8 MiB，连接可回收常用 256 字节发送缓冲；发送线程只合并已排队的小帧，单次最多 32 条、8 KiB，按实际写完整的帧结算。主线程回调借用只读接收正文，需要在回调后持有时显式复制。接收预读受条数和正文字节预算约束，完成通知与消息交付由主线程驱动。对端半关闭后，主线程先交付已接收消息，再限时写完回调提交的回复。正常关闭按完整帧的最终实际写入结果结算，主线程不等待工作线程退出；强制退出只保留当时已发布的成功前缀，其余未结算发送取消，后台仅回收资源。已取消的 DNS 解析不阻挡关闭与重启。应用消息通过独立接口交付，模拟输入仍须由宿主提交。

`Submit` 分配连续输入序号并入队。`Advance` 消费调用开始时全部排队输入，按序执行，再推进一次游戏并发布结果。即使无输入也增加 Tick。输入结果携带输入序号，`TickResult` 携带 Tick，回合属于具体玩法状态。运行时禁止重入，包括 Tick 回调期间的提交、推进、观察与保存。

[模拟队列](../src/AiNative.Core/SimulationRuntime.cs)直接保存命令。不可变值允许共享。可变对象及其引用的数据必须独占转交，调用方仍需编辑的数据由适配器在提交前转换成独立命令。球赛适配器在提交时读取 JSON 值，原文档释放或缓冲区复用不会改变待执行的输入。

手动模式 ticksPerSecond=0、DeltaSeconds=0；固定频率为创建时确定的整数频率，PhysicsSandbox 为60。Core 不访问墙上时间。宿主决定何时调用 Advance，并负责采样与追赶，不在 Core 引入累积器或系统调度。

固定频率宿主把实时输入交给提交后下一个尚未执行的 Tick。同一 Tick 开始前的多条输入按提交序号消费一次，补步和暂停均沿用这条规则。桌面单机球赛在本机采样摇杆和跳跃，联机球赛按命令携带的目标步执行。[球赛操作说明](../examples/unity/PhysicsSandbox/README.md)

业务拒绝须保证该输入不改变游戏状态或消耗随机数；Core 检查随机不变量，游戏测试验证状态不变量。后续输入、计时与物理继续运行。意外异常使实例故障，后续正常操作失败，只有释放可继续。计数溢出明确失败；Submit 溢出发生在入队之前。

ExportState/StateCodec.Encode 只在健康、无待处理输入时成功。物理 Save 还要求碰撞已消费，删除后已完成下一次 Step；不会为保存自动执行输入。CaptureGameState 用于验证中有待输入的检查点，不是可恢复快照：这种检查点只有完整操作前缀才能解释，不能传给恢复入口。

游戏负责观察的不可变投影；运行时不会为每 Tick 自动复制完整物理世界。快照和逐操作验证才捕获完整状态。Dispose 幂等；释放后的模拟/物理操作抛 ObjectDisposedException。恢复先验证外层和环境，再建候选、重建刚体、恢复内部状态、核对完整状态，失败释放候选；原对局由调用方保持，成功才替换并释放旧实例。

### 跨宿主一致性要求

- 一个运行实例只有一个推进者。固定步 Unity 宿主每个渲染帧最多补四步。暂停保留队列和已有积压，回调重入不得刷新额度。跨局替换后丢弃旧局的迟到回调。两条路径共用内部实现的进度见 [P0-04](architecture-remediation.md#p0-04-共享固定步驱动)。
- 计算冷却等可执行条件时使用命令将要生效的目标步。显示秒数不参与规则裁决。提前预测、迟到输入和重放都须保持相同规则。对尚可修订的步，永久奖励与外部写入等到权威确认。
- 队列中的命令、历史帧、缓存结果与外部可写对象相互隔离。所有权转移后发送方不得再写。借用只在明确的有效期内使用。模拟完整性丢失时停止推进与捕获。已经确认的结果不会因后续投递失败被撤销，联机故障分流见[命令结果与故障](server-protocol.md#命令结果与故障)。

### 玩家进度与精确恢复

[玩家存档](save.md)可以承载经迁移的业务进度、续玩检查点或一份 v2 快照。允许重开关卡不能被解释为恢复原局。读取嵌入的快照仍须核验游戏与配置、环境、运行时计数、时间与玩法状态的一致性。回放按起点和操作序列复验。离线比较可跨环境，但不得放过单份数据自身的矛盾。

快照和回放检查点共用 [StateCodec.ReadGameState](../src/AiNative.Hosting/StateCodec.cs)。玩法状态重复保存运行时字段时，可实现 [IRuntimeStateValidator](../src/AiNative.Hosting/IGameModule.cs) 以便在离线读取阶段核对。球赛逐项核对 Tick 和随机状态，重新计算哈希也不能让矛盾数据通过。精确恢复仍会验证环境并重新导出候选。文件版本和字段不变。[球赛反例](../tests/AiNative.Tests/ArenaStateBoundaryTests.cs) · [跨环境对照](../tests/AiNative.Tests/HostingTests.cs#L215)

同局试调必须关联实际实验配置，实验记录与正式玩家进度隔离。恢复流程分开报告候选局安装和续玩位置持久化。具体宿主的待验证路径见 [P0-06](architecture-remediation.md#p0-06-试调与存档) 和 [P0-07](architecture-remediation.md#p0-07-已安装对局与续玩位置)。本轮没有修改 v2 数据格式。

## Jolt 最小范围

桌面 Unity 准备阶段先校验当前平台的原生清单、ABI 5、固定的 Jolt 与 joltc 提交及库文件 SHA-256，失败时停止复制并提示重建。运行时 `SupportsPrediction` 还会核对实际加载的完整身份与预测接口。库缺失或不匹配时，联网客户端仍可播放权威快照。每个世界独占原生刚体和接触读回缓冲区，已发布的观察和接触列表在后续物理步保持不变。

第三方依赖默认集中在 [`third_party/`](../third_party/README.md)：原生构建脚本获取 `JoltPhysics/` 与 `joltc/`，NuGet 恢复使用 `nuget/`。`native/jolt/` 保留项目维护的服务、扩展和补丁，`artifacts/` 保存构建产物；依赖目录调整不改变公开物理契约或版本锁定。

固定 Jolt 5.6.0，提交 e77f175595e64cb44218cc9d9d56fc365ad0e36a。项目 C ABI 5，单精度、每 Tick 一次更新。基础接口迁移至 joltc 提交 `2bbcf73b1bec261e0351814662922f1b4784454c`，当前分层及验收见 [托管物理迁移](managed-physics-migration.md)，前一轮证据保留在 [joltc 迁移](joltc-migration.md)。`IPhysicsWorldFactory.Create(int workerThreads = 0)` 显式指定 0..16 个工作线程，0 在调用线程执行；PhysicsSandbox 场景必填 `workerThreads`，示例取2。单个世界仍要求宿主串行调用；独立世界可并发推进，每世界拥有临时内存与任务系统。支持球体/盒体、静态/动态刚体、创建/删除、冲量、位姿/线速度/角速度/休眠查询、接触开始/结束。size 是盒体半尺寸，球体使用 size.x 作为半径。上限1024刚体、4096刚体对/接触约束；容量不足明确失败。默认动态刚体按离散方式推进。显式使用 `BodyMotion.DynamicLinearCast` 的动态刚体启用连续碰撞，启动门槛为内半径的 10%，允许穿入系数为内半径的 1%。没有角色控制器、车辆、关节、软体或 GPU 物理。

CMake 关闭示例、测试、调试渲染、profiler、GPU/CPU compute 扩展、LTO、double；启用受控浮点和异常边界。所有有效 BOOL、编译/链接 flags、编译器识别、实际 compile_commands、源提交、恢复补丁与二进制摘要进入原生构建材料。Runner 注册延迟的绝对路径 DllImport resolver，实际加载与哈希均来自 AppContext.BaseDirectory；仅注册不加载原生库。其他宿主必须保证同样的身份与加载位置一致性。运行身份包含 native-build.json 与实际原生库内容摘要；Windows/Linux 的构建身份分别记录。

C# 的 BodyRegistry 唯一拥有实体映射、BodyID 分配 generation 和退役映射，JoltWorld 持有原生 SafeHandle。原生世界仅拥有原生刚体、临时分配器、任务系统与接触缓存；并行碰撞回调通过互斥锁收集，更新完成后才读取；全局 Jolt 类型初始化受世界引用计数保护。原生回调只收集事件，异常延迟到 Update 返回后报告，不穿过 Jolt 更新锁执行 C#。原生事件只携带 BodyID；更新后由 C# 映射为实体，按稳定实体ID、子形状ID和事件类型归并排序。事件转换失败使世界故障。已删除 BodyID 的托管映射保留到接触消费，分配时避开未消费ID，防8位generation绕回串实体。

C# PhysicsSnapshotCodec 编码物理恢复 blob：格式标识 0x344a4e41、固定 workerThreads、ID分配generation、按实体排序的对象定义/材质/质量及BodyID，随后为原生捕获的 Jolt 全局、刚体、休眠与接触缓存。旧 ABI 或旧 magic 明确拒绝并重新生成材料，外层文件协议与球赛 CLI 游戏版本保持不变。`state.physics.workerThreads`、blob 内线程数和场景配置必须一致，均进入状态或配置摘要；同构建同环境复现以同线程配置为边界。JoltWorldFactory 在 C# 中校验元数据、创建候选、重建对象、恢复内部状态并核对完整快照；失败 Dispose 候选，不接触调用方原世界。固定版本的结构预读验证 All 标志、有限数、活体引用、重复ID、数量、合法接触/子形状、CCD 接触缓存的数量、物体模式与子形状引用、禁止关节约束、完整EOF。仅恢复位姿速度不符合此契约。

Jolt 原始 BodyManager::RestoreState 使用手动锁，不保证读取异常时解锁。构建脚本在 build 目录生成单一翻译单元副本，将该作用域改为 RAII 解锁；原始源码 checkout 保持精确固定提交和 clean。补丁脚本与生成源摘要进入构建身份。同时对线程池启动失败增加停止和回收补丁，并用独立子进程故障注入验证。MSVC 对 joltc 与项目边界使用 `/EHs /EHc-`，避免假设所有 C 接口均不抛异常而省略清理。升级 Jolt/joltc 必须重新审查结构布局与补丁，不能只改版本字符串。

原生复用 joltc 的 Update2、TempAllocator 及物理设置 Get/Set；临时分配器初始 16 MiB，使用上游 malloc fallback，配置进入构建清单。专用扩展仅保留完整内部状态、单线程 jobs、异常安全创建与最终 registry 清理。

球赛的 `ArenaModule` 将 Unity 的强类型会话和 CLI 接到 `ArenaSimulation`。游戏版本 3 的单机状态保存席位、生命、摇杆、跳跃冷却、终局步、随机数、下个实体编号、待增删刚体及完整物理快照。刚落洞或掉落时，待变更列表描述已经公布、将在下一次物理步同步到 Jolt 的物体，读档会恢复这一边界。[球赛状态编码](../examples/AiNative.PhysicsSandbox.Hosting/ArenaData.cs) · [物理观察](../src/AiNative.Physics/PhysicsTypes.cs)

PhysicsSandbox 游戏 JSON 中的有限 binary32 数值沿用 .NET CLI 的最短可往返十进制表示。Mono 的写入长度、负零及接近两个浮点值中点时的读取结果会与 .NET 不同，球赛适配在 Mono 中使用显式的最近值、同距取偶规则，保留负零。物理后端使用 ABI 5。[数值编解码](../examples/AiNative.PhysicsSandbox.Hosting/PhysicsJsonFloat.cs)

## v2 文件协议

所有输入严格检查 UTF-8、重复/未知/缺失字段、非配对 Unicode 和字段类型。Int32 使用整数字面量，不接受指数、小数或 `-0`，零只接受 `0`；此限制不改变物理 binary32 负零的保留规则。非负 Int64/UInt64 用无前导零的 ASCII 十进制字符串。摘要为64位小写 SHA-256。对象属性按 ordinal 排序；模块规范化配置与领域状态（例如实体按ID排序），数组中有业务顺序的事件/操作保持原顺序。

场景：

```json
{"formatVersion":2,"gameId":"grid-game","gameVersion":1,"configuration":{"width":5,"height":5,"obstacles":[],"units":[{"id":1,"side":"A","position":{"x":0,"y":0},"health":4},{"id":2,"side":"B","position":{"x":2,"y":0},"health":4}],"actionPointsPerTurn":2,"attackDamage":2}}
```

具体配置与操作以[GridGame](../examples/data/grid.scenario.json)、[PhysicsSandbox](../examples/data/physics.scenario.json)为可执行材料，games/describe 提供模块与能力描述。协议版本与游戏版本是两个不同维度：JSON 外层为 2，GridGame 游戏版本为 1，PhysicsSandbox 球赛游戏版本为 3。球赛场景包含 2～4 个席位、掉落间隔、每批和全场上限及物理工作线程数。旧游戏版本 2 的自由沙盒材料可在对应旧提交读取。

命令文件：

```json
{"formatVersion":2,"operations":[{"op":"submit","command":{"type":"EndTurn","side":"A"}},{"op":"advance"},{"op":"advance"}]}
```

每次 advance 消费所有待处理输入，文件末尾必须无待处理输入；提交可以为零或多条。整个文件校验通过后才创建/恢复并执行运行时，非法后缀不会执行合法前缀。

快照字段：

| 字段 | 含义 |
| --- | --- |
| formatVersion / gameId / gameVersion | 外层协议与显式模块注册身份 |
| configuration / configHash | 内嵌规范化配置及内容摘要 |
| runtime | tick、submitted、processed、pending、ticksPerSecond、randomAlgorithm、randomState |
| state | 模块完整恢复状态，球赛包含玩家、掉落和 Jolt 检查点 |
| stateHash | gameId/gameVersion/configHash/runtime/state 的规范 JSON 摘要 |
| environment | runtime、os、architecture、buildHash、components（实际加载代码/原生材料摘要） |

保存时 submitted=processed、pending=0；tick不等于输入数。tick=0 时 processed=0；随机算法为 Core 指定 SplitMix64 版本。输入序号从1连续分配，恢复保留当前随机内部状态而非重新播种。stateHash排除environment、实例身份、表现数据；诊断数据单列在物理blob之外，但也纳入证据完整性检查。

回放含 formatVersion、initialSnapshot、commands、initialCheckpoint、checkpoints。每个操作一个检查点，字段为 operationIndex、runtime、state、stateHash、result。初始索引为null；提交结果含 kind=submitted/sequence；推进结果含 kind=tick/tick/inputs/events。inputs记录 sequence/accepted/error，事件字段归模块所有。提交检查点不改变状态和随机；推进检查点处理所有待输入并增加一个Tick。

读取回放验证结构、摘要、状态不变量和计数连续性，不在解析中执行玩法。物理离线检查验证blob外层与对象元数据、诊断ID和motion一致；原生内部状态的完整结构和可执行性在恢复时验证，离线compare不加载Jolt，不证明任意人为构造blob可恢复。合法记录的期望与真实执行分歧属于 ReplayDivergence；损坏结构或摘要属于 InputError。

## CLI 和比较语义

交互式 `session` 的逐行请求、动作查询、存档槽和复现工具见[交互协议](agent-play.md)。它复用 v2 快照与命令，文件格式保持不变。

- `games` 列出模块，`describe --game ID` 描述模块。`describe --scenario FILE` 经游戏模块校验和规范化配置后输出 `ScenarioDescribed`，其中 `data` 提供游戏标识、整数版本和配置摘要，供部署工具复用。
- `run (--scenario FILE --seed N | --snapshot FILE) --commands FILE`，可带 `--snapshot-out FILE`、`--replay-out FILE` 和 `--trace MODE`。
- inspect --snapshot FILE；replay --input FILE；恢复类入口可带 --expect-config SCENE。
- compare --expected RECORD --actual RECORD。要求相同模块、配置摘要、初始状态摘要、规范操作序列；输入不一致为 ComparisonInputMismatch。

默认 `--trace full` 保留每个操作的完整检查点，只有这种模式能写出供 `replay` 与 `compare` 使用的 v2 回放。三种诊断模式也逐项检查相邻状态，保留初始、最后可信检查点和计数，支持正常结束时的 `--snapshot-out`。它们在 `data.trace` 标明模式，`data.verifiedOperations` 表示通过校验的操作数，N 是正的 Int32。

| 诊断模式 | 输出与恢复 |
| --- | --- |
| `digest` | `data.samples` 按操作记录从 0 开始的 `operationIndex`、`stateHash` 与规范化 `result` 的 SHA-256 `resultHash`。 |
| `interval:N` | `data.initialSnapshot` 和 `data.commands` 保存初始快照与完整输入。每 N 次推进后在 `data.samples` 保存操作索引和可恢复的 `snapshot`。从该快照续跑时取索引之后的操作，重建可信前缀时止于 `verifiedOperations`。 |
| `tail:N` | 顶层 `checkpoints` 仅保留最后 N 个已验证操作。失败操作的索引见 `location.operationIndex`，尾部可能含尚未推进的提交。 |

摘要与周期模式的顶层 `checkpoints` 为空，尾部模式的 `data.samples` 为空。三者都需读入命令文件、逐项捕获并校验状态。摘要和周期记录仍随局长增长，尾部模式仅限制留存的检查点数。

除帮助外 stdout 为一份 formatVersion=2 JSON，包含 status/category/code/message、location、accepted/rejected、comparedCheckpoints、initialCheckpoint/checkpoints/finalCheckpoint、observation/data、divergence、artifacts。成功0，宿主/模拟故障1，输入错误2，分歧3。stderr单独诊断，输出流故障不回滚已发布文件。

处理顺序：参数 → 所需输入文件及各自结构/版本/领域验证 → expect-config → 当前环境/严格匹配 → 输出预检 → 创建或恢复 → 执行/逐点验证 → 顺序发布。v1 的全文件错误优先级不再作为当前契约，v2每个文件在读取时完成验证；任何输入错误均发生在执行前。协议字段错误携带路径，回放分歧携带首个operationIndex；执行期间故障携带当前操作索引，创建/初始捕获前故障索引为空。错误原生库版本返回 HostFailure/NativeLibraryIncompatible，消息包含 NativeLibraryVersionMismatch。内部物理候选恢复失败分类为模拟故障并清理资源。

replay重新执行且在首个分歧处停止，保留实际可信前缀；compare纯比较已有证据，允许来源环境不同，包含来源身份和首个字段差异。二进制差异路径包含state.physics，长值用前缀与摘要代替整段base64。compare不冒充跨平台恢复验证。

输出预检不创建目录、不覆盖已有目标；同目录临时文件写完关闭后禁止覆盖发布。不提供多文件事务：后续发布失败保留已成功文件并只列出实际制品。

## 表现策略

SequentialPresentationQueue要求同实例连续Tick，BeginNext→检查IsActive→应用UI/动画→Complete。只使用该帧自带观察。Reset后旧帧无法Complete或继续写新对局。

[Unity Play](unity-play-host.md) 与 CLI 共用 `GameRegistry.ReadScenario`。GridGame 的 `CreatePlay` 返回同一会话的强类型入口和工具协议视图。场景宿主向 `IPlaySession` 提交类型化命令并接收 `AdvanceTick` 的帧，CLI 从 `IGameModule.Create` 取得 `IHostedGame`。GridGame 的跨帧验收使用 `HostVerification.RecordSteps`，通过实际场景入口执行每个操作，在交还最后一个检查点前冻结终局状态。

强类型 `PlayHost.Pump` 和 `GameSessionView` 的本地固定频率会话共用 [FixedStepDriver](../packages/com.ainative.unity/Runtime/FixedStepDriver.cs)。宿主每帧驱动一次，每次最多四步，余量留到下帧。暂停保留已有命令和积压，不累计暂停时长。手动回合仍由宿主显式推进。提交一步后先扣除其时间，再调用呈现代码。切局和关闭立即取消旧批次，外层调用返回前禁止递归推进或提交。

`PlayHost` 在每步前依次用最近的观察检查 `shouldStop`、调用 `collectStepInputs`，把额外输入按序排在已有输入之后。命中停止条件或采样回调抛错时保留未用时间，异常向上传播。输入可能部分入队、模拟推进失败或观察生成失败时将本局标为故障，须换局才能继续。成功提交后的 `stepCompleted` 或 `Present` 可以切局或关闭。呈现异常结束本批并向上传播，已提交步保持有效。`GameSessionView` 确认终局后清空余量、停止输入，故障局不得保存。单机球赛在第 1、13、25…步前让电脑决策，并停在胜负确定的那一步。

验收模式在实际提交返回后和每个单步完成后调用 `HostTraceRecorder`，从同一会话捕获状态并核对相邻操作。推进中的停止判断、输入采样和输入入队阶段禁止替换或释放宿主。CLI 的主动驱动与 Unity 的被动记录使用同一检查点与回放编码。球赛的运行和验证入口见[PhysicsSandbox](../examples/unity/PhysicsSandbox/README.md#验证)。

RealtimePresentationBuffer保留Previous/Current两个观察，插值由表现适配按时间设置完成。PresentationEvents独立FIFO，含输入结果和事件，不附带历史完整观察。TakeEvents只取一次，延迟回调执行前检查IsActive；Reset清空旧批次并更换generation。IsAt检查当前指定Tick及该Tick事件已取出，宿主仍负责应用完成与相机/UI刷新。不会无限保存历史画面，也不会为截图清空未来所有表现。

## 重新生成与兼容

Hosting 的结果编码、观察/状态编码及顺序帧交付失败后，通过运行时的 `MarkFaulted` 显式终止实例。此入口用于弥补编码发生在模拟 Tick 提交之后的边界：不回滚已提交 Tick，不允许继续提交、推进或捕获状态。Core 不依赖 JSON 或宿主实现。CLI 在创建/恢复与执行阶段遇到模块抛出的协议异常时报告 SimulationFailure（退出码1），保留原错误码、字段路径、当前操作索引及最后可信检查点；输入预检中的同类异常仍为 InputError（退出码2）。

恢复候选在发布前同时核对完整游戏状态与 runtime 的 Tick、submitted、processed、pending、Timing 和随机状态；不一致释放候选，分别报告 `RestoreStateMismatch` 或 `RestoreRuntimeMismatch`。检查不修改旧会话。

不运行v1文件、不静默转换计数。按examples/data配置创建v2场景和操作，经run重新生成快照/回放。改变框架、游戏、适配、原生二进制或构建配置会改变身份；旧材料在严格恢复时明确拒绝。协议错误UnsupportedVersion提示重新生成。历史测试/CLI行为到v2的映射与实际证据见[v2验收](v2-acceptance.md)。
