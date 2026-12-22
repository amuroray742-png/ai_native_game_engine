# 工程路线图

## 当前优先级

2026-12-16 已确认[七轮架构决策](architecture-review.md)，以 `dc46c19` 建立[整改前构建与测试基线](architecture-baseline.md)。已完成[第 02 批房间、隔离与恢复](architecture-batch-02.md)、[第 03 批固定步、关闭与异步任务](architecture-batch-03.md)、[第 04 批服务依赖与应用装配](architecture-batch-04.md)、[第 05 批模板规则、程序集与插件部署](architecture-batch-05.md)及[第 06 批两款游戏和存档宿主](architecture-batch-06.md)。[第 07 批公共库、FSM 和存量代码](architecture-batch-07.md)已完成。[第 08 批与最终验收](architecture-batch-08.md)完成架构与代码整改，P2-07 保留发布证据缺口。任务编号见[八批整改计划](architecture-remediation.md#八批实施顺序)。

[第三轮 macOS Player 预验收](assets-metal-player.md)已完成 AssetsDemo 普通及专项 IL2CPP 验证。[第四轮资源回收专项](assets-metal-reclamation.md)已复现 Editor 异步请求终结前扫描导致的残留，增加集合与 Shader 实例核验。[第五轮原生内存专项](assets-metal-native.md)已让双渲染器合并包通过本机严格匹配，定位到工作线程自动释放池中的 Metal 相关对象增长。[第六轮补丁对照](assets-metal-reuse.md)完成同机连续长测。持有首批次时原生数组数量稳定，31f1 反复重载仍有增长。工程已统一到 [Unity 6000.3.31f1](unity-6000.3.31f1.md)，保留按功能预热并持有至功能结束的做法。

[主线存档合入后的 Mac 复验](p2-07-macos.md)已覆盖两款游戏、模板迁移、真实网关、独立满盘卷和进程恢复。GridGame 双 Player 和球赛四人渲染压测通过。[存档增量发布复验](save-publish-macos.md)在同机 64 点负载下，三轮发布 P95 的中位数降到 143.42 毫秒，该组未触发维护。[默认周期复验](save-maintenance-macos.md)中，120 次触发维护的提交全部超过 250 毫秒。[周期维护优化](save-maintenance-optimized-macos.md)后，同机三轮整体发布 P95 的中位数从 343.70 降至 201.92 毫秒。[一小时存档长测](save-soak-macos.md)完成 16,370 笔，整体 P95 为 205.74 毫秒。[周期尖峰复验](save-spikes-macos.md)中，优化后整体 P95 降至 42.78 毫秒，原有后台负载下仍有 11 笔超过 250 毫秒。退出相关后台应用后同包一小时 73,300 笔均低于 250 毫秒。[可控后台压力对照](save-pressure-macos.md)中，固定每轮复制量后，后台任务使用 Utility 时最慢发布为 91.87 毫秒。继承启动优先级时仍有慢发布。下一步在真实宿主中评估可控批处理的调度与完成耗时，用系统跟踪拆分外部争用下的等待时间，并延长同包空闲对照核对进程内存上移。

[Mac 普通包满盘验收](save-disk-full-macos.md)已验证真实 APFS 满盘返回 InsufficientSpace、原档保护和释放空间后按钮重试。[计分模板 V3 的普通包复验](save-awards-macos.md)已核对强退重启和系统睡眠唤醒，恢复后再读另一旧点仍为 10 枚金币、1 次入账。Mac 的四项普通存档设备记录已齐。[同提交 Windows 图形验收](p2-07-windows.md)已在 `1835511` 上完成，存档 Release 仍缺 Windows 的分配、满盘、挂起和强制终止记录。Mac 记录绑定 `3a43af1`，发布前需在同一提交上重新采集。P2-07 仍部分完成，接下来补齐以下证据。

1. 补齐 Windows 四项存档设备记录。定位 64 点发布 P95（273.49 毫秒）的剩余耗时，以及下行 350 毫秒时少数跳跃约 1.5 米的位置校正。登记自托管图形执行机并启用 [Unity CI](../.github/workflows/unity.yml)，目前该作业仍跳过。
2. 按发行目标明确帧时间和内存预算。在另一台 Metal 设备上复验批次持有与重复重载，记录连续运行时长、原生对象趋势和峰值，核对退出与重启。设备到位前保留缺口。
3. 在其他发行目标复验普通包满盘行为，在各目标记录奖励发放次数，补断电、设备挂起恢复和持续性能验证，复验实体手柄、移动输入、安全区和多语言排版。按目标平台分别登记失败、跳过与未测项。

新功能优先复用已验证能力。可选状态机和 Unity 包的示例见[公共能力接入索引](public-capabilities.md)。发布前仍须补齐相应平台证据。

## 已有能力与待补证据

[玩家存档与数据持久化](save-proposal.md)的[十二批交付](save-review.md#q84-交付顺序)已提供存储、迁移、模板与两款示例、工具及回归入口。后续 13～43 批补齐跨进程核对、切局、历史档案测试、写入回执和恢复时的退出保护，见[存档复验](save.md)及[各平台发布条件](save-tools.md#分平台发布判定)。下一步优先验证移动端生命周期、真实低空间及持久化能力，并在目标设备复验大档案提交和周期维护延迟。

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
