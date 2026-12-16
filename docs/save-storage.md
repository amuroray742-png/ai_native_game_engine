# 本地存档的提交与恢复

[存档使用入口](save.md) · [提交与保护范围](save-review.md#q79-两份提交记录如何保住三代进度)

## 首次建档与正文损坏

一个游戏使用一个独立根目录。首次建档在写入任何散列对象前把候选记录放入 `creating`，发布时在同一目录原子改名为 `head-1`。若发布前中断且仍有合法的创建记录，重新打开返回 `NotFound`，可重新建档。未发布的清单不能成为恢复选项。已发布后丢失入口、旧格式残留无法证明只经历过首次创建，或另有配对记录、备份、隔离材料时保留原件并拒绝重建。

提交记录校验后，先核对清单摘要、格式、档案和提交身份，再独立读取当前代正文。上一代独有的正文损坏不会挡住当前进度。最新一代正文损坏时常规读取和写入失败，不会静默退回上一代。

`InspectRecovery` 从可验证的最新提交记录开始，在最近三代内逐代核对父清单摘要、父提交 ID 和序号。正文损坏只排除该代，父链缺证则停止追溯。已有进度后不把最初的空建档记录作为恢复点。两份入口都损坏时只列出可独立验证的备份。

`RestoreConfirmed` 在独占租约中重新核对目录、档案、入口指纹、来源位置和清单摘要，重新读取并校验正文。游戏可传入兼容检查，例如检查目标版本能否读取所有必须模块。来源发生变化返回 `Conflict`，不兼容返回 `Incompatible`。只有用户知晓共享进度可能回退并确认后才能执行恢复。恢复成功后重新打开档案。

验证命令为 `dotnet test tests/AiNative.Save.Tests --filter FullyQualifiedName~StorageTests`。[恢复测试](../tests/AiNative.Save.Tests/StorageTests.Recovery.cs)覆盖首次创建中断、历史独有块损坏、两代共享坏块、异源恢复和备份变更。

## 结果核对与跨进程重启

文件和内存实现都提供 [ICommitResolutionStore](../src/AiNative.Save/ICommitResolutionStore.cs)。`PendingCommit(profileId)` 查询档案级待核对标识。使用原提交标识调用 `ProfileSession.ResolveCommitAsync(id)`，没有会话时可直接调用存储的 `ResolveCommit(profileId, id)`。其他会话核对成功也不会替换本会话的游戏状态。旧会话再次保存仍要满足父提交检查。

| 结果 | 应对 |
| --- | --- |
| `Success` | 已验证提交生效，不能重复执行同一项奖励。 |
| `NotFound` | 已验证未发布。保留未保存变化，使用新提交标识重试或明确放弃。存储拒绝重复发布仍有未发布证据的旧标识并返回 `Conflict`。 |
| `OutcomeUnknown` | 证据不足。保留现场，不能据此假设没有发布。 |

[文件提交](../src/AiNative.Save.Storage/CommitResolution.cs)在切换入口前记录提交 ID、候选清单摘要、原入口指纹和操作类型。写入者被强制终止后，首次读取在独占租约中重新核对 `publishing`。若原入口仍完整且未改变，记录未发布。若已安装目标清单并通过正文校验，确认已生效。恢复操作切换到第一份记录后中断时还会补齐第二份。普通进程中断的证据不能推导出设备断电时的持久性。

写入者已收到未知结果时保留 `pending`，其他实例仍可读已生效的完整数据，必须显式核对才能再发布、恢复、备份或回收。如果连记录改名也失败，保留 `publishing` 并在重开时核对。查询可追溯最近三代，以及最近一次核对为已发布和未发布的提交。最近一次已发布的核对证据单独保护，不改变普通三代恢复列表。更老且无法证明的标识返回 `OutcomeUnknown`。

[核对测试](../tests/AiNative.Save.Tests/StorageTests.Resolution.cs)覆盖未发布重试与明确放弃、跨进程待查保护、核对后写入和回收、损坏正文后保留证据。[强杀测试](../tests/AiNative.Save.Tests/StorageTests.cs)分别在切换前、切换后终止子进程，重开后继续写入并按旧标识回查。

## 空间预算和日常维护

可用 [StoragePolicy](../src/AiNative.Save.Storage/StoragePolicy.cs) 给每个档案设置限额。示例数值用于演示，发布前应按目标设备、存档体积和可接受的保存延迟调整。

```csharp
var policy = new StoragePolicy(
    maintenanceInterval: 10,
    maximumBytes: 256L * 1024 * 1024,
    backupBytes: 64L * 1024 * 1024,
    backupRetention: TimeSpan.FromDays(30),
    reserveBytes: 8L * 1024 * 1024);
var store = new FileSaveStore(root, policy: policy);
```

- 默认按提交序号每十次维护一次，首次建档不计。场景关闭、进程重启不会重置计数。常规进度列表最多展示最新三代，未到维护时点的旧数据可能仍占用磁盘。
- 默认不限制档案或独立备份的字节总量，预留量为零。档案预算包括正文、清单、发布证据、备份、临时文件与隔离材料。备份预算另行约束独立副本新增占用。估算为清单和临时记录留有余量，实际写入仍可能遇到磁盘报满。设备不提供剩余空间时仍检查已配置的本地限额。
- 空间不足时先尝试一次安全回收并重新估算。仍不足返回 `InsufficientSpace`，手动 `CreateBackup` 则报告文件异常。升级保护所需的备份不能省略。确认恢复前单独估算隔离和备份开销，恢复期间不会自动回收选定的来源。
- [维护逻辑](../src/AiNative.Save.Storage/Maintenance.cs)在独占租约内先核对最近三代、已核对的提交证据和到期备份，再删除无引用对象及废弃临时文件。比较散列文件名时忽略大小写，避免在 Windows 等系统上误删仍可读取的正文。手动点和回收站由清单引用，回收站到期使用 `SaveChange.PurgeExpired` 提交业务变化。维护不自行修改游戏数据。读者持有租约时禁止清理，待核对时 `Collect` 返回 0 并记录 `Busy`。
- [独立备份](../src/AiNative.Save.Storage/Backups.cs)默认永久保留。只有在创建时设置保留期的普通备份才随日常维护到期。同一提交再次备份时，从本次请求起续期，保留原有更长期限或永久保护。升级或恢复前需要同一份备份时，已有副本通过验证后改为永久保护。隔离原件和没有到期记录的历史备份不自动删除。备份删除前先移出恢复列表，若清理时进程中断，残留的 `retired-` 目录计入预算，留给人工核查。
- `LastMaintenanceStatus` 报告此存储实例最近一次维护的结果。自动回收失败时，已生效的保存仍返回成功。`WrittenBytes` 累计实例已完成的逻辑文件内容写入量，包括新对象、提交记录、核对证据、备份与隔离副本。统计某段操作时用前后读数相减。删除不会减少计数，文件系统元数据和设备写放大不在此列。

[维护测试](../tests/AiNative.Save.Tests/StorageTests.Maintenance.cs)覆盖连续百次写入、空间不足后提前回收、备份限额与到期、升级保护、读租约、损坏历史及待核对阻止清理。
