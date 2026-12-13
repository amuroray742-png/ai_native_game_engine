# 交互式会话、随机验证与对局统计

在框架根目录先运行 `python scripts/build_native.py` 和 `dotnet build`。示例命令默认使用 GridGame。换成物理球赛时指定 `--scenario examples/data/physics.scenario.json`。在生成的独立游戏根目录把入口替换为 `python Framework/scripts/game.py`，它会编译自己的 Runner，并使用游戏自带的场景。

## 逐行驱动

```sh
python scripts/agent_play.py session --seed 42
```

原生入口为 `dotnet examples/AiNative.Examples.Runner/bin/Debug/net10.0/AiNative.Examples.Runner.dll session --scenario examples/data/grid.scenario.json --seed 42`。也可以用 `session --snapshot 文件名` 从相同构建的 v2 存档启动。存档自带配置和随机状态，与场景、种子选项互斥。

每行写入一个 UTF-8 JSON 对象并读回一行响应。以下请求可依次粘贴到 GridGame 会话。

```jsonl
{"op":"describe"}
{"op":"observe"}
{"op":"actions"}
{"op":"save"}
{"op":"submit","command":{"type":"Move","side":"A","unitId":1,"direction":"Right"}}
{"op":"advance"}
{"op":"restore"}
{"op":"exit"}
```

成功响应包含 ok、op、tick、pending 和 data。tick 和提交序号沿用 v2 十进制字符串。请求格式错误返回 ok 为 false、code 和 path，可继续发送请求。启动失败和不可恢复的宿主错误沿用 CLI 退出码。文件结束时会话释放持有的模拟和物理世界。

| 操作 | data 与状态语义 |
| --- | --- |
| describe | game 中含命令类型到参数定义的 commandSchema，保留原 commands。枚举列出可选值，整数范围包含上下界。configuration 是实际配置，actions 表示模块是否支持查询。 |
| observe | 当前已结算的可见观察。 |
| actions | commands 中每条都可单独作为下一个输入，exhaustive 表示是否穷举。GridGame 用规则副本验证每个候选，球赛按存活席位给出停留、四向及冷却结束时的跳跃样例。球赛还接受半径 100 内的整数摇杆向量。 |
| submit | 返回 sequence，仅排队。同一批中的先前操作可能改变后续操作的合法性。 |
| advance | 推进一个规则步。result 中有逐条输入回执和事件，observation 是推进后的状态。 |
| save | 返回完整 v2 快照并替换本会话唯一的保存槽。可把响应中的 data 单独保存到文件。 |
| restore | 从该槽恢复，检查宿主、配置、计数与状态摘要，成功后才替换当前局。未保存时报告 NoSnapshot。 |
| exit | 回应后退出。 |

队列非空时 actions、save、restore 返回 PendingCommands。已有游戏仍可运行原命令。自定义项目可以在自己的 IHostedGame 上实现可选的 [IGameActions](../src/AiNative.Hosting/IGameActions.cs)，并在模块描述中提供参数定义。旧项目升级保留规则源码，需要自行补上这两个入口才能自动选动作。接口位于 Hosting，模拟内核不依赖 JSON、进程或文件。

## 从同一局面试调

先构建 Runner。以下命令执行[移动和攻击](../examples/data/grid.trial.commands.json)的前一步，从移动后的位置分别用 2 和 3 点伤害执行相同攻击。两个结果中，B 的生命分别为 2 和 1。

```sh
python3 scripts/agent_play.py tune --commands examples/data/grid.trial.commands.json \
  --at 1 --field attackDamage --values 2 3 --output TestResults/damage
```

`--at` 统计已经完成的 advance 次数。取 0 表示还未执行输入。文件末尾必须为 advance，检查点后至少有一步。球赛使用 `--scenario examples/data/physics.scenario.json`、`--seed 42`、`--field maxDropBatch --values 12 1`，配合 300 个 advance 和 `--at 299` 可对比首次掉落。输出目录需为新路径。`summary.json` 给出每组的配置摘要和最终观察，`trials.json` 包含可复验的分段记录。

使用交互式 session 时，可按下表组织请求。与普通操作相同，操作名放在 `op`，其他参数与它同级。

