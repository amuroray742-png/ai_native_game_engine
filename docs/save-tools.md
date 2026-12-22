# 存档工具与发行验证

## 发布结构与迁移预检

计分模板的 [V1](../examples/data/save-contracts/score-v1.json)、[V2](../examples/data/save-contracts/score-v2.json) 和 [V3](../examples/data/save-contracts/score-v3.json) 记录已支持的存档结构。发行时用 `recipe.Schema.Snapshot()` 生成新文件，沿用旧文件作为兼容输入。手写标量通过 `SaveCode.Scalar` 描述，特性声明类型用 `SaveCode.Describe<T>()`。两者共用字段和模块格式。

用 `SaveSchema.Capture(registry, descriptions)` 核对模块 ID、版本、归属与注册表，再对每份已发布文件调用 `schema.Compare(json, registry, migration)`。Changes 列出增删、移动、字段类型或约束变化及可能的重命名。Errors 列出缺失的版本提升和未注册的中间步骤。移动归属或增删模块要提升整体结构版本，字段结构变化要提升模块版本。对照来源和目标的归属逐版检查档案和点步骤。结构变动的层不能全程只声明不变。权限变化单列在 Changes，纯权限调整无需提升数据版本。改名提示由游戏作者确认，预检不执行转换。历史档案仍须显式加载并核对业务结果。

运行 `dotnet test tests/AiNative.Save.Tests --filter FullyQualifiedName~SchemaTests`。测试核对当前计分模板与 V3 快照逐字一致，检查 V1 和 V2 的迁移注册，并用生成类型验证负例。正式 Player 无需加载结构描述。

## 隔离计划、业务操作和差异

在仓库根目录运行 `dotnet run --project examples/AiNative.Examples.Runner -- save demo`，或在模板 Editor 的 Player Saves 窗口使用同一份 JSON。每次只发送一行。

```jsonl
{"op":"schema"}
{"op":"construct","profile":"player","slot":"story","point":"a","field":"score","value":7}
{"op":"preview","profile":"player","steps":[{"slot":"story","point":"b","field":"score","value":12},{"slot":"story","point":"b","operation":"addPoint"}]}
```

第三行应返回基线、计划和逐步变化。把 op 改为 apply，并带上返回的 baseline 字符串。点 B 将以 13 分发布，最高分由计分规则更新。以下命令列出 A 和 B 的可见差异。

```jsonl
{"op":"diff","profile":"player","slot":"story","point":"a","otherSlot":"story","otherPoint":"b"}
```

- construct 仍只用于首次建档。已有档案增加点或修改字段走 preview 和 apply。不存在的档案也可先预演，此时 baseline 是全零 GUID。对已有档案可用 undo 和提交后的 baseline 撤销最近一笔计划。创建新档案不提供整档删除。
- 每组最多 64 步。步骤只能作用于同一个测试档案。在旧档直接新建点时，先在内存副本迁移档案级数据，再按顺序执行并校验。最后重新检查每个点和目标基线，只发布一次。相同输入和相同初始存档可以直接重放。实际业务操作必须由游戏配方显式列出并执行。
- `ISaveRecipe` 通过 Schema 统一提供结构及权限，Inspect 返回用于比较的业务投影。使用档案内唯一的工具字段名。直接编辑支持 Int32、Int64、Boolean 和 String，敏感与未声明字段不进入展示和比较。不可编辑的数据由游戏业务操作决定。集合可按实例 ID 或物品 ID 投影成字典，无序集合先转为键集合，数组按索引递归比较，内部对象的字段顺序不影响结果。changes 用 JSON Pointer 表示路径，对整数数量给出 delta。没有可靠原因时 cause 为 unknown。
- `SavePackage.ExportCurrentAsync` 在隔离副本中逐点迁移并复核。无存档点时单独迁移偏好和共享进度。旧点与新点混合时，直接 Export 会提示具体位置。导入前校验整个目标档案的版本，包括范围外的点和回收站。导入仍需要调用方提供整档业务校验，避免接受缺少共享数据的单点包。

Full 和 Release 还检查所有样本 ID 唯一。验证脚本独立枚举结构版本、当前分和最高分三个维度，剔除当前分高于最高分的组合。14 行样本须覆盖 22 种可行值对。另按报告种子逐步重放 xorshift32，核对 32 行变异的输入、来源及期望。原始行在 `cases.jsonl`。

## Q83 双点历史档与中断

