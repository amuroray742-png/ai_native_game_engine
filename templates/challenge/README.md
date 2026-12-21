# 双人挑战

打开 Unity/Assets/Scenes/Main.unity 后按 Play。单机可直接开始，装有联机功能时从菜单选择。两人使用相同玩法，联机端只提交方向，服务器填入真实席位。每个项目只包含所选的那一种规则。

Unity 工程已引用 UnityCore，首次打开时通过 OpenUPM 获取 UniTask。输入包可按 Framework/docs/input.md 接入。

- last-stone 轮流拿一颗或两颗，拿走最后一颗的人获胜。单机共用同一设备，联机按席位行动。
- relay-run 每半秒经过一面旗。按屏幕提示向右或向左，在 20 秒内通过所有旗子。联机两人共同控制。
- puck-rush 通过 Push 施加冲量，Brake 施加反向冲量。在 20 秒内将球送至右侧目标，数字为厘米。联机两人共同施力。

在 `Unity/Assets/Game/Rules/Round.cs` 修改玩法。`Unity/Assets/Game/Hosting/ChallengeModule.cs` 和 `RoundCodec.cs` 管理 v2 编解码与对局创建。实时物理模板由 Hosting 注入工厂，规则只使用物理契约。`ChallengeScreen.cs` 负责交互。game.scenario.json 的 goal 控制目标。click.commands.json 保留统一的示范操作文件名，供 CLI 和 Server demo 使用。实时模板使用通用权威房间，预测和迟到回算按游戏需要另行接入。

```sh
python Framework/scripts/game.py doctor
python Framework/scripts/game.py run
python Framework/scripts/game.py verify --output TestResults/first
python Framework/scripts/game.py benchmark --output TestResults/bench
python Framework/scripts/game.py report TestResults/first TestResults/bench
```

联机使用 `python Framework/scripts/game.py server start`。两位玩家连接同一网关，创建房间后交换邀请码，第二位加入后开局。验收后用 `python Framework/scripts/game.py server stop <manifest.json>` 停服。

首次提交请保留生成器暂存的 Framework 子模块。换机后递归克隆并运行 `python Framework/scripts/game.py prepare`。详细命令、平台限制和升级步骤见 [框架项目工具说明](Framework/docs/game-tools.md)。