| 操作 | 参数和结果 |
| --- | --- |
| checkpoint | 在空队列的步间保存本次试调的起点。返回 field 和 snapshot。原来的手动 save 槽保持不变。 |
| tune | 传入检查点 snapshot.runtime.tick、snapshot.configHash 对应的 tick 和 configHash，以及 field 和整数 value。返回新 configHash、configuration 和 observation。 |
| revert | 传入当前 tick 与当前 configHash。恢复原检查点的完整状态和配置，保留之前的分段，允许再次 tune。 |
| trials | 空队列时，独立重演每段并核对实际终点，返回完整记录。此操作不推进试玩实例。 |
| verifyTrials | 在同一构建及环境中传入 record，校验检查点、分段关系和逐操作 v2 回放。成功返回 matched 为 true。 |
| endTrials | 保留当前对局，释放试调检查点和记录。需要保留证据时先调用 trials。 |

例如固定示例中移动一步后发送 `{"op":"checkpoint"}`，取返回值组装 `{"op":"tune","tick":"1","configHash":"返回的64位摘要","field":"attackDamage","value":3}`。执行攻击并 advance 后，用新摘要发送 `{"op":"revert","tick":"2","configHash":"试调后的64位摘要"}`。成功手动 restore 会切回保存的配置并结束试调。会话关闭时未导出的记录随之释放。

未开放的游戏返回 `TrialsUnavailable`。队列有输入时先显式 advance，过期请求返回 `StaleTrial`，非开放字段返回 `RestartRequired`。已离开起点要先 revert，直接 tune 会被拒绝。详见[局中试调](configuration.md#局中试调)。

## 可重复的随机验证

```sh
python scripts/agent_play.py fuzz --seeds 25 --ticks 80 --output TestResults/grid-fuzz
python scripts/agent_play.py fuzz --scenario examples/data/physics.scenario.json --seeds 3 --ticks 320 --output TestResults/arena-fuzz
python scripts/agent_play.py balance --policy greedy --seeds 25 --ticks 100 --output TestResults/grid-policy
```

每局从 `--seed` 起递增，默认 0。选动作的 Python 随机源与游戏内随机源分开。fuzz 逐步检查 Tick、回执、地图占位、终局、席位、身体 ID 等适用的不变量。随后启动新进程，重用记录的命令，在中点保存和恢复，对照所有帧的观察与回执摘要以及最终状态摘要。固定构建、平台和线程设置见 [v2 契约](framework-v2.md)。每个会话有 180 秒上限。

可加 `--invariant` 检查观察的数值路径，空数组表示观察本身。以下演练故意把允许的最大回合号设成 2。第一条命令应以非零状态退出。

```sh
python scripts/agent_play.py fuzz --seeds 1 --ticks 30 --invariant '{"path":["turnIndex"],"max":2}' --output TestResults/bound
python scripts/agent_play.py reproduce TestResults/bound/failure
python scripts/agent_play.py shrink TestResults/bound/failure --budget 64 --output TestResults/smaller
python scripts/agent_play.py reproduce TestResults/smaller
```

- 新输出目录中的 summary.json 标明成功或首个失败种子。failure 子目录包含 scenario.json、commands.json、failure.json，以及可用时的 checkpoint.json、replay.json。回放录制失败会保留原始故障和诊断。可用 v2 replay 核对游戏轨迹，外部断言需用 reproduce 检查。
- 默认自动执行最多 32 次整步删除，结果保存在 reduced。会重新核对动作仍可用、故障签名一致。输入缩减保留每步中的操作次序，不保证得到全局最小序列。传 `--budget 0` 可关闭自动缩减。进程停止或卡死时跳过自动缩减。
- balance 给出每局种子、步数、终局、轨迹摘要与汇总。结局占比以已结束对局为分母，时间上限内未结束的单列。random 均匀抽取查询给出的候选。greedy 在棋盘上优先采取可用的相邻交互，否则缩短距离，在球赛中靠近中心，在三个挑战中分别按余数取石、跟随下一面旗、持续推球。开放式计分无终局。自定义游戏可在 [示例策略](../scripts/agent_policies.py)之外使用自己的调用方解释终局。

## 开发验证

2026-12-13 在 Apple Silicon Mac 上，以 0 起始的 25 个种子、每局最多 80 步运行 GridGame 随机策略，14 局结束、11 局到达上限。相同种子改为双方使用 greedy 时，25 局均在第 5 步由 B 方获胜。这个结果反映默认场景和双方策略，不能外推到真人胜率。球赛 3 局各跑到 320 步，均通过中点恢复对照。演练的回合上限错误从 5 步缩至 2 步，两个版本都可复现。
