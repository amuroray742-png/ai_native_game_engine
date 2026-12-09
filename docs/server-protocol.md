# 联机与内部线协议

客户端、Gateway、Auth、Lobby 和 Worker 一起切换到 Protobuf 网络 v2。TCP 每帧沿用四字节大端正长度，长度仅计正文。部署时排空旧集群并整组升级。新 Gateway 拒绝旧 JSON 帧，内部 TLS 通过 ALPN 区分版本。公开协议、内部协议、游戏版本和 Hosting 文件格式独立管理。

## 项目与所有权

| 协议 | 构建目标和 schema | 负责内容 |
| --- | --- | --- |
| 公开联机 | netstandard2.1 · [client.proto](../src/AiNative.Multiplayer.Protocol/client.proto) | 登录、房间、序号、Tick、公开结果。客户端与服务端复用同一个 codec。 |
| 内部服务 | net10.0 · [server.proto](../src/AiNative.Server.Protocol/server.proto) | 服务身份、控制、房间路由、连接代次及消息中继。 |
| GridGame | netstandard2.1 · [grid.proto](../examples/AiNative.GridGame.Multiplayer.Protocol/grid.proto) | 命令、棋盘配置、单位观察和事件。Gateway 将这些 bytes 交给对应的游戏端解析。 |
| PhysicsSandbox | netstandard2.1 · [sandbox.proto](../examples/AiNative.PhysicsSandbox.Multiplayer.Protocol/sandbox.proto) | 物体操作、房主控制和世界观察。复用公开的房间信封。 |

构建从 schema 生成 C#，运行库为锁定的 Google.Protobuf，Grpc.Tools 仅在构建时运行。Unity 准备脚本将公开协议、GridGame 协议及运行库部署到插件目录。部署配置、CLI 标准输入输出、回放和命令规范摘要继续使用现有 JSON 表示。

公开房间字段最多承载八名不同玩家，seat 为 0～7，按 seat 升序排列。游戏单独决定人数与开局条件，GridGame 仍为双人。超过两席的游戏需使用支持八席的客户端、网关与服务端。

公开封包最多 64 KiB、嵌套 16 层，内部封包最多 256 KiB、嵌套 32 层。读取生成类型前，codec 按本地描述符检查字段号、线类型、重复单值、同一 oneof 的多个分支、非法 UTF-8 及深度；类型化校验负责必填、范围、方向和身份。发布过的字段号不得重新分配。由于接收方拒绝未知字段，新增字段也需要协调升级。

UUID 按网络字节序传输 16 字节，计数用非负 int64。字段要求显式空值时，设置对应 oneof 的空值分支为 true。例如未开局快照有 tick_null，开局快照有值为 0 的 tick。request_id 是可选字段，其存在性由消息种类及方向约束。接收 DTO 拥有其数据，跨回调或 Actor 的读者不持有网络缓冲的借用切片。

客户端登录后可发送 `request_id = uplink-probe-v1` 的 Ping，nonce 取客户端发送时的 Unix 毫秒。Gateway 在 Pong 中回显 nonce，并附上收包时间 `gateway_received_unix_ms`。这两个时间之差是客户端到 Gateway 的上行估值，精度取决于两台机器的时钟同步。普通心跳仍只回显 nonce。旧 Gateway 的 Pong 缺少时间戳，新客户端仍可联机，读数显示为 `--`。

提交命令的外层错误由 Gateway 处理。Worker 在投递房间前读取游戏正文，未知字段、冲突分支或缺少必填参数返回 InvalidMessage，不消费序号。结构正确的无效意图仍由房间返回 InvalidCommand 并缓存；规则拒绝消耗输入并完成 Tick。Worker 根据 match、expectedTick 和类型化命令映射出原有规范摘要，同义字段重排或换 Gateway 重发仍命中缓存。

### 两人实时房间

