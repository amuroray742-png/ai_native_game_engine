# Mac 普通 IL2CPP Player 满盘验收

**`af37ef2` 的 `macos-arm64/disk-full` 已通过。** 独立 APFS 卷写满后，普通包显示 `InsufficientSpace`。满盘重启仍保留原提交。释放空间后，在同一进程点击 Retry 生成新提交，再次启动仍能读到它。[发布判定摘要](evidence/save-disk-full-macos-2026-12-21/summary.json) · [设备记录](evidence/save-disk-full-macos-2026-12-21/macos-arm64/disk-full.json) · [原始采集日志](evidence/save-disk-full-macos-2026-12-21/macos-arm64/disk-full.log)

2026-12-21，Apple M4 Pro，macOS 26.7.3，Unity 6000.3.31f1（52445af23368），arm64 IL2CPP。使用[存档模板普通构建](../scripts/verify_save_player.py)和随机产品目录。构建检查核对程序集、可执行文件及生成的 C++，普通包不含验收探针。存档路径由普通包自行选择。未向应用注入低空间状态，未替换存储实现。

## 观察结果

| 阶段 | 普通包界面 | 磁盘记录 |
| --- | --- | --- |
| 写满后首次启动 | [InsufficientSpace](evidence/save-disk-full-macos-2026-12-21/macos-arm64/full.png) | 第 3 代，两个入口均未改变 |
| 保持满盘，退出进程再启动 | [InsufficientSpace](evidence/save-disk-full-macos-2026-12-21/macos-arm64/full-reopen.png) | 原提交、双入口、清单与所有引用块摘要一致 |
| 删除填充文件，暂不点击 | 仍在同一进程 | 可用空间 132,694,016 字节，仍为第 3 代 |
| 同一窗口点击 Retry | [Best 12](evidence/save-disk-full-macos-2026-12-21/macos-arm64/retry.png) | 第 4 代，父提交为第 3 代，档案结构版本从 1 升至 2 |
| 再开一个新进程 | [Best 12](evidence/save-disk-full-macos-2026-12-21/macos-arm64/reopened.png) | 仍为同一个第 4 代，没有再次迁移 |

原提交为 `ad2555d7-1ca1-4f92-8136-af4c8da36c39`，重试提交为 `92138d78-dc80-4701-be0b-842f6f78ba1b`。在只读挂载的测试卷上核对了原文件、父链和正文。A 点 7 分、B 点 12 分、最高分 12、续玩位置 B 均保留。普通包只在启动时提交档案结构迁移，点内容仍按需迁移。将[重试后的两项差异](evidence/save-disk-full-macos-2026-12-21/macos-arm64/retry-delta.json)按键覆盖到[冻结 V1 夹具](../examples/data/save-history/basic-v1.json)，对值做 Base64 解码即可检查新入口与新清单。

另一次独立测试中，进程定向输入没有触发按钮，释放空间后重新启动才产生新提交。该次只计作[重启重试](evidence/save-disk-full-macos-2026-12-21/restart-retry.json)，保留[独立日志](evidence/save-disk-full-macos-2026-12-21/restart-retry.log)。预演中未截到菜单、焦点不符或未确认目标窗口的尝试均未作为按钮重试证据。

## 复验方法

1. 在干净检出按[平台采集步骤](save-tools.md#分平台发布判定)生成应用。核对普通包产品名、程序和程序集摘要。只使用本次新建的 `SaveSmoke-<随机标识>` 产品目录。检查初始入口与构建记录一致，暂存其 `saves/game`，在原位置创建空挂载点。
2. 创建 128 MiB APFS 稀疏映像并挂载。核实挂载路径、文件系统、卷容量、设备号与父目录不同，再将冻结档案放入卷上的 `profile-player` 并创建空租约文件。仅在该卷内用独立填充文件写至 ENOSPC。此次用 1 MiB 和 4 KiB 两种写入粒度均收到错误 28，最终填充 129,499,136 字节。
3. 以窗口模式启动普通包，核对[存档菜单](../templates/features/save/Unity/Assets/PlayerSave/PlayerSaveMenu.cs)返回的完整错误。按表中顺序复验，核对每次进程切换前后的入口校验码、清单摘要、父提交及正文摘要。只在确认目标窗口后用系统鼠标事件点击 Retry。取得证据后结束测试进程，卸载测试卷并还原初始测试目录。
4. [设备日志](evidence/save-disk-full-macos-2026-12-21/macos-arm64/disk-full.log)按行记录进程、窗口识别结果、截图摘要及每次磁盘观察。[构建与 Player 日志](evidence/save-disk-full-macos-2026-12-21/macos-arm64/player.log)包含普通版启动、验收版菜单验证和普通包满盘运行日志。[player 记录](evidence/save-disk-full-macos-2026-12-21/macos-arm64/player.json)中的 A 点 8 分和续玩位置 A 来自验收版另一次操作，与本次普通包使用的档案分开。

在含有本页的仓库根目录，先取设备记录的绝对路径，再对照被测提交进行发布复查。下面命令使用独立的临时检出，保留原工作区。

```sh
evidence="$PWD/docs/evidence/save-disk-full-macos-2026-12-21"
work="$(mktemp -d)"
git clone --quiet --local . "$work/source"
git -C "$work/source" checkout --quiet --detach af37ef2f28e2c7e6e260a4a518551be9b7d19ae9
(cd "$work/source" && python3 scripts/verify_saves.py Release --target macos-arm64 --device-evidence "$evidence" --output "$work/report")
```

本机 Release 接受同一构建的 `player` 和 `disk-full`。133 项存档测试、53 个样本、两次历史档案往返和三次子进程终止检查通过。退出码 2，`result=incomplete`，`releaseReady=false`。仍缺 Windows Editor 与 Windows IL2CPP 基线、Mac 设备挂起和终止后的已确认提交与奖励次数核对。进程重启不证明奖励只发放一次。本次只验证普通持久化，同一记录不能移作其他提交或平台的发布证据。