[冻结文件](../examples/data/save-history/basic-v1.json) 来自 dc46c194 的文件实现和计分 V1 契约。独立进程按顺序写 story/a 的 7 分和 story/b 的 12 分，每步同步保存最高分与续玩位置后正常关闭。归档逐文件保留原始字节，排除空的进程租约。[独立预期](../examples/data/save-history/expected.json) 包含归档 SHA-256 和两个版本的业务断言。此样本复用旧版契约，不代表从曾经上线的玩家机器采集。

运行 `python scripts/verify_saves.py Full --output TestResults/save-full-history`，使用全新输出目录。Full 和 Release 从两份独立副本启动 Runner，读取并迁移 A，实际推进一次计分模拟，保存并重启验证。各自在内存副本升级 B 并导出，将包导入新目录，核对再次导出的字节，并在独立进程分别重开源档和副本。再从读取 A 后同一基线分别阻塞于发布前、发布后回执前，由父进程强制终止子进程。两条路径各重启两次，核对提交标识、父链、代次、A、B、最高分和续玩位置。证据在输出目录的 history/history.json。原件始终留在只读输入路径。此实验覆盖进程中断，未模拟设备断电。

Windows 验收 Player 从同一冻结档案和独立预期启动。探针通过真实画布射线命中检测，再向最上层命中的按钮派发模拟指针按下、抬起和点击，核对分数、最高分、保存及重启后的变化。SAVE_HIT 记录每次命中。此路径未驱动物理鼠标。

中断后用提交 ID 核对回执。仅确认未发布时重做一次操作并使用新 ID，已发布时沿用原提交。两条路径都要再次重开，验证 A 为 8、父提交未变且版本只增加一次。

## 分平台发布判定

按当前提交进行 Windows 采集和发布检查。项目与两个输出目录都必须全新。

```powershell
python scripts/verify_save_player.py C:/temp/SaveCheckUnique --archive TestResults/save-player
python scripts/verify_saves.py Release --player-project TestResults/save-player --target windows-x64 --durability normal --device-evidence TestResults/save-devices --output TestResults/save-release
```

Apple Silicon 可在干净检出运行以下命令，项目目录应尚不存在。脚本生成普通版和验收版 arm64 应用，重读构建产物并将检查结果写入新项目的 `TestResults/player-report.json`。归档可用 `save_release.player_report(path, target="macos-arm64")` 复查，path 是归档目录的 Path 对象。

```sh
python3 scripts/verify_save_player.py /private/tmp/SaveCheckMacUnique --archive TestResults/save-player-mac
```

按下表核对普通版和验收版的原始日志，另行登记目标目录下的 player.json 和 player.log。Release 的 `--player-project` 专用于 Windows 基线，Mac 记录通过 `--target macos-arm64 --device-evidence TestResults/save-devices` 提交。见[本机复验](p2-07-macos.md)、[普通包真实满盘验收](save-disk-full-macos.md)和[强退与挂起后发奖核对](save-awards-macos.md)。

采集和 Release 要求从干净检出开始，输出目录放在已忽略的 `TestResults` 下或仓库外。Release 重新构建当前提交，拒绝 `--no-build`，并在完成时复核框架提交和输入摘要。`inputs.json` 记录框架、模板、建项和验收脚本、历史样本、探针，以及生成项目中的脚本、场景、程序集、包清单和依赖锁。两份 `build.json` 都绑定这份清单和各自构建结束时的项目设置。归档对照清单和原始日志，完整项目还复核磁盘上的构建输入。Quick 和 Full 仍可使用该参数进行本地复查。

普通包和验收包使用各自随机的 `SaveSmoke-` 和 `SaveProbe-` 产品名。验收包仅在本轮新建的产品目录访问 `saves/acceptance`，升级、重启、锁档、计时共用一次运行身份。脚本在该目录的 `saves/game` 放置只读哨兵，每个阶段核对内容、时间和只读状态，结果记入 `isolation.json`。设备记录按非空 UUID 比较，换大小写或去掉连字符无法证明产生了新提交。

普通 IL2CPP 包以独立产品名启动，检查实际生成的首次档案、清单和头部摘要，进程随后由脚本结束。普通包不装测试控制代码。验收包验证菜单、重启和约 1 MiB 串行基线。两种构建都核对程序集清单、生成 C++ 中探针的有无并记录 GameAssembly 与程序的 SHA-256。测试开始前把 Framework 提交写入 framework.txt，构建后复核并把该提交写进两份 build.json。归档沿用实测提交，archive.json 固定档案内每份证据的摘要。使用完整项目时还会核对当前 Framework 检出提交和可执行文件。跨提交证据不能使当前版本获得发布通过。