两席共享同一份可见世界的固定步游戏可以通过 [RoomWorkerService.CreateRealtime](../src/AiNative.Server.Rooms/RoomWorkerService.cs) 创建 Worker。传入游戏创建函数、命令解码函数、每秒步数及每隔几步发送一次快照。游戏实现 [IRealtimeRoomGame](../src/AiNative.Server.Rooms/IRealtimeRoomGame.cs)，在房间线程推进，按可信席位解释 [RoomInput](../src/AiNative.Server.Rooms/RoomInput.cs)。沙盒每秒 60 步，每 3 步发布一份世界。棋盘沿用按回合发送事件的方式。需要按席隐藏状态的游戏可以使用下面的模板房间。

从示例迁移自定义 Worker 时，把 `AiNative.GridGame.Server.IRealtimeRoomGame` 改为 `AiNative.Server.Rooms.IRealtimeRoomGame`，将 `Submit` 的请求参数改为 `RoomInput`，并用 `RoomWorkerService.CreateRealtime` 取代 `RealtimeWorkerOptions` 装配。此次调整只涉及 C# 接口，线上仍使用 Protobuf v2。

固定步频率支持每秒 1 到 1000 步。玩法可以在执行一步后暂停，房间会停在该步并发布暂停快照。停房时房间先让玩法结清等待中的输入，再释放世界。执行故障导致结果无法确定时返回 `OutcomeUnknown`，重连后以服务端记录为准。

示例房间和模板都按席位保存最近一笔已处理命令的序号、正文摘要和回执。重试可以更换请求 ID，同序号且相同摘要时返回原结算结果。同序号换正文会断开该玩家连接，旧序号和跳号各自返回对应错误。模板还会将尚在等待结算的同一请求连到原结果上。游戏自己的正文规范化和命令合法性检查仍由适配器负责。

### 房主手动开始的实时比赛

PhysicsSandbox 球赛通过 `CreateRealtimeMatch` 使用手动开局。入席和同步后，房主在 `WaitingForPlayers` 发送普通命令，期望步为 0。2～4 名参赛者均已同步时创建权威世界，名单随开局锁定。开局前来不及同步的席位保留 30 秒。房主在等待期间离开或超过重连期限时关闭房间。

比赛中断线时房间通知玩法清除该席的持续输入和排队操作，其他玩家继续比赛。30 秒内重连沿用原席位；超时或主动离开触发弃权。玩法确定最终结果后，房间发布有完整观察的 `Finished` 快照，胜出使用 `GameWon`，平局使用 `GameDraw`。[实时比赛接口](../src/AiNative.Server.Rooms/IRealtimeMatchGame.cs)

### 新游戏模板的房间

GameWorker 使用 `AiNative.Server.Rooms.HostedRoomWorker` 运行游戏提供的 `IGameModule`。每间房持有自己的规则实例、种子、席位和时钟。手动玩法收到有效操作后调用一次 `Advance()`，实时玩法按模块的 `Timing.TicksPerSecond` 推进。处于同一步的操作按房间线程的接收顺序结算。

游戏的房间配置使用以下字段。人数上限由公开 v2 协议决定。

| 字段 | 默认值 | 用途 |
| --- | --- | --- |
| `minPlayers` / `maxPlayers` | `2` / `2` | 最小和最大人数，范围 1 到 8 |
| `startMode` | `"full"` | `full` 在所有席位已满且同步完成时开局。选 `host` 时，当前玩家达到最低人数并同步完成后，房主可以开始 |
| `continueOnDisconnect` | `false` | 等待重连时默认暂停，设为 `true` 后其余玩家可继续 |
| `continueOnLeave` | `false` | 开局后有人主动离开或超过重连期限，默认结束本局。设为 `true` 时保留剩余玩家，最后一人离开后关闭 |
| `reconnectSeconds` | `120` | 重连保留时间，范围 1 到 86400 秒。手动游戏同样由服务端定时处理 |

开局后锁定本局名单。原玩家恢复连接后继续使用原席位，其他人尝试加入会收到 `RoomFull`。房主掉线仍保留权限。房主永久退出时，最早加入且在线的剩余玩家接任。

