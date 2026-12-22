# 开发自己的游戏

用 Unity **6000.3.31f1** 打开本仓库的 `Unity/`，双击 `Assets/Scenes/Main.unity`，按 **Play**。安装了联机功能时先在主菜单选择单机。点击 **Add point**，中央的数字从 0 变成 1。创建工具已经准备好了 DLL。

场景的 Start 调用 `GameApplication.Open(this)`。应用按已安装的功能统一启动服务，场景重载复用启动结果。后装存档或联机会增加对应的 GameApplication 分部文件和程序集引用。

Unity 工程已引用 UnityCore，首次打开时通过 OpenUPM 获取 UniTask。输入包可按 Framework/docs/input.md 接入。生成项目后可运行 `python Framework/scripts/game.py verify --output TestResults/first`。完整命令和升级预演见 Framework/docs/game-tools.md。

## 改第一条规则

打开 [ScoreRules.cs](Unity/Assets/Game/Rules/ScoreRules.cs)，把 `_score + 1` 改为 `_score + 2`。回到 Unity，等脚本编译完成，再进入 Play 点击按钮。Runner 和可选的 Server 都引用 [Game.Hosting](Hosting/Game.Hosting.csproj)，再由 [Game.Rules](Rules/Game.Rules.csproj) 编译同一份玩法源码。协议解析留在 Hosting，计分规则只引用内核。联机项目还可以运行 `dotnet run --project Server -- demo` 查看服务器算出的分数。

| 想改什么 | 在哪里改 |
| --- | --- |
| 加分规则、命令和游戏状态 | [ScoreRules.cs](Unity/Assets/Game/Rules/ScoreRules.cs) |
| 初始分数 | [game.scenario.json](Unity/Assets/StreamingAssets/game.scenario.json)，Unity 和 CLI 都读它 |
| 游戏标识、命令或存档的数据格式 | [ScoreModule.cs](Unity/Assets/Game/Hosting/ScoreModule.cs)。更改游戏标识时，同步改场景配置的 `gameId` |
| 按钮、文字和场景布局 | [ScoreScreen.cs](Unity/Assets/Game/ScoreScreen.cs) 和 Unity 里的 [Main 场景](Unity/Assets/Scenes/Main.unity) |

## 运行、存档和回放

以下命令在游戏仓库根目录运行，使用仓库 `global.json` 指定的 .NET SDK。第一条命令模拟一次点击，输出中的 `observation` 就是分数。输出文件需要使用新文件名。

```sh
dotnet run --project Runner -- run --scenario Unity/Assets/StreamingAssets/game.scenario.json --seed 0 --commands click.commands.json --snapshot-out first.snapshot.json --replay-out first.replay.json
dotnet run --project Runner -- replay --input first.replay.json
dotnet run --project Runner -- run --snapshot first.snapshot.json --commands click.commands.json
```

回放和读档使用生成文件时的游戏构建与环境。修改规则后，用新文件名再录一遍。

场景测试在 Unity 的 **Window → General → Test Runner → PlayMode**，点击 **Run All**。它会打开 Main 场景、给按钮发送一次点击，并核对画面与规则算出的分数。安装了 Unity CLI 也可以运行 `unity test Unity --mode PlayMode`。[测试源码](Unity/Assets/Tests/ScorePlayTests.cs)

## 首次提交、重新克隆和升级

在游戏仓库根目录运行 `python Framework/scripts/game.py add` 可以交互选择尚未安装的功能，也可以直接指定：

```sh
python Framework/scripts/game.py add physics
python Framework/scripts/game.py add multiplayer
```

两项可以一次添加。安装完成后，`docs/physics.md` 提供创建、推进和释放 Jolt 世界的代码，`docs/multiplayer.md` 说明如何启动本地服务、用两个客户端建房以及更换房间界面。选择的功能记录在 `game.json`；把它和新增的源码、配置一起提交。此前用 `new_game.py` 创建的游戏升级到含此工具的框架提交后可直接使用相同命令。

装好物理后，可以在 `Assets/Game/Hosting` 中创建 Jolt 世界，由 Unity 和 Runner 共用。`Assets/Game/Rules` 只引用 `AiNative.Physics` 接口：

```csharp
using (var world = new AiNative.Physics.Jolt.JoltWorldFactory().Create())
{
    world.Step(1f / 60f);
}
```

生成器已经把游戏源码和 `Framework` 子模块版本放入 Git 暂存区。在游戏仓库运行 `git commit -m "Create game"`，然后照常管理自己的远程仓库。子模块记录的提交需要能从 `.gitmodules` 中的框架仓库取得。

在另一台机器安装 Git、Python 3.9+、对应的 .NET SDK 和 Unity Editor，运行：

```sh
git clone --recurse-submodules <游戏仓库地址> MyGame
cd MyGame
python Framework/scripts/game.py prepare
```

普通克隆可以先补跑 `git submodule update --init --recursive`。框架 DLL 由准备命令生成，游戏规则源码由 Unity 自动编译。

升级前关闭 Unity，停止服务并提交游戏仓库的改动。先确认目标提交可信，再从游戏仓库根目录预演。将 REV 换成目标提交或标签，输出目录每次使用新路径。

```sh
git -C Framework fetch origin
python Framework/scripts/game.py upgrade REV --output TestResults/preview
```

核对预演报告中的文件差异和玩法结果后，才应用同一目标版本。

```sh
python Framework/scripts/game.py upgrade REV --output TestResults/upgrade --apply
git status --short
```

按 `Framework/docs/game-tools.md` 检查升级范围。保留定制的 `global.json`、玩法和场景，遇到冲突先比较差异。复验 CLI 与 PlayMode 后再提交变更。普通 `prepare` 用于恢复依赖，部分旧物理模板还会按原始文件摘要更新未定制的加载器。
