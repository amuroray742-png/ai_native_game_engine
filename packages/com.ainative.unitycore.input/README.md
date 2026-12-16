# Unity 输入适配

`com.ainative.unitycore.input` 提供两个运行时程序集。游戏决定何时采样，何时把动作转成命令。

## 独立 Unity 项目

1. 在框架根目录执行 `dotnet build src/AiNative.Input -c Release`，将 `src/AiNative.Input/bin/Release/netstandard2.1/AiNative.Input.dll` 复制到游戏的 `Assets/Plugins/Input/`。
2. 在 Package Manager 中从磁盘选择本目录的 `package.json`。在 Player Settings 中将 Active Input Handling 设为 Input System Package (New)。
3. 游戏程序集引用 `AiNative.Unity.Input`。如果开启了 Override References，加入 `AiNative.Input.dll`。用有效的输入配置和动作列表创建 [DeviceInput](Runtime/DeviceInput.cs)，在 UI 处理后调用 `Sample()`，退出时调用 `Dispose()`。

## 使用 UnityCore

框架创建的游戏已安装 UnityCore。Unity 检测到 `com.ainative.unitycore` 0.1.0 或更高版本时，还会编译 `AiNative.UnityCore.Input`。需要托管时引用该程序集，显式注册 [InputModule](Runtime/UnityCore/InputModule.cs)，通过 `IPlayerInput.Current` 取得设备。每次启动由工厂创建新实例，模块关闭时自动释放。游戏仍负责采样。

uGUI、虚拟按钮和摇杆由可选的 `com.ainative.unitycore.input.ui` 提供。接入时引用 `AiNative.UnityCore.Input.UI` 程序集和同名命名空间。这个包也可独立于 UnityCore 使用。配置生成、接入示例和旧项目迁移步骤见框架仓库的 `docs/input.md`。
