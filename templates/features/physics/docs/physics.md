# 在自己的规则里使用 Jolt

安装时会准备 Unity 和 Runner。首次构建需要 Windows x64 上的 Visual Studio C++ x64 工具、CMake 和 Ninja，Linux x64 上的 C++ 编译器、CMake 和 Ninja，或 Apple Silicon 上的 arm64 .NET、Xcode 命令行工具、CMake 和 Ninja。Git 会获取框架锁定的 Jolt 和 joltc 源码。相同框架提交在同一平台可复用校验过的本机缓存。

下面的代码可放入 Unity 与 Runner 共用的规则中：

```csharp
using AiNative.Physics;
using AiNative.Physics.Jolt;

using (IPhysicsWorld world = new JoltWorldFactory().Create())
{
    world.Step(1f / 60f);
}
```

实际游戏通常为每局创建一次世界，在规则的固定 Tick 内调用 `Step`，结束对局时调用 `Dispose`。需要保存物理状态时将 `world.Capture()` 的状态纳入游戏存档，并在模块 `NativeLibraries` 中声明 `ainative_jolt`。Runner 从自身输出目录加载准备好的库与构建记录。

游戏仓库保存规则和构建引用。换机或更新框架后，在游戏根目录运行 `python Framework/scripts/game.py prepare`。准备命令只生成当前主机的原生库（win-x64、linux-x64 或 osx-arm64）；在对应平台准备和构建交付物。