公开 v2 的 `SubmitCommand.command` 字节中存放 UTF-8 JSON。房主开始发送 `{"op":"start"}`，玩法操作发送 `{"op":"input","command":<规则命令>}`。房间从认证连接取得玩家席位，以 `IGameModule.ReadCommand` 校验命令。在同一席位重复发送相同序号和命令会收到同一次结算结果。手动模式比较玩家见到的 Tick，实时模式接受已过去的 Tick，未来的 Tick 会收到 `StaleTick`。

`RoomSnapshot.configuration` 包含 `hostSeat`、`minPlayers`、`maxPlayers`、`startMode` 和本席在该次推送的 `events` 数组。主动刷新和重连只恢复当前状态，事件数组为空。本次推送的事件由房间排队按序投递。无房主时 `hostSeat` 为 -1。等待开局时 `observation` 为空，开局后保存玩法观察 JSON。默认每个席位都看到 `Observe()` 及该步的事件。有私有信息的规则会实现 `AiNative.Hosting.IPlayerGameView`，通过 `ObserveFor(seat)` 和 `EventsFor(seat, events)` 分别提供观察和事件。同一席位的首次同步、推送、主动刷新和重连均使用这个投影。固定步快照的 `tick`、`lastRequestSequence` 和观察取自同一房间线程，操作在规则结算后才算已处理。

在线玩家刷新或再次同步时，服务端先按顺序投递截至该次快照的可见事件，再回复快照。投递期间新产生的事件进入后续帧。新连接从当前观察开始，终局通知排在该连接已产生的可见事件之后。

玩法需要认证身份时可实现 `IPlayerGameInput.SubmitFor(seat, command)`。实现 `IGameCompletion.IsFinished` 后，规则报告结束的那一步会发布 `Finished`、`GameWon` 和最后一帧可见结果。离房和断线超时关闭分别用 `PlayerLeft` 和 `ReconnectTimeout`。

### PhysicsSandbox 实时房间

默认联机玩法为 2～4 人球赛。房主在等待时发送 `Command{generation=1, action=START_MATCH}`。每位玩家的摇杆输入使用 `buttons`、`target_tick`、`stick_x` 和 `stick_z`。两个方向分量均为整数，向量长度上限为 100。移动时设置 `MOVE` 位，跳跃时在同一帧设置一次 `JUMP` 位。两者可同时出现。没有新输入时延续摇杆，跳跃只在目标步触发。每席成功跳跃后冷却 300 个物理步，窗口内回算也会恢复冷却状态。服务器按已认证的席位找球。每 3 步发布一次世界，`players` 包含席位、球编号、生命值、当前摇杆以及下次可跳跃的服务端步号 `next_jump_tick`（初始为 0）。复活后球编号更新，归属和颜色仍跟随同一席位。服务端允许窗口内的迟到转向修改落洞。窗口结束后才设置 `winner_seat`，值为 -1 表示平局。球赛最多对 128 个可见刚体附送预测所需的速度和材质，覆盖默认的 60 个中立物、4 个玩家球和整个场地。

#### 双人自由沙盒兼容模式

以下点击、暂停、重开和双席轨迹用于带 `--free-play` 启动的房间。

游戏身份为 `physics-sandbox`、版本 `2`。两个席位同步后由房间线程以 60 Hz 推进 Jolt。每三步推送完整 `RoomSnapshot`，两席各自带有自己的命令序号。运行、暂停、重开和断线冻结时也发送完整快照。慢客户端可直接显示最近收到的完整状态。

新版沙盒输入在公开 `SubmitCommand` 里同时设置 `pipelined=true` 和 `scheduled_input=true`。Gateway 最多同时转发同一连接的 16 份输入，Worker 按接收顺序向房间投递。房间到目标步才结算，每份输入获得一份最终回执，同席快照只公布连续已结算的序号。两席分别交付回执。只设置 `pipelined` 的旧客户端仍由网关逐笔转发。Gateway、Worker 和客户端需依次升级后启用新字段。

每次重开递增世界代号，房间 revision 和席位请求序号继续递增，物理 Tick 从零开始。发送操作时携带世界代号和最近看到的 Tick。服务器在同一代接受已过去的 Tick，拒绝未来的 Tick 与旧世界的操作。旧版无目标步的物体操作在下一步执行。新版输入按下述目标步执行，命令回执包含实际结果。同请求重发复用已确认的回执。只有席位 0 可以暂停、继续或重开。控制链路中断时取消尚未执行的物体输入。客户端收到冻结快照后从同一物理步恢复。

