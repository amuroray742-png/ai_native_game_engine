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
| `NotFound` | 已验证未发布。保留未保存变化，允许重试或明确放弃。 |
| `OutcomeUnknown` | 证据不足。保留现场，不能据此假设没有发布。 |

[文件提交](../src/AiNative.Save.Storage/CommitResolution.cs)在切换入口前记录提交 ID、候选清单摘要、原入口指纹和操作类型。写入者被强制终止后，首次读取在独占租约中重新核对 `publishing`。若原入口仍完整且未改变，记录未发布。若已安装目标清单并通过正文校验，确认已生效。恢复操作切换到第一份记录后中断时还会补齐第二份。普通进程中断的证据不能推导出设备断电时的持久性。

写入者已收到未知结果时保留 `pending`，其他实例仍可读已生效的完整数据，必须显式核对才能再发布、恢复、备份或回收。如果连记录改名也失败，保留 `publishing` 并在重开时核对。查询可追溯最近三代，以及最近一次核对为已发布和未发布的提交。最近一次已发布的核对证据单独保护，不改变普通三代恢复列表。更老且无法证明的标识返回 `OutcomeUnknown`。

[核对测试](../tests/AiNative.Save.Tests/StorageTests.Resolution.cs)覆盖未发布重试与明确放弃、跨进程待查保护、核对后写入和回收、损坏正文后保留证据。[强杀测试](../tests/AiNative.Save.Tests/StorageTests.cs)分别在切换前、切换后终止子进程，重开后继续写入并按旧标识回查。
