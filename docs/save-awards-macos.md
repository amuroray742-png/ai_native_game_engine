# Mac 普通包发奖与恢复验收

**强退重启和系统睡眠唤醒均通过。** 两轮各用一份冻结的 V1 档案。先读 A，10 枚金币入账一次。中断恢复后，在读 B 之前核对了原提交、余额、入账次数与领取标识。读 B 再次执行旧点迁移，余额仍为 10，入账仍为 1 次。

2026-12-21，Apple M4 Pro，macOS 26.7.3，Unity 6000.3.31f1（52445af23368），arm64 IL2CPP，提交 `3a43af1`。[普通包与验收包构建和运行日志](evidence/save-awards-macos-2026-12-21/macos-arm64/player.log)包含两个包的身份和隔离检查。以下两轮使用同一个无验收探针的普通包，通过系统鼠标事件点击已核实的目标窗口。验收版另外执行加分、续玩和锁档检查，结果见 [player 记录](evidence/save-awards-macos-2026-12-21/macos-arm64/player.json)。

## 实际入账

[计分模板](../templates/features/save/Unity/Assets/PlayerSave/ScoreProgress.cs)在档案级初始化零余额，首次接受 V1 或 V2 旧点迁移时在同一提交中递增 `shared/coins` 和 `shared/grants`，写入空的版本 1 标识 `@awards/legacy-bonus`。两个点共用该标识。普通菜单在提交成功后显示已载入状态，钱包读取已提交档案。工具的候选预览不计入实际发奖。新建 V3 进度不触发补偿。已经由游戏接管的 V2 菜单不会因框架更新自动获得这项玩法。

| 观察时点 | 强退重启 | 设备挂起恢复 | 两轮磁盘记录 |
| --- | --- | --- | --- |
| 启动并升级档案 | [首次打开](evidence/save-awards-macos-2026-12-21/macos-arm64/terminate/open.png) | [首次打开](evidence/save-awards-macos-2026-12-21/macos-arm64/suspend/open.png) | 第 4 代，A 和 B 仍为 V1，余额和次数均为零，无领取标识 |
| 点击 Load A 并确认提交 | [A 为 7 分](evidence/save-awards-macos-2026-12-21/macos-arm64/terminate/acknowledged.png) | [A 为 7 分](evidence/save-awards-macos-2026-12-21/macos-arm64/suspend/acknowledged.png) | 第 5 代，续玩 A，B 仍为 V1，10 枚、1 次、1 个标识 |
| 恢复后未操作 | [新进程](evidence/save-awards-macos-2026-12-21/macos-arm64/terminate/reopened.png) | [原进程](evidence/save-awards-macos-2026-12-21/macos-arm64/suspend/resumed.png)及[另行重启](evidence/save-awards-macos-2026-12-21/macos-arm64/suspend/reopened.png) | 两个入口均与各自中断前一致，10 枚、1 次、1 个标识 |
| 点击 Load B | [B 为 12 分](evidence/save-awards-macos-2026-12-21/macos-arm64/terminate/other.png) | [B 为 12 分](evidence/save-awards-macos-2026-12-21/macos-arm64/suspend/other.png) | 第 6 代直接继承第 5 代，续玩 B，10 枚、1 次、1 个标识 |

[强退记录](evidence/save-awards-macos-2026-12-21/macos-arm64/terminate.json)及[逐步日志](evidence/save-awards-macos-2026-12-21/macos-arm64/terminate.log)显示进程 31735 收到 SIGKILL，退出码为 -9。进程 31930 重开时仍是 `b54d410d-72a3-43c1-8028-f7ffccb16bd3`。

[挂起记录](evidence/save-awards-macos-2026-12-21/macos-arm64/suspend.json)及[逐步日志](evidence/save-awards-macos-2026-12-21/macos-arm64/suspend.log)显示进程 33060 在唤醒后仍在运行。醒后和另行启动进程 33429 时均为 `67ebc7fd-0f72-4057-9f3b-fbb0585c1758`。[系统电源日志](evidence/save-awards-macos-2026-12-21/macos-arm64/power.log)记录 15:49:39 软件触发睡眠，15:50:17 从 Deep Idle 唤醒，间隔 38 秒。独立监听器收到 NSWorkspace 的 willSleep 和 didWake 通知，两次墙钟差减去系统运行时间差为 35.37 秒。两者的计时边界不同。通知行在醒后汇总，事件发生时间见 wall 字段。

## 复核

使用[平台流程](save-tools.md#分平台发布判定)建立独立普通包，把[冻结样本](../examples/data/save-history/basic-v1.json)还原到该随机测试产品的空档案目录。每轮从新副本开始。按表操作，在第 5 代成功后分别执行强制终止或系统睡眠。睡眠轮先核对原进程，再另行重开。取证后还原测试产品初始档案。

[强退存档块](evidence/save-awards-macos-2026-12-21/macos-arm64/terminate-blocks.json)和[挂起存档块](evidence/save-awards-macos-2026-12-21/macos-arm64/suspend-blocks.json)保留各阶段的双入口与引用对象。每个入口的前 64 字符是清单键，后 64 字符是该键的 SHA-256 大写十六进制值。按键在 objects 中查找并解码 Base64，核对解码内容的 SHA-256 与键一致。按 revision 选最新清单，核对另一入口对应的父提交和 previous。对清单 blocks 中的 hash 做同样的校验即可独立读取余额、次数、标识和点结构。

同一构建在独立 128 MiB APFS 卷上重做了[真实满盘验收](evidence/save-awards-macos-2026-12-21/macos-arm64/disk-full.json)。[两次 ENOSPC 及原档核对](evidence/save-awards-macos-2026-12-21/macos-arm64/disk-full.log)后，[同进程 Retry](evidence/save-awards-macos-2026-12-21/macos-arm64/disk-full/retry.png)仅提交第 4 代档案升级，尚未发奖。操作方法见[原满盘验收](save-disk-full-macos.md)。

在含证据的仓库根目录运行以下命令，独立检出被测提交以匹配构建来源。

```sh
evidence="$PWD/docs/evidence/save-awards-macos-2026-12-21"
work="$(mktemp -d)"
git clone --quiet --local . "$work/source"
git -C "$work/source" checkout --quiet --detach 3a43af155c5b33bd21880c49e1d67fa80c4f1ef5
(cd "$work/source" && python3 scripts/verify_saves.py Release --target macos-arm64 --device-evidence "$evidence" --output "$work/report")
```

[发布摘要](evidence/save-awards-macos-2026-12-21/summary.json)省略本机命令路径。135 项存档测试、53 个样本、3 次子进程强杀、2 次往返通过。Release 接受 Mac 的 player、disk-full、terminate 和 suspend，缺同提交 Windows Editor 与 Windows IL2CPP 基线，退出码 2，`releaseReady=false`。本轮结论限于同一本地档案、成功提交后中断、普通持久化。没有覆盖提交中断电、恢复旧备份后领取、外部发奖服务或其他平台。
