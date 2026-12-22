# 客户端本地化

GridGame 和 PhysicsSandbox 的主菜单右上角显示下一种语言的名称。首次启动使用简体中文，点击 English 后立即切换，再点「简体中文」切回。选择按游戏分别保存在本机。单机、联机界面使用同一份文案，房间号、端口、玩家输入、协议错误码和控件标识保持原值。

在 [Unity 管理窗口](localization-editor.md)编辑和试调，用[翻译工具](localization-agent.md)检查术语、生成候选并审核。设计取舍见[本地化工具设计](localization-proposal.md)与[交付计划](localization-review.md#交付顺序)。

## 应用生命周期与档案

[GameLanguage](../packages/com.ainative.unity.localization/Runtime/GameLanguage.cs) 可以独立创建并由游戏释放。省略 `profileId` 会继续使用原有游戏偏好。按玩家隔离时，构造时传入稳定的非空档案 ID。更换档案前先释放旧实例。旧语言实例不再保存选择，也不再向剩余监听者派发变化。

需要统一启停时，在游戏程序集另引用 `AiNative.UnityCore.Localization`，注册 `new LanguageModule(() => new GameLanguage(gameId, profileId: activeProfile))`。依赖者声明 `RequireModule<IGameLanguage>()` 并在绑定阶段取回接口，使用其 `Current`。每轮要求工厂创建新实例，关闭时模块负责释放。仅在安装 UnityCore 时编译[语言模块](../packages/com.ainative.unity.localization/Runtime/UnityCore/LanguageModule.cs)。基础本地化程序集不依赖 UnityCore。已有独立托管的应用无需重复注册。

## 策划改文案

| 游戏 | 编辑源 | 结构 | 刷新命令 |
| --- | --- | --- | --- |
| GridGame | [Strings.xlsx](../examples/config/GridGame/Localization/Strings.xlsx) | [schema.json](../examples/config/GridGame/Localization/schema.json) | `python3 scripts/localization.py GridGame --strict` |
| PhysicsSandbox | [Strings.xlsx](../examples/config/PhysicsSandbox/Localization/Strings.xlsx) | [schema.json](../examples/config/PhysicsSandbox/Localization/schema.json) | `python3 scripts/localization.py PhysicsSandbox --strict` |

1. 在 Excel 的 Strings 工作表第 7 行起修改。保留前 6 行的中文列名、字段、类型、约束、目标端和说明。第一列 id 是代码使用的键，修改文字时保持原键。新增键用大写英文字母开头，后面允许英文、数字和下划线。不要用 TextKeys。
2. 参数从 `{0}` 连续编号到最多 `{9}`，允许调换顺序、重复使用和在单元格内换行。字面量花括号用 `{{` 和 `}}`。例如棋盘的 Turn 以阵营和回合数为参数，英文可以写成 `Turn {1} · {0} to play`。
3. 本机 Editor 已开启 Watch Excel 时，保存现有文案即可在同一局查看。改参数、加键或调整语言列表后先退出 Play，执行表中命令。准备正式包时重新生成词表，等 Unity 导入后用相应游戏菜单的 Build and deploy 项重新构建业务资源。切换已装入的语言时无需重载场景。
4. 项目原有的 `python3 scripts/unity_grid.py prepare` 和 `python3 scripts/unity_physics.py prepare` 都会准备本地化数据。提交工作簿、结构、生成的 `Assets/Play/TextKeys.g.cs` 以及 Unity 的 meta 文件。生成的资源和 DLL 由准备脚本安装。单独执行表中命令时会同步更新已有的 `artifacts/unity-plugins.json`，安装后被手动改过的 DLL 仍会被拒绝。

默认语言由 schema 中 id 之后的第一个语言字段决定。默认翻译不能为空。其余语言的字段声明为可空，留空时开发构建会提示具体单元格并回退到默认语言。`--strict` 拒绝漏译。重复主键、公式、错误表头、无效参数和参数集合不匹配都阻止安装。所有语言同时改变参数数量时，重新生成的方法签名会改变，必须同步修改 C# 调用并编译 Unity 工程。

## 新增语言和字体

在 schema 的 Strings 表末尾增加一个 string 字段，例如 `ja_JP`，设置 `nullable` 为 true，填入中文列名和说明。语言名使用目标平台支持的区域标记，字段名用下划线代替连字符。用已有的配置工具生成保留原翻译的副本，输出目录需为新路径。

```sh
dotnet run --project src/AiNative.Config.Tool -- template \
  --root examples/config/GridGame/Localization --out artifacts/grid-languages
```

核对副本后替换原工作簿，填好译文。LanguageName 使用各语言自称，例如日本語。切换按钮按 schema 的语言顺序循环。启动时依次尝试保存值、其父语言和默认语言。显式切换只接受已声明的语言。

默认沿用两款示例的动态系统字体。可在 Unity 工程的 `Assets/Resources/Localization/Fonts/` 下放入有使用授权的独立字体，如 `ja-JP.ttf`。切换按钮使用目标语言的字体。自带字体缺少静态文案或回退文案中的字形时，日志给出字符和文案键，并改用系统字体。动态参数、玩家输入和设备实际字体覆盖仍需在目标平台检查。示例使用 uGUI Text，当前示例仍使用旧表，未启用数量分支、从右向左排版或字体资源下载。

## 扩展词表

在内存中构造 TranslationTable。每条 TranslationRow 可设置 Extended、Parameters 和 Variants。参数按声明顺序传值，在翻译中通过名称引用，例如 `{count:N0}`。条件只负责选句，明确的数量值优先于数量类别。需要省略显示参数时在分支的 Omit 中列出名称，精确数量分支可以省略对应的数量。使用 TextOptions 在构造时注册游戏自定义格式及数量规则。

- 静态嵌套写作 `{@StartGame}`，引用无参数文案。动态嵌套传入 TextReference，保留原键和实参。构造时检查静态引用，运行时限制嵌套深度为 64、单次展开为 4096 次。
- 在 Fallbacks 中按语言指定有序回退目标，最后使用首列。SourceLanguage 可查询默认句的实际语言。扩展句按实际译文选择数量规则和格式。旧编号参数仍按请求语言格式化。
- [数量规则生成器](../scripts/generate_cardinals.py)固定使用 [CLDR 48.2.0](https://github.com/unicode-org/cldr-json/blob/48.2.0/cldr-json/cldr-core/supplemental/plurals.json)，校验输入摘要后运行 `python3 scripts/generate_cardinals.py plurals.json src/AiNative.Localization/CardinalRules.g.cs`。生成文件随源码提交，见 [Unicode 许可](../src/AiNative.Localization/Unicode-LICENSE.txt)。运行时无需下载。

## 新项目

在仓库外创建带本地化的单机模板，或在已有游戏目录追加。未启用该功能时保持原模板依赖。

```sh
python3 scripts/game.py create ../MyGame --mode singleplayer --localization --non-interactive
cd ../MyGame
python3 Framework/scripts/game.py prepare
```

旧游戏在自己的目录运行 `python3 Framework/scripts/game.py add localization --non-interactive`。将 [GameTexts](../templates/features/localization/Unity/Assets/Game/GameTexts.cs) 挂到 Canvas，指定问候与得分两行文字和语言按钮。编辑 Localization/Strings.xlsx 后运行 prepare。提交项目自己的 translation.json、工作簿、生成的键和 Unity 元数据。模板默认把小词表全部内置。

## 开发接入

[词表](../src/AiNative.Localization/TextCatalog.cs)使用 .NET Standard 2.1 和标准库，复制内存中的数据并校验。读取时使用指定语言的数字格式，不修改进程区域。未知键显示 `[[键名]]`。格式错误或参数数量不对时报告错误。[配置工具](../src/AiNative.Config.Tool/LocalizationBuild.cs)复用现有的工作簿读取与校验，输出供 JsonUtility 读取的语言数组和文案行，以及生成 C# 所需的参数个数。Excel 依赖保留在工具侧，服务器和 v2 的场景、快照与回放不增加语言字段。

独立项目按需引入 [Unity 本地化包](../packages/com.ainative.unity.localization/package.json)，在自己的表现程序集引用 `AiNative.Unity.Localization`。可调用 [prepare_localization](../scripts/localization.py) 并传入 Unity 工程和自有配表的绝对路径。安装目录沿用示例的 Assets/Play、Assets/Plugins/AiNative 和 Assets/Resources。该脚本在完整生成后统一写入，拒绝覆盖同名手写 C# 文件。每个应用拥有一个 [GameLanguage](../packages/com.ainative.unity.localization/Runtime/GameLanguage.cs)，销毁时调用 Dispose。两款示例可以通过 GridUiApplication.Language 和 SandboxApplication.Language 取得。

```csharp
// GridGame 的启动窗口关闭后，使用应用持有的实例。
var language = app.Language;
string label = language[TextKeys.EndTurn];
string turn = TextKeys.Turn(language, "A", 3);
language.Select("en");                  // 仅当前实例
language.Select("en", remember: true);  // 记住本机选择
```

Presenter 恢复时订阅 Changed 并主动绘制一次，暂停或解绑时取消订阅。静态按钮由 StaticLabels 绑定，挂起时 Clear，激活后恢复。输入框只修改提示文字。动态文案保留业务状态和原始错误码后重新格式化。参考[棋盘菜单](../examples/unity/GridGame/Assets/Play/GridMenu.cs)、[联机界面](../examples/unity/GridGame/Assets/Play/GridRemotePresenter.cs)和[球赛界面](../examples/unity/PhysicsSandbox/Assets/Play/SandboxFrontPresenter.cs)。自动化可以按稳定标识 `GridMenu.Language`、`MainMenu.Language` 操作语言按钮。调试日志和未映射的底层异常保留原始信息。

## 验收

当前覆盖与实测结果见[扩展验收记录](localization-acceptance.md)。下方 2026-12-14 数据保留为扩展前的基线。

只检查翻译时可以直接调用工具，输出 JSON 含语言、键数、缺失项和警告，失败返回非零退出码。指定 `--out` 只发布到新目录。

```sh
dotnet run --project src/AiNative.Config.Tool -- localize --root examples/config/GridGame/Localization --strict
dotnet build
dotnet test tests/AiNative.Localization.Tests --no-build
python3 scripts/test_localization.py -v
python3 scripts/server/verify_unity.py --run-id localization-grid
python3 scripts/unity_physics.py verify --output TestResults/localization-arena
python3 scripts/server/verify_remote_clients.py --clients macos --run-id localization-grid-player
python3 scripts/server/verify_physics_clients.py --arena --run-id localization-arena-player
```

服务端联调和图形验收分别使用新的 run-id 和输出目录。GridGame 的双网关脚本覆盖两种 Domain Reload 下的棋盘、联机重连和 Unity 与 CLI 的轨迹对照。PhysicsSandbox 检查菜单、生命计数、网络延迟、退出确认和物理世界释放。两款示例的语言切换用例会在相应的图形验收目录下生成 menu-en.png。

### 2026-12-14 本机记录

基线为 `ad491f2b9ce4821d4d964530428abc3a1a3b8544` 加本次工作区改动。环境为 macOS 26.7.3 arm64、Unity 6000.3.23f1、Metal、.NET SDK 10.0.202。本机 `TestResults/localization/changes.json` 保存文件摘要。对变动文件按仓库相对路径排序，排除 Markdown，每行取 SHA-256、两个空格、路径和 LF，以 UTF-8 计算的总摘要为 `40e8a1f0f346a023b97dfecc74d21af4efcba326f8b07e85c957f4a4eed66fd2`。

- GridGame 的 71 个键、PhysicsSandbox 的 63 个键均通过双语严格检查。真实工作簿集成测试 6 项、配置回归 9 项、输入配表回归 6 项、架构和准备脚本回归 14 项通过。独立审查后补上了跨语言同时改变参数数量的编译约束和字体缺字检查。
- 在临时副本增加 ja_JP 列并用 template 迁移，71 对原译文均保持一致。用 export 写回一个日文自称后，漏译从 71 格减至 70 格，严格检查定位到 Strings.xlsx/Strings!D10。此项只验证增列流程，游戏随附语言为简体中文和英文。
- GridGame 的 `TestResults/server/localization-grid-b` 中，两种 Domain Reload 模式各通过 23 项 PlayMode，另通过 2 项 EditMode。切换语言后复查已保存的偏好、当前场次和 Tick。快慢两套表现共完成 4 次轨迹对照。双网关联机每种模式均对齐 16 帧和 13 个 Worker 检查点，双方各恢复连接一次。
- 初次棋盘验收 `localization-grid-a` 在关闭 Domain Reload 时发生一次重连后输入超时。补充现场诊断后整套复验通过，未确认首次超时的根因。球赛的 `TestResults/localization/arena-a` 和 `arena-b` 分别有 3 项和 5 项虚拟输入失败，第二轮记录到 Game 视图失焦且没有设备采样。`arena-c` 的输入断言已通过，但替换整个 InputSettings 会销毁原临时实例，导致一项清理失败。修复后仅在隔离 Editor 的五个虚拟设备测试内临时调整并恢复两项输入设置，保留原断言和超时。这些用例不验证正式包失焦时的输入行为。
- `dotnet restore --locked-mode` 和构建成功。全仓 Debug 测试 792 项通过，零跳过，其中含本地化 16 项。另以 Release 运行本地化测试 16 项通过。架构检查通过。`dotnet format --no-restore --verify-no-changes` 返回 0，333 个文件无格式改动，加载工作区时报告部分项目引用缺少匹配的元数据引用。详见本机 `TestResults/localization` 下的 `dotnet.log`、`verified.log`、`regression.log` 和 `format-details.log`。
- 棋盘 Editor 使用格式化前的词表 DLL，SHA-256 前缀为 `2b1eaaeb562d`。格式化后的 DLL 前缀为 `412a91fd13ec`。核对了全部 18 个方法的 IL 字节，结果相同。独立包均从隔离工程副本重新生成严格词表，核对游戏和本地化包的运行时代码后构建，验收脚本使用 `--built-player` 指向生成的应用。
- `TestResults/server/localization-grid-player` 记录 macOS arm64 IL2CPP 棋盘单机在第 6 步结束，自动返回、开新局、重开与释放均通过。双客户端各重连一次，16 帧与 13 个 Worker 检查点匹配。
- `TestResults/server/localization-arena-player/summary.json` 记录 macOS arm64 IL2CPP 球赛单机运行至 Tick 300，退出后物理世界数为 0。四客户端在 Tick 300 至 420 之间对齐 41 个快照，客户端 3 成功重连，服务已退出。独立包验收覆盖默认语言下的单机和联机，双语切换由 Editor 测试直接操作。
- 修复清理异常后，`TestResults/localization/arena-d` 中两种 Domain Reload 模式各通过 62 项 PlayMode 与 28 项 EditMode，零跳过。切换语言时生命计数和退出弹窗同步刷新，场次保持不变。匀速、追帧、从 Tick 90 和 91 恢复的共 8 次 CLI 对照全部一致。

图形验收使用隔离工程。已核对两款示例的英文菜单和 Mac 独立包中文对局截图。未验 Windows、移动真机、额外字体文件或第三种语言的实际排版。本次为本机结果，未运行远端 CI。

## 内置启动窗口与业务词表

没有 bootstrap.json 的旧项目仍用整表。需要离线启动时，在 schema.json 旁增加 bootstrap.json。keys、books 和 modules 取并集，modules 匹配 Strings.category。工具自动加入静态嵌套引用，输出各键入选原因。可选的 roots 和 assets 声明文件级依赖，间接依赖也必须随包提供。

```json
{
  "keys": ["StartupProgress", "StartupFailure", "StartupRetry"],
  "books": [],
  "modules": [],
  "roots": ["Window"],
  "assets": {
    "Window": {"builtIn": true, "requires": ["Image"]},
    "Image": {"builtIn": true}
  }
}
```

严格准备后，Resources/AiNativeLocalization.json 仅含启动文案。把 Assets/Localization/AiNativeBusiness.json 登记到业务资源组。业务包是完整快照，保留启动键用于统一替换。进度键接收版本串和 int 百分比，错误键接收版本串和错误码，重试键无参数。

1. 创建带 StartupWindow 的预制体。在 Resources 中用 Create → Localization → Startup Resources 登记预制体、内置词表、语言顺序和可选字体、图片。字体按语言顺序配置。BusinessFolders 声明只能由业务资源提供的目录。构建检查会沿 Unity 资源依赖阻止从内置窗口引用这些目录。
2. 应用先以 `settings.CreateLanguage(game, policy)` 创建唯一实例，再以 `settings.Show(language, retry)` 打开窗口。StartupLanguage 依次检查指定值、保存值、宿主提供的系统语言及其地区映射、可用父语言和默认语言。加载中调用 Progress，失败调用 Fail。配置自身损坏时用 `StartupResources.Emergency(code, retry)` 显示独立提示。
3. 使用 UnityCore Assets 的项目可安装 [`com.ainative.unitycore.localization.assets`](../packages/com.ainative.unitycore.localization.assets/package.json)。等 `IAssets` 就绪后，在原有语言实例上调用 `await language.LoadAsync(language.Current, LanguageAssets.From(assets, "Assets/Localization/AiNativeBusiness"))`。棋盘与球赛的业务词表是完整快照。它们传入 `releaseCatalogAfterRead: true`，复制数据后立即归还 TextAsset，字体与布局的租约仍随语言包释放。可另传字体、布局地址，地址中的 `{language}` 表示目标语言。独立宿主也可自行返回 LanguagePack。候选必须覆盖内置键及参数签名。业务键变更另由代码生成和引用检查约束。
4. 加载成功才关闭窗口。缓存容量 CacheCapacity 默认 0。取消、过期或验证失败会释放候选。旧包在 Changed 通知后归还。先解绑业务界面，再调用 ReturnToStartup 并关闭 Assets 作用域。应用退出时 Dispose。没有更新服务器或独立客户端热更新。

已有项目升级这个适配包时，在 [manifest.json](../examples/unity/GridGame/Packages/manifest.json) 中将包名和本地目录名都改为 `com.ainative.unitycore.localization.assets`，让 Unity 刷新 `packages-lock.json`。按名称引用程序集的 [.asmdef](../examples/unity/GridGame/Assets/Play/GridGame.Play.asmdef) 和 C# 的 `using` 都改用 `AiNative.UnityCore.Localization.Assets`。程序集 GUID 保持不变。只使用基础包 `com.ainative.unity.localization` 的项目无需迁移。

可用 `python3 scripts/verify_unity_localization.py --output TestResults/localization-boot` 在新目录运行隔离验收。包含真实预制体构建检查、Assets 编辑器模式下失败后重试，以及两种 Domain Reload 设置下的启动、乱序完成和资源释放测试。

## 绑定控件和按键提示

uGUI Text 添加 LocalizedLabel，填入 Key。由宿主调用 Bind(language)。静态按钮到这一步即可。带参数的标签再调用 Set，例如 `label.Set("Turn", team, turn)`。隐藏时取消监听，重新显示时按当前语言重绘。不要把玩家输入框交给文案组件。一个标签只能有一个最终写入者。

| 包 | 接入方式 |
| --- | --- |
| [基础包](../packages/com.ainative.unity.localization/Runtime/TextBinding.cs) | 也可用 TextBinding(language, write) 绑定自定义文本，先 Set，窗口缓存调用 Pause，恢复调用 Resume，销毁时 Dispose。 |
| [TMP](../packages/com.ainative.unity.localization.tmp/Runtime/LocalizedTmp.cs) | 在 TMP_Text 所在对象添加 LocalizedTmp，按语言顺序配置可选的 TMP 字体。Bind、Set 和 Unbind 与 uGUI 相同。 |
| [UI Toolkit](../packages/com.ainative.unity.localization.toolkit/Runtime/ToolkitLabel.cs) | 创建 ToolkitLabel(language, label)，调用 Set。脱离面板自动暂停。可传入按语言选择字体的函数。用完 Dispose。 |
| [Input](../packages/com.ainative.unity.localization.input/Runtime/InputPrompt.cs) | 创建 InputPrompt(gameInput, language, actionId, pathToKey, write)，传入控件路径到文案键的映射。设备按键、玩家改键和语言变化会更新提示。摇杆等非按钮活动可显式调用 UseDevice。窗口销毁时 Dispose。 |

RichText 默认关闭。打开时保留翻译里的标签，并在字符串参数中的尖括号起始符和反斜杠后插入零宽字符，避免昵称被当成标记或 Unicode 转义。普通 Format 仍返回原始文字。

LocalizedLayout 只按显式配置镜像锚点、枢轴和位置，图片本身不翻转。按需打开尺寸、偏移覆盖或指定图片。独立布局通过 TryReplace 替换应用自己持有的内容子树。transfer 在停用候选上恢复原输入、选区和滚动等状态，无法恢复时返回 false 保留旧布局。UnityCore.UI 持有的窗口根、资源实例和 Presenter 生命周期仍归窗口系统管理。

## 阿语和字体覆盖

在工具包中用 TextDirection.Apply 为指定标签设置文字方向、对齐和动态字体。三语对照和 TMP 可选依赖见[独立排版样例](../examples/unity/LocalizationDemo/README.md)。有授权源字体时，可在 AI Native → Localization → Font coverage 中选择词表和语言，检查 TMP 字体及其回退，或生成新的静态 TMP 字体资源。动态输入另配回退字体。不会覆盖原文件。

FontCoverage.Characters 收集静态文案、分支、嵌套引用和回退文字，按 Unicode 码点去重。用户名、日期、按键提示和动态引用请补充代表样本。字形存在不能保证连写、混排和断行正确，需在目标设备查看实际渲染。

Unity 编辑、迁移及预览操作见[管理窗口说明](localization-editor.md)。

离线翻译、术语、锁定和审核见[翻译工具说明](localization-agent.md)。
