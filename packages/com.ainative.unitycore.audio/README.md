# UnityCore Audio

游戏通过 FMOD Studio 事件播放二维音效和背景音乐。音效可以叠加，一次只保留一首音乐。游戏负责选择事件、加载 Bank，在模块关闭后卸载 Bank。循环段和混音在 FMOD Studio 中配置。

## 在游戏中接入

1. 向游戏导入含目标平台原生库的 **FMOD for Unity**。本包使用 `FMODUnity` 程序集，已验证 2.02.30。官方安装包和说明见 [FMOD for Unity](https://github.com/fmod/fmod-for-unity#fmod-for-unity)。
2. 在 FMOD 设置里选好 Bank 源，在场景相机上添加 Studio Listener。先确认游戏能加载 Master Bank 和目标事件所在的 Bank。测试另需匹配版本的桌面 Bank。
3. 在 Unity Package Manager 通过 **Install package from disk** 依次选择框架内 `packages/com.ainative.unitycore/package.json` 和本包的 `package.json`。UnityCore 需要 UniTask 2.5.11，已有框架游戏可沿用原配置；首次接入的项目可参考 [NetworkDemo 的 OpenUPM 配置](../../examples/unity/NetworkDemo/Packages/manifest.json)。游戏自身使用 asmdef 时添加 `AiNative.UnityCore.Audio`、`FMODUnity` 和启动代码涉及的 `AiNative.UnityCore`、`UniTask` 引用。
4. 在游戏现有启动入口注册一次，与其他模块一起启动。将音频引用声明为可序列化的 `FMODUnity.EventReference` 字段，然后在 Inspector 选择事件。

```csharp
var core = AiNative.UnityCore.Core.Inst;
core.RegisterModule(new AiNative.UnityCore.Audio.AudioModule());
await core.RunAsync();

AiNative.UnityCore.Audio.IAudio audio = core.GetModule<AiNative.UnityCore.Audio.IAudio>();
// click 和 theme 为 Inspector 中已选定的二维事件。
audio.PlaySound(click);
audio.PlayMusic(theme);
audio.StopMusic();
```

其他模块在 `AfterInitialize(ICore core)` 中调用 `core.GetModule<IAudio>()`，将结果存入 `IAudio` 字段供后续播放使用。已有调用方将 `GetModule<AudioModule>()` 改为 `GetModule<IAudio>()`。

播放方法在主线程、Core 启动完成后调用。`PlaySound` 接受一次性音效，`PlayMusic` 支持循环事件；再次调用会从头播放，传入无效引用时保留原音乐。`StopMusic` 可重复调用。`await core.CloseAsync()` 会立即停止本模块创建的音乐和未播完的音效，再次启动可复用同一个模块。其他 FMOD 使用方拥有的实例由各自释放。

## 复验

在单独的 Unity 测试工程内完成上述依赖配置，将 `com.ainative.unitycore.audio` 加入工程 manifest 的 `testables`。指定专用的桌面 Bank 目录，包含 Master、依赖 Bank、至少一个持续一秒以上的二维一次性事件和一个持续一秒以上的二维循环音乐事件。让测试自行加载这组 Bank。未提供目录时，真实播放用例会标记为跳过。

```powershell
$env:AINATIVE_AUDIO_TEST_BANKS = 'C:/AudioFixture/Build/Desktop'
unity test C:/AudioTestProject --mode PlayMode --filter AiNative.UnityCore.Audio.Tests
```

用例通过 FMOD 原生接口读取实例数量、音乐播放状态和旧音乐句柄，检查音效叠加、换曲、停止、关闭和重启。验收环境与结果见[总索引](../../docs/acceptance-index.md)。