报告只判断显式目标。可重复传入 `--target`，支持 windows-x64、macos-arm64、linux-x64、android 和 ios，省略时仅检查 windows-x64。所有目标仍需 Windows Editor 双 Domain Reload 和 Windows IL2CPP 基线。默认 normal 只声明普通存档，另列未要求的强保障项目。strong 增加受控断电检查，当前实现拒绝 Strong，因此不能批准该等级。

每个平台在设备证据目录下用目标名建立子目录。每项检查由同名 .json 和非空的原始 .log 组成。JSON 的 revision 必须是完整源码提交，target 是目标名，check 是下表的检查名，device 标识实测设备，assembly 是该普通构建的 SHA-256 小写十六进制，logSha256 是原始日志摘要，observed 包含下列字段。Windows 使用 build.json 中的 assembly，分配跟踪使用验收包的 assembly。其他平台使用二进制或安装包摘要，所有检查必须使用同一份构建。摘要只验证归档一致性，真机来源、操作权限和设备安全仍由验收者审查。

| 检查名 | 所需场景与 observed 内容 |
| --- | --- |
| disk-full | 使用隔离测试卷，真实写满。injected 为 false，status 为 InsufficientSpace，before 与 reopened 是相同的原提交 GUID。释放空间后 retry 是成功重试的新 GUID |
| suspend、terminate | 目标设备挂起或终止后重新进入。acknowledged 与 reopened 是相同的非空提交 GUID，awards 为 1 |
| power-loss | 仅 strong 需要。在授权硬件环境中执行受控断电，除上项结果外 durability 为 Strong |
| player | 非 Windows 目标。ordinaryStarted 为 true，toolsPresent 与 probePresent 均为 false，restart 记录 a 为 8、b 和 best 为 12、continue 为 story/a |
| allocation | Windows IL2CPP 分配计数不可用时补交同一验收构建的跟踪。full 与 incremental 各包含 200 个按次实测的分配字节数 |

计时归档和 Player 输出必须一致。写入量按存储实例实际完成的文件内容写入累计，包含维护期间已清理的旧对象，不计底层设备写放大。采集和应用 P95 各 2 毫秒、端到端 P95 250 毫秒沿用观察目标。超出时报告 performanceWarnings，基线不代表实际场景重建、图形资源或移动设备表现。

退出码 0 表示所选等级的要求均满足，1 表示失败或证据错误，2 表示缺证。Release 只有当前目标检查完整且未失败才会写入 releaseReady。可运行 `python -m unittest discover -s scripts -p test_save_release.py` 检查判定逻辑。测试使用临时构造材料，不充当设备验收。

## 多存档点基线

2026-12-17 在 Windows x64、Unity 6000.3.23f1、IL2CPP 上以 `18836cd` 运行[计时探针](../tests/scaffold/SaveTiming.cs)。每点一个不同的 256 KiB 模块，只修改第一点。每组预热 3 次、串行测量 40 次，维护间隔设为 100 笔。每次重开核对提交标识和所有点的内容。`timing.log` 的 `SAVE_SCALE` 记录 P50、P95、P99，分别统计主线程采集和提交至回执的耗时，重开校验不计入。队列深度各组最高为 1。

| 点数 | 主线程采集 P95（毫秒） | 发布 P50 / P95（毫秒） | 平均每笔写入（KiB） | 发布期间托管堆采样峰值（MiB） |
| ---: | ---: | ---: | ---: | ---: |
| 1 | 0.15 | 14.90 / 18.85 | 257.2 | 3.99 |
| 8 | 0.29 | 69.78 / 79.10 | 261.1 | 12.98 |
| 32 | 0.38 | 247.97 / 260.29 | 274.7 | 38.96 |
| 64 | 0.30 | 488.68 / 506.36 | 292.7 | 89.17 |

32 点及以上的发布 P95 超过 250 毫秒观察值。写入量增幅小，父代读取与全量校验仍随档案增长。已存在对象和发布前候选改用流式 SHA-256 核对，保留每块校验。堆峰值是按帧观察到的整个 Player 托管内存，无法由它推算每笔分配。该环境的线程分配计数返回全零，仍需独立跟踪。此负载没有模拟球赛双世界、多个并发请求、满盘或设备挂起。

后续 [Mac 增量发布复验](save-publish-macos.md)在独占租约内复用已核验的同键、同版本、同内容块摘要。父代和发布前的候选正文仍逐块校验。Windows 历史数据保留原口径，待相同平台重新构建验证。

## 周期维护复验