世界观察使用按 ID 排序的紧凑数组存放形状、动静标记、尺寸、位置和旋转，1024 个物体仍可放进现有 64 KiB 客户端帧。房间码格式为 `physics-sandbox/<epoch>/<roomId>`。两款游戏可以用各自的本地部署同时运行。[试玩与复现](../examples/unity/PhysicsSandbox/README.md)

在可见刚体不超过 64 个时，沙盒世界帧附带速度、材质和活动状态。客户端用这一帧和自己的命令回执预测碰撞，并在新权威帧到达时校正。通用 Unity 会话和双人推球验证见[固定步玩法的客户端预测](realtime-prediction.md)。

PhysicsSandbox 的 `PushHorizontal` 用于对选中的球或箱子施加一次随机平推，必须携带目标编号及两个 binary32 分量 `horizontal_x`、`horizontal_z`。两者必须组成水平单位向量（长度平方误差最多 0.00001），其他操作不能携带这两个字段。客户端在每次手动或自动推力触发时选定方向，并沿用到重发、预测和回滚。点击选择编号只更新本机界面。

新 `Command` 使用 `buttons` 和 `target_tick` 表示一个完整的输入帧。每一位为 `1 << Action`，未置位的键表示松开，`buttons=0` 是有效的全松开帧。`targets` 为需要目标的每个键各带一份物体编号，随机平推还包含选定的水平单位向量。沙盒按 Action 枚举顺序处理同一帧的按键，每个动作独立裁定；其中至少一项生效时确认该帧，全数失败时返回第一项规则错误。空帧可以确认且不产生推力。暂停、继续和重开是房主独占的单键室内控制，用同一数据格式即时处理。增删物体仍建立回算边界，包含增删的迟到帧在当前步处理。

`expected_tick` 表示客户端最近收到的权威快照。帧中可带估算的点击步 `push_tick`；执行时使用 `target_tick`，回执的 `tick` 表示结算时的服务器步。每席目标步严格递增，超出未来 60 步或倒退的输入返回 `InvalidInputTick`。相同请求的重传按原请求序号去重。每次物理输入的 `input_sequence` 按接收顺序分配，同步到期时按接收顺序执行。旧版 `action` 请求仍可由新 Worker 处理。回算的窗口、迟到判定和历史命中修订见[服务端回算](server-rollback.md)。

Worker 启动参数 `--room-settings <路径>` 指定房间配置，启动时校验、分配时读取。[默认房间配置](../examples/server/PhysicsSandbox/room.json) 的 `pushRewindMilliseconds` 为 400 毫秒（24 步），允许 0 至 1000 整数毫秒。启用超过 24 步的回看窗口前须先更新只支持 24 步标记的旧客户端。

