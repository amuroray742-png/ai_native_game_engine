# 四人球赛分离播放的 Windows 双客户端验收

2026-12-10 在同一台 Windows 机器上运行两个独立的 Unity 6000.3.23f1 x64 IL2CPP 图形客户端，使用 Direct3D 11，连接同一个本机 PhysicsSandbox 服务端。每局两个客户端均取自交付压缩包，上下行模拟延迟均为 0。A 通过摇杆向右撞 B，B 保持空闲。验收程序在游戏相机完成渲染时记录画面位置、显示帧号、接触状态、预测状态与收到的权威状态。[逐帧原始数据](traces.zip) · [结果与构建指纹](summary.json)

| 场景 | 纳入比较的画面帧 | 单局画面累计回退 | 分离后的行为 |
| --- | --- | --- | --- |
| 持续向右推，两局 | 60、60 | 均为 0 毫米 | 两局均在过渡中重碰，重碰第一帧与上一画面位置的距离均为 0 毫米 |
| 撞后 A 反向，两局 | 101、93 | 均为 0 毫米 | 两局均完成减速过渡，B 的显示帧重新与网络播放帧对齐 |

从首次接触开始，按 B 实际显示的物理帧号比较沿推动方向的相邻画面位移。比较区间截止于权威轨迹首次反向之前最后一个已观测的向前步，避免把真实反弹计入回拉。四局分别核对了两端同时采到的 81、81、81、80 个服务器步，B 的位置和速度一致。两种操作均使用摇杆全幅，反向操作在 A 首次显示接触时触发。[采样代码](../../../../examples/unity/PhysicsSandbox/Assets/Play/ArenaContactSmoke.cs) · [统计脚本](../../../../scripts/server/verify_arena_contact.py)

最终版本在 Windows 图形 Editor 通过 69/69 项 PlayMode 测试，包含分离时间差为 4 步和 8 步、过渡中重碰与恢复正常播放速度的回归用例。[对应测试](../../../../examples/unity/PhysicsSandbox/Assets/PlayTests/SandboxPredictionPlayTests.cs)

在仓库根目录运行下面的命令可以启动两局新的 Windows 验证。先启动本机球赛服务端，将示例中的可执行文件路径替换为实际试玩包路径。每局使用新的输出目录。

```powershell
python scripts/server/verify_arena_contact.py reports/push --scenario push --player C:/game/PhysicsSandbox.exe
python scripts/server/verify_arena_contact.py reports/reverse --scenario reverse --player C:/game/PhysicsSandbox.exe
```

将原始数据解压到 `traces` 后，运行 `python scripts/server/verify_arena_contact.py traces/push-1 --scenario push` 即可复算该局。
