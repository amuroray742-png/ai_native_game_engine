# 工程路线图

第四阶段的[客户端本地化](localization.md)复用 Excel 配置工具，已接入 GridGame 和 PhysicsSandbox。开发工具支持同局试调及[翻译审核](localization-agent.md)，新项目可选装。新增语言时随目标平台复验字体与排版，见[验收记录](localization-acceptance.md)。

第四阶段在[配置管理](configuration.md)之后交付 Input 输入系统。[七个 PR](input-review.md#q53-交付顺序)覆盖纯 C# 输入库、Excel、Unity 适配、两款示例、Agent、回放与编辑工具。[使用和验收](input-tools.md)列出复现入口及证据边界。Windows 图形执行机、实体手柄与移动设备仍待验收。

2026-12-01 已完成 JSON v1 与 Protobuf v2 的六对 Windows 六进程业务负载对照，并对首次登录和入房分别补测。查房帧缩小约 71%，两版的断线恢复耗时接近。当前保留服务器实现与重连策略。PhysicsSandbox 单机球赛与本地联机部署见[试玩说明](../examples/unity/PhysicsSandbox/README.md)。[实测报告与原始证据](server-protocol-load-comparison.md) · [全仓验收索引](acceptance-index.md)

## 1. 六进程性能基线与复测口径

| 项目 | 执行与验收 |
| --- | --- |
| 对照版本 | 在同一 Windows x64 主机分别检出 JSON v1 `8978ebd` 与 Protobuf v2 `af47aed`。两端使用匹配版本的 CLI 和六个服务，统一 SDK、构建配置、回环网络、进程预算和预热。记录硬件、提交、夹具差异及每轮环境。 |
| 统一业务负载 | 复用 S5 的 1／2／4 房间阶梯，每房两名客户端，A 按每秒 12 次查询房间，B 保持登录，四房阶段一条连接延迟读取 180 ms。两版都按各自自然帧长发送同一业务请求。v1 原夹具把请求填充至至少 256／2048 B，先在测量夹具解除填充并记录实际帧字节，保留历史结果。固定正文大小的 TLS 公平性试验另表报告。 |
| 重连与正确性 | 执行移动、断链、跨网关恢复和重发。记录每次尝试与实际退避，单列断线至可操作的总时长。核对恢复的 Tick、命令缓存结果与房间关闭，任何失败均保留该轮数据。 |
| 可复核的报告 | 两版交替运行多轮，记录预热、测量时长、轮数和每项样本量。归档每轮计划、发送、未发、拒绝、失败、超时与原始延迟，报告从计划时刻和从实际发送到应答的 P50／P95／P99。记录实际分帧字节、各进程 CPU、工作集、线程、托管分配、GC 及服务内各阶段耗时。按同负载并列两版的结果和轮间波动，保留原始报告、命令及被测版本。 |

起点为现有的六进程负载、TLS 传输和按角色采集指标的夹具。历史短时回环结果提供负载定义和复现命令。[六进程负载夹具](../tests/AiNative.Server.Tests/Performance/GridLoadTests.cs) · [传输夹具](../tests/AiNative.Server.Tests/Performance/TransportLoadTests.cs) · [S5 历史基线](server-s5-performance.md)

## 2. 优化决定与后续测量

当前证据支持 v2 节省传输字节与托管分配。首次使用的 Debug CLI 登录、入房较慢，重复操作的差距消失。若要优化玩家首次可操作时间，先在 Windows IL2CPP 计时 Hello、Welcome、房间快照的接收和解码、棋盘可操作这几个环节，明确目标等待时间，再决定改动及复测范围。[分段结果](server-protocol-load-comparison.md)

## 3. 按交付目标安排复验与扩展

动作查询、随机验证、失败复现和批量对局已有[命令行入口](agent-play.md)。[四种独立游戏模板与验收工具](game-tools.md)已提供默认夹具、升级预演和桌面构建。独立游戏可在创建时选择或随后添加 Jolt、联机开发依赖。[新项目入口](../templates/singleplayer/README.md)给出命令及接入说明。PhysicsSandbox 的房主可在 2～4 人就绪后开始球赛。桌面单机和 CLI 共用相同的球赛规则。Windows／Linux 的存档、回放和物理对比是球赛交付的复验入口。独立游戏的通用房间支持 1 到 8 个席位、自动或房主手动开局。跨游戏混合部署与按需启停各服务角色仍待具体部署需求。六进程性能对照继续使用上表指定的两个历史版本。

| 触发条件 | 下次交付需取得的证据 |
| --- | --- |
| Core、Hosting、CLI、规则或物理实现变更 | 在对应提交运行 Windows／Linux 无头回归、真实 CLI 和平台比较。物理变更覆盖固定线程配置、快照连续性与原生探针。宿主行为受影响时追加对应 Unity 对照。[框架验收](v2-acceptance.md) |
| 联机协议、路由或房间行为变更 | 运行受影响协议反例、服务器集成与六进程故障用例。客户端契约变更还要覆盖GridGame 的双人重连与回放，以及受影响的球赛开局、断线和权威快照。[联机验收](server-protobuf-acceptance.md) |
| Unity 宿主、UI、资源或 Network 包变更 | 由受影响的游戏或 Demo 承担双 Domain Reload、对应 Player／后端、日志及必要的画面和人工检查。[Unity CI](../.github/workflows/unity.yml) 需在具备授权的 Windows 图形执行机上启用并完成首轮验收。[模块验收矩阵](acceptance-index.md) |
| 提出生产容量或长期稳定性目标 | 先约定并发房间／连接、到达速率、延迟与错误预算、运行时长和跨机网络条件，再开展多机及持续负载测量。当前六进程回环结果仅适用于该配置。 |
| 需要控制面接管、结果持久交付或崩溃恢复 | H1 先明确 Auth／Lobby 接管语义与 RTO；H2 明确终局事实的持久确认与幂等消费；H3 明确房间状态的 RPO、恢复环境与旧所有者隔离；H4 需有获批的容量 SLO、故障域及灰度／回滚要求。各项按需求单独立项。[服务器演进与退出条件](server-architecture.md#12-实施顺序与验收) |

新测量完成后，把被测版本、环境、原始证据和缺口写入对应验收记录，在总索引登记，再据结果调整本页顺序。