新版沙盒 Worker 与客户端配套部署。1 至 64 个可见刚体的 `World` 可带 `trail_first_tick` 和按物体编号排序的 `trails`。每条轨迹记录两席各自最近的相关推球步、结算步，以及从起始步到本帧的逐步位置和四元数。所有轨迹结束于外层快照的当前步，最多 29 个样本。客户端依据自己的席位选择对方造成的轨迹。大于 64 个刚体时沿用原紧凑快照。64 个动态物体同时包含两席标记和全部样本的公开消息测试含 TCP 长度共 61088 字节。[显示与测试](realtime-prediction.md#对方怎样看到推球)

## TLS 与启动身份

`AuthenticatedServerStream` 工厂取得底层 Stream 所有权，成功由返回对象拥有，认证、握手失败或取消均关闭流。调用方拥有本地证书，至少保持到握手完成。失败后不得复用底层连接；当前 Dispose 中止连接，不代表业务排空或消息送达。

首期部署使用**精确叶证书 SHA-256 pin**映射 serviceId/role；TLS 私钥持有证明、证书有效期与对应 clientAuth/serverAuth EKU 都必须满足。不使用系统根链或 DNS 名称作为替代信任，也不根据正文声称的角色授权。相同 pin 在允许列表出现多次时拒绝，Host 仍须在启动时校验配置唯一性。证书更新要求更新部署清单并重建链路；在线撤销分发与公网证书运营不在首期范围。TLS 1.2/1.3，禁重协商，ALPN 固定 `ainative-server/2`。

TLS 完成后双方各发送一条 `LinkHello`，使用同一 TCP 帧格式，正文上限 4096 字节/深度 4。TLS 和应用握手共用一个截止时间（调用方提供，必须大于零、不超过一分钟；设计默认 5 秒）。必填字段：

| 字段 | 类型/要求 |
| --- | --- |
| serverProtocolVersion | int32，值为 2 |
| serviceId | 与证书映射完全一致的字符串 |
| bootId | 非空 UUID，当前进程启动身份 |
| role | Gateway、Auth、Lobby、Game，与证书映射一致 |
| controlEpoch | UUID 或 null，尚未确认控制 epoch 时为 null |

握手只确认对端进程身份，不代表 Worker 注册成功、控制服务 Ready 或可接纳玩法。只有受信 Lobby 的控制协调才能确认 epoch；不能直接采用任意对端 Hello 的 epoch。Host 已从可信 Lobby 确认 epoch 后构造 ServerLink，Lobby 按清单校验 Worker 注册，Worker 收到同一操作的 Ok 后进入 Ready。业务信封的 targetBootId 必填：应用握手完成后双方已知对端 bootId，不需要空目标代次。

## 内部信封与路由

内部信封携带版本、operationId、双方的 serviceId 和 bootId、controlEpoch，并用 body oneof 标识消息种类。具体字段号和分支见内部 schema。

`ServerReceiveContext` 由认证链路与本地控制状态构造，不能从待验消息反推。来源、目标身份及 bootId 精确匹配；角色由上下文提供。通常要求本地已有 epoch 且信封完全一致。仅协议解析器在显式 AllowRegistration 的 RegisterWorker 请求中允许 null epoch；实际 ServerLink 拒绝打开该例外，必须由宿主先确认 epoch 再建立业务链路。应答使用已确认 epoch。

- room route：`controlEpoch,roomId,workerId,workerBootId,roomIncarnation`。
- connection route：`gatewayId,gatewayBootId,connectionId,connectionGeneration`。
- match：`controlEpoch,roomId`。

协议层核对 route 的 epoch、直接通信 Worker 的身份与 bootId，以及直接通信 Gateway 的身份与 bootId。成员意图和 activeMatch 的 epoch 也必须一致。它不替代权威目录与房间状态：房间 Actor 应调用 `ServerRouteValidation.CheckRoom` 或 `CheckPlayer`，传入自己当前的 RoomRoute/PlayerBinding，拒绝旧 incarnation、旧连接代次或其他玩家。绑定新连接的操作由 Auth 发起，由房间执行专门绑定状态转换，不能套用普通玩法的旧绑定检查代替它。

RoomEnvelope 的 message 是完整公开信封的 bytes，须通过客户端 codec，只允许 RoomSnapshot、CommandResult、StateUpdate、RoomStatus、RoomLeft、Error 和房间级 ServiceStatus（ControlAvailable 或 ControlUnavailable）；嵌套 match 必须与外层 route 的 epoch/roomId 一致。它不能包装 Welcome 等身份消息。Gateway 以当前连接绑定检查最终收件人，通过后转发原公开正文。

## 内部消息字段表

以下字段全部必填，只有明确标注可空的值允许 null。`code` 是操作结果码；`reason` 是架构列出的房间终止原因。结构校验不替代 Actor 的幂等台账、状态转换和业务授权。

| body 分支 | 方向 | 正文字段与约束 |
| --- | --- | --- |
| LinkPing / LinkPong | 已认证链路的两端 | nonce 为非负计数，回复原样回显。用于链路心跳。 |
| RegisterWorker | Game → Lobby | gameId、gameVersion、configurationDigest（小写 SHA-256 hex）、maxRoomThreads（正计数） |
| RegisterWorkerResult | Lobby → Game | code |
| WorkerInventoryPage / ReconcileWorker | Game → Lobby | offset、rooms、draining。中间页和末页使用同一 operationId，offset 为此前条目数。每项含 allocationId、roomId、roomIncarnation、endReason，活动房间的 endReason 为 null，epoch 和 Worker 身份取自认证信封 |
| WorkerInventoryPageResult | Lobby → Game | nextOffset。每页按两端较小帧限编码，等待上一页确认后才发送下一页。断链后使用新操作从第一页重新对账，恢复期限沿用首次失联时间 |
| ReconcileWorkerResult | Lobby → Game | code。核验所有已知活动房间及其分配，拒绝陌生活跃房间、冲突的代次或已关闭的活跃项 |
| WorkerResumed / WorkerResumeResult | Game → Lobby / Lobby → Game | 请求含 reconciliationId，双方沿用同一 operationId，回复含 code。Worker 仅在原期限内收到最终 Ok 后才解冻 |
| CapacityReport | Game → Lobby | activeThreads、reservedThreads、draining（布尔） |
| ControlHeartbeat / ControlHeartbeatResult | Game → Lobby / Lobby → Game | nonce（计数） |
| AllocateRoom | Lobby → Game | allocationId、roomId、gameId、gameVersion、configurationDigest |
| QueryAllocation | Lobby → Game | allocationId |
| AllocationResult | Game → Lobby | allocationId、code、route（Ok 必有，其他码为 null） |
| GatewayReadyQuery / GatewayReadyResult | Gateway → Lobby / Lobby → Gateway | 请求含 nonce，回复回显 nonce 和 workers。每项含 workerId、workerBootId，只列已注册且未排空的活动进程 |
| ClaimSession | Auth → Lobby | playerId、connection。Lobby 按连接代次认领，并用 ResolveMembershipResult 返回成员状态 |
| SessionReplaced | Auth → Gateway | playerId、connection。旧网关按原连接代次关闭被替换的会话 |
| Authenticate | Gateway → Auth | connection、resumeToken（可空） |
| AuthenticateResult | Auth → Gateway | code、connection、playerId、resumeToken、activeMatch、route。Ok 时身份和令牌必有，代次为正。活动房间的公开标识与内部路由须对应，空闲时两者为 null，失败时身份、令牌及房间均为 null |
| ResolveMembership | Auth/Gateway → Lobby | playerId |
| ResolveMembershipResult | Lobby → Auth/Gateway | code、playerId、membershipOperationId、route；最后两者同时存在或同时 null |
| ExpireIdleIdentity | Auth → Lobby | playerId。空闲身份的最后一次检查与成员预留在同一目录内串行执行。 |
| ExpireIdleIdentityResult | Lobby → Auth | playerId、code。Ok 表示目录已封住该身份的新预留，Busy 表示保留凭证。按 operationId 重试得到原决定。 |
| ReserveMembership | Gateway → Lobby | membershipOperationId、playerId、intent、connection。须匹配 Lobby 已确认的连接代次 |
| ReserveMembershipResult | Lobby → Gateway | code、membershipOperationId、playerId、route（Ok 必有，其他码为 null） |
| AbandonMembership | Gateway → Lobby | membershipOperationId、playerId、connection。预留期间断线，标记原连接 |
| AbandonSeat / SeatAbandoned | Lobby → Game / Game → Lobby | membershipOperationId、playerId、connection、route。回复另含 code。Lobby 在入席确认后通知原 Worker，直至确认 |
| MembershipLeft / MembershipLeftAck | Game → Lobby / Lobby → Game | membershipOperationId、playerId、route。主动离开时，Lobby 释放原席位并确认后，Worker 才向客户端发送 RoomLeft。导致整间房关闭的离开和该请求的重试同样遵守此顺序 |
| AdmitPlayer / QueryMembership | Lobby → Game | membershipOperationId、playerId、route |
| MembershipResult | Game → Lobby | membershipOperationId、playerId、route、code、seat（Ok 为 0～7，其他码 null） |
| PrepareBinding | Gateway → Auth | playerId、route、connection |
| BindPlayer | Auth → Game | playerId、route、connection |
| PrepareBindingResult / BindingResult | Auth → Gateway / Game → Auth | playerId、route、connection、code |
| RelayCommand | Gateway → Game | playerId、route、connection、requestId、requestSequence、expectedTick、command |
| RoomRequest | Gateway → Game | playerId、route、connection、requestId、requestType（ResumeRoom/GetRoom/LeaveRoom） |
| RoomEnvelope | Game → Gateway | route、connection、message（完整客户端信封） |
| GatewayRouteLost | Gateway → Game | route、connection |
| RoomClosed | Game → Lobby | route、reason |
| WorkerClosed | Lobby → Auth/Gateway | workerId、workerBootId、reason |

intent 的 oneof 包含 Create（gameId、gameVersion）或 Join（match）。Auth 分配候选连接代次，Gateway 不能把客户端输入直接作为内部 connection/route/playerId；首期服务端测试必须覆盖这条装配边界。

内部 code 当前枚举：Ok、Busy、Rejected、NotAllocated、NotAdmitted、Pending、OperationConflict、OperationExpired、RoomLost、StaleRoute、StaleConnection、InvalidResumeToken、SessionExpired、AlreadyInRoom、RoomFull、NotRoomMember、RoomNotFound、ControlUnavailable、ServiceUnavailable、OutcomeUnknown。各操作实际允许的状态转换仍由目标 Actor 规定；Unknown 不是“确定未执行”。成功条件不得仅凭收到 TCP 帧宣告。

DrainWorker/StopRole 属于本地运维入口到 Supervisor 的生命周期命令，由 Host 通过本地控制入口执行，远端业务信封无权停止另一进程。分配/成员/绑定的未知结果查询与幂等执行、WorkerClosed 的可信丢失判定属于 S2/S3 业务实现，本文的 DTO 并不实现它们。

### S3 查询与重试

Worker 已注册但通往目标 Gateway 的链路尚未建立或正在关闭时，Worker 对 BindPlayer 回复 ServiceUnavailable。Auth 在操作开始后的前三秒内收到该回复，或发往 Worker 的绑定请求未能入队，会在下一次维护时向原 Worker 重发相同请求，保留 operationId 和连接代次。若每次都明确未能投递，窗口过后再次失败时向 Gateway 返回 ServiceUnavailable。若先前有绑定回包丢失或结果未知，Auth 继续向原 Worker 和目录查询。房间确认连接代次已经失效时仍返回 StaleConnection。

分配或入席超过 5 秒未收到结果，Lobby 向原 workerBootId 查询同一 allocationId 或 membershipOperationId。查询使用单独的信封 operationId。查询自身的 Busy 保留预留，Worker 对此前已记录的 Busy 分配或入席分别返回 NotAllocated、NotAdmitted。收到终止事实后忽略迟到的成功回复。控制进程每秒检查单调时钟。

登录请求的 connectionGeneration 为整数 0，Auth 生成正代次。活动房间由权威目录返回，绑定在原 Worker 确认后对 Gateway 生效。Auth 持有凭证摘要及本进程随机签发密钥，支持同一登录操作重发原令牌。空闲身份先查询目录，再通过 ExpireIdleIdentity 与并发入席确定先后。S3 角色须使用同一套内部消息实现。

## 验证边界

协议测试覆盖客户端所有消息、内部字段表的成功编码与未知/缺失字段反例、源/目标 bootId 和 epoch 过期、Gateway 命令角色授权、嵌套路由与房间代次、内外 match 不一致。TLS 测试使用运行时临时证书和真实回环 TCP，覆盖双向身份、错误证书、过期/用途错误、冒用身份、TLS/应用握手超时及加密分帧数据。证据索引见实施记录。

角色启动、传输与单 Worker 的历史验证见 [S1](server-s1-acceptance.md) 和 [S2](server-s2-acceptance.md)。双网关与六进程复现见 [S4 验收](server-s4-acceptance.md)。原 JSON 客户端的对局记录见 [S6 验收](server-s6-acceptance.md)。Protobuf 的验证记录见 [迁移验收](server-protobuf-acceptance.md)。
