# 在自己的规则里使用 Jolt

安装时会准备 Unity 和 Runner。首次构建需要 Windows x64 上的 Visual Studio C++ x64 工具、CMake 和 Ninja，Linux x64 上的 C++ 编译器、CMake 和 Ninja，或 Apple Silicon 上的 arm64 .NET、Xcode 命令行工具、CMake 和 Ninja。Git 会获取框架锁定的 Jolt 和 joltc 源码。相同框架提交在同一平台可复用校验过的本机缓存。

Unity 与 Runner 共用两层源码。`Assets/Game/Rules` 只引用 `AiNative.Physics` 接口，接收工厂并持有世界：

```csharp
using System;
using AiNative.Physics;

public sealed class PhysicsRound : IDisposable
{
    private readonly IPhysicsWorld _world;
    public PhysicsRound(IPhysicsWorldFactory factory) { _world = factory.Create(); }
    public void Step() => _world.Step(1f / 60f);
    public void Dispose() => _world.Dispose();
}
```

`Assets/Game/Hosting` 引用 `AiNative.Physics.Jolt`，创建对局时注入具体实现：

```csharp
using AiNative.Physics.Jolt;

public static class PhysicsRounds
{
    public static PhysicsRound Create() => new PhysicsRound(new JoltWorldFactory());
}
```

实际游戏通常为每局创建一次世界，在规则的固定 Tick 内调用 `Step`，结束对局时调用 `Dispose`。需要保存物理状态时将 `world.Capture()` 的状态纳入游戏存档，并在模块 `NativeLibraries` 中声明 `ainative_jolt`。Runner 从自身输出目录加载准备好的库与构建记录。

游戏仓库保存规则和构建引用。换机或更新框架后，在游戏根目录运行 `python Framework/scripts/game.py prepare`。准备命令只生成当前主机的原生库（win-x64、linux-x64 或 osx-arm64）；在对应平台准备和构建交付物。