在 Apple Silicon 上完成上方的 [Player 采集](#分平台发布判定)后，保留生成的完整项目、两版应用和随机产品目录。停止其他构建，用新的输出目录运行[维护脚本](../scripts/verify_save_maintenance.py)。

```sh
caffeinate -di python3 scripts/verify_save_maintenance.py /private/tmp/SaveCheckMacUnique --output TestResults/save-maintenance-mac
```

脚本复核完整工程、应用摘要和只读哨兵，单独启动三次验收版。每轮在默认策略下预热 10 次并测量 400 次，逐笔检查修订号、重开内容及回收时点。输出 `run-1.log` 至 `run-3.log` 和 `summary.json`。脚本成功表示采集和一致性检查完成，250 毫秒仍为观察目标。[实测结果](save-maintenance-macos.md)分别报告普通提交、触发回收的提交和全部提交。独立专项不改变 Release 的验收阶段和判定规则。

## 一小时连续存档复验

在 Apple Silicon 上使用[完整生成项目](#分平台发布判定)，保留验收应用及只读哨兵，接电并保持开盖。停止其他构建后，指定一个全新的输出目录。

```sh
caffeinate -is python3 scripts/verify_save_soak.py /private/tmp/SaveCheckMacUnique --output TestResults/save-soak-mac
```

[长测脚本](../scripts/verify_save_soak.py)复核构建、程序集和哨兵，启动一个验收进程，按默认周期运行至少 60 分钟，结束于完整维护周期。保留 soak.log、process.csv、run.json、commits.csv 和 summary.json。检查进程退出、采样连续性、修订序列和回收时点，按每 10 分钟和全程分别计算耗时与内存统计。进程采样间隔超过 3 秒或时钟偏差超限时，该轮不能作为连续运行证据。成功退出仅表示采集与一致性检查通过，内存趋势和延迟目标需要对照[首轮长测](save-soak-macos.md)和[周期尖峰对照](save-spikes-macos.md)判断。核对尖峰还需分别统计超过 250 毫秒的发布笔数和相邻 elapsedMs 之差减去当笔 publishMs 后超过 250 毫秒的次数。脚本测试可运行 `python3 -m unittest discover -s scripts -p test_save_soak.py`。

## Mac 存档压力复验

用含 pressure 探针的[完整生成项目](#分平台发布判定)测试。仅在接电、允许短时占用多核 CPU 与内存带宽时运行。下面各组串行执行，各用全新的输出目录。可先试 `--mode idle`，然后用 `--mode cpu --workers 48` 只做计算。

```sh
project=/private/tmp/SaveCheckMacUnique
for qos in inherit utility
do
    caffeinate -is python3 scripts/verify_save_pressure.py "$project" --mode copy --workers 48 --qos "$qos" --output "TestResults/copy-48-$qos" || exit 1
done
```

[控制脚本](../scripts/verify_save_pressure.py)每次启动一个验收进程，默认运行 3 轮，每轮预热 10 笔、测量 400 笔，每 10 笔维护。每笔重开核对 64 个点。[负载进程](../scripts/save_pressure_worker.py)默认在预热后间隔 1,500 毫秒发起 12 次 500 毫秒的计算或内存复制。inherit 沿用启动时的 QoS，utility 仅将各负载子进程自己的线程设为 Utility。运行时可有短暂卡顿，脚本不调整 Player 或其他应用的优先级。

- `--workers` 最多 48，`--runs` 为 1～10。用 `--burst-ms`、`--period-ms` 和 `--bursts` 设置时长、起点间隔和次数。每次最长 1 秒，间隔至少为时长的两倍，首末负载总跨度最多 18 秒。
- copy 模式每次复制 2 MiB。指定正数 `--copies-per-worker` 后，每个进程每个窗口达到指定次数即停，时间上限内未完成则该组失败。进程执行区间没有公共交集，或某个交集没覆盖存储调用，也判定覆盖不足，保留现场。
- 成功输出每轮日志、逐笔 CSV、工作进程原始计数和 summary.json。检查 `all.over250Ms`、`overlapping` 与 `over250Revisions`，另核对相邻 endNs 之差减去发布耗时。idle 的 overlapping 是同等时段的空载参照。成功退出表示采集和一致性检查通过，不能单凭退出码判定每笔低于 250 毫秒。[本机对照报告](save-pressure-macos.md)给出判定范围。用 `python3 -m unittest discover -s scripts -p test_save_pressure.py` 复验脚本反例。

## 待核对的工具写入

写入失败返回 `profile`、`commit`、`baseline` 和 `targets`。调用 `{"op":"status","profile":"p"}` 只查询待核对标识。用 `{"op":"resolve","profile":"p","commit":"原提交的 GUID"}` 核对实际发布结果。检查 `data.status`，结果未明时继续保留现场。核对不重放加分或其他编辑。
