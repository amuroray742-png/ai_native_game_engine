# Shader 自动收集与运行采集

入口在 ResourceGroups Inspector；先创建 `Create > AI Native > Assets > Shader Settings` 并绑定 `Shaders`。旧的 `Generate declared shader variant collection` 保持只生成 Required Variants 的行为。

## 静态扫描与合并生成

点击 **Generate merged shader variant collection**，选择一个新的 `Assets/*.shadervariants` 路径。工具按资源组构建计划扫描实际纳入的材质（含依赖和子资产），将材质 Shader 与启用关键字组合交给 Unity 的标准 SVC 校验，收集有效 PassType。它不按 Shader 名称猜测 URP 类型，也不枚举所有关键字排列。

随后合并 Shader Settings 的 **Runtime Collections** 与 **Required Variants**。关键字去重、排序后，按 Shader 对象身份、PassType 和关键字集合去重。Required Variants 仍是人工补充入口，自动生成不会改写它。Additional Shaders 是扫描上下文线索；只列出 Shader 不会展开其所有变体。

输出旁的 `.generation.json` 记录静态、录制、手动来源条数、重复数、最终条数和未能生成静态候选的材质。来源条数允许重复，最终条数才是集合中的唯一变体数。Unity 原生录制条目可能在重载或 Shader 修改后失效（本轮在 Shader Graph ShadowCaster 上复现）；此类条目记入 `RejectedRecordedVariants` 和 Notes，包含来源文件、Shader、Pass、关键字与校验原因，不计入输出或覆盖证明。Required Variants 的无效声明仍直接失败。生成失败不发布半成品；已有集合、meta 或报告不会被覆盖。

将生成集合加入资源组，构建后通过 `WarmupShadersAsync` 加载预热。更新输入后选择新路径生成，并替换资源组内旧集合引用；当前入口不就地更新已有集合 GUID，也不会自动部署内容。

## 指定目标管线关键字

当有效的材质组合被目标管线裁剪时，可以在 **Keyword Contexts** 按实际 Shader 和 PassType 列出目标管线的关键字集合，每种允许的配置一条。留空或未命中时保持原来的合并行为。只填管线控制的词，材质词（例如 `_EMISSION`）应由扫描或录制提供。工具不会推断这些词属于哪条管线。

- 同一 Shader 和 PassType 下，各组的并集界定本次控制的关键字。候选已携带的受控词必须全部属于同一个目标组。每个兼容组产生一个候选，只补缺词，保留其他词。无兼容组时报 `ShaderContextConflict`。
- 此规则同时作用于扫描结果和通过 SVC 校验的实录。只有补齐后的组合进入合并结果，原录制文件不变。若还需保留某个子集，须将其也声明为目标组，并确认目标管线实际编译它。显式 `Required Variants` 的受控词须精确匹配其中一组，工具不会替它补词。原始候选和补齐后的候选均检查排除规则。
- 报告中的 `MaterialCompletions` 和 `RecordedCompletions` 统计去重前实际补词的输出条数，可能超过输入数。Notes 记录来源路径、Shader、PassType 和变更前后的词。生成仅在 Editor 执行，不会修改质量档或开启自定义裁剪。
- 目标平台的 Graphics、Quality 必须实际启用相应管线。声明了上下文的资源组构建时禁用本次 SBP 缓存复用，在 `build-metadata.json` 记录原因。配置变更后重新生成、构建并用严格匹配的 Player 检查。

AssetsDemo 的 [双渲染器用例](../packages/com.ainative.unitycore.assets/Tests/EditMode/AssetShaderRecordingTests.cs)针对 Lit 和 ProbeGraph 的 ScriptableRenderPipeline Pass 声明两组。两组均含 `REFLECTION_PROBE_ROTATION`、`_MAIN_LIGHT_SHADOWS`、`_ADDITIONAL_LIGHT_SHADOWS`，Forward 另含 `_ADDITIONAL_LIGHTS`，Forward+ 另含 `_CLUSTER_LIGHT_LOOP`。这是该示例的目标配置，其他工程应根据自己的质量档和实录选择。详见[第五轮原生内存专项](assets-metal-native.md)。

## Editor Play 运行采集

1. 点击 **Begin shader recording (clear Unity tracking)**。此操作清空 Unity Editor 全局的当前变体跟踪列表，但不删除已保存的集合。
2. 进入 Play，实际运行需要覆盖的场景、材质关键字、灯光和质量配置。AssetsDemo 可分别使用 Forward 与 ForwardPlus 管线。
3. 退出 Play，点击 **Save shader recording and attach to original settings**，选择新路径保存。记录自动加入开始采集时那个 Shader Settings 的 Runtime Collections；切换 Inspector 选中对象不会改变归属。
4. 再点击 **Generate merged shader variant collection**。多次录制集合可以一起合并；重复组合只保留一份。

Begin 与 Save/Cancel 之间只能有一个工具会话；会话使用 SessionState 保存，可跨 Play Domain Reload，但不跨 Editor 进程重启。取消文件选择不会丢弃会话。Cancel 只放弃本工具会话，Unity 自身仍持续跟踪渲染。录制可能包含 Scene view、预览窗口以及资源组外的 Shader；未指定目标管线关键字时，合并会保留所选录制集合中通过标准 SVC 校验的条目，便于包含动态加载的材质。如果不需要某次录制，可从 Runtime Collections 移除引用，原始文件不会被删除。

记录来自实际 Editor 绘制，不是遍历 Renderer 后推测关键字。目前没有 Player 端记录导出功能。尚未执行的场景、平台、质量配置和运行分支不会因此获得覆盖；静态扫描也不补全全部管线关键字。

## 边界与兼容

- 标准 SVC 只存 Shader、PassType、Keywords，不存 PassName。不同 PassName 对应同一组合时会合并。
- 自动结果不成为裁剪白名单，不改变 Graphics 的 Preloaded Shaders，不开启自定义裁剪或自动预热。
- 自动或录制组合与显式 Exclusions 冲突时停止生成并报告 Shader/Pass/Keywords。对于限定 PassName 的规则采用保守冲突检查，因为 SVC 无法表达 PassName。调整规则或输入后重新生成，不会静默剔除并宣称覆盖。
- `Enable Processing` 仍仅控制受管 Bundle 构建中的自定义处理；扫描、录制和集合生成不要求开启。
- 公共包不依赖 URP 程序集。运行采集桥接 Unity Editor 内部 `ShaderUtil.ClearCurrentShaderVariantCollection` / `SaveCurrentShaderVariantCollection`；集合读取使用与 Unity Inspector 相同的序列化布局。原因是该版本没有对应公开录制/枚举接口，依赖集中在 `AssetShaderRecording` 与 `AssetShaderAutoCollection.Read`。接口不可用时明确失败，升级 Editor 后必须重验，不能把空输出当成功降级。
- Unity 参考实现：[ShaderUtil bindings](https://github.com/Unity-Technologies/UnityCsReference/blob/6000.3/Editor/Mono/ShaderUtil.bindings.cs)、[SVC Inspector](https://github.com/Unity-Technologies/UnityCsReference/blob/6000.3/Editor/Mono/Inspector/ShaderVariantCollectionInspector.cs)。

## AssetsDemo 验证

[第三轮 macOS Player 预验收](assets-metal-player.md)记录了真实 IL2CPP 的预热、取消、关闭、强退与重启，下面两轮保留各自的 Editor 证据。

自动化用例位于 Assets 包的 `AssetShaderAutoCollectionTests` 与 `AssetShaderRecordingTests`。后者在 AssetsDemo 内创建独立配置，在没有 Required Variants 的情况下实际渲染 Keyword Probe、Lit、Unlit、Shader Graph，检查 Forward/Forward+ 图像像素、运行时 PROBE_GREEN 被录制、跨 Play 转换后可保存和合并，并使用 Builtin/SBP 两种后端构建后从 Bundle 加载集合执行 WarmUp。临时资产使用唯一目录；交互 Editor 中遇到用户未保存场景、或任何模式下已有录制时跳过；batch 验证只应在隔离副本执行，不破坏现场。

复现入口（建议仅隔离副本运行）：

```powershell
python scripts/verify_shader_collection.py TestResults/shader-collection-new
# 以下为 macOS Metal 专项
python scripts/verify_assets_metal.py TestResults/metal-merged-new --merged TestResults/shader-collection-new --batch
```

### 第二轮工程稳定性复验

2026-12-17，Apple M4 Pro、macOS 26.7.3、Unity 6000.3.23f1、URP 17.3.0、SBP 2.6.2。[第一轮](#2026-12-17-macos-metal-复验)只给录制测试保留了 Bundle。本轮在真实 `AssetsModule` 上也复现了原生崩溃，因此同步调整[生产预热与释放契约](assets-enhancement-urp.md#shader-流程)。[机器记录](evidence/assets-shader-auto-collection/2026-12-17-stability-02.json)包含正反例、版本指纹、构建命令和结果。原始材料在本机 `TestResults/stability-02-dc46c19-20261217-1459/`。

#### 冷导入

独立副本使用相同版本、相同内容摘要的 `VoxelizeScene.hlsl`。下表按绝对路径的文件系统编码字节数比较。所有进程退出码均为 0。

| AssetsDemo 工程路径 | 包缓存 HLSL 路径 | UnityShaderCompiler 通信错误 |
| --- | --- | --- |
| 142、143、146 | 255、256、259 | 每次 0 条 |
| 147、148 | 260、261 | 每次 2 条 |
| 修复后两套隔离工程各 79 | 各 192 | 每次 0 条 |

两次故障都出现在 `Hidden/ProbeVolume/VoxelizeScene` 的 `VoxelizeMesh` 和 `VoxelizeMeshInstanced` 顶点程序，日志另报协议头读取 0/4 字节。路径长度是本版本可重复触发的条件，不能据此推断所有编译器错误都由路径长度导致。未修改 URP、缓存源码或渲染选项。

[隔离目录分配](../scripts/unity_packages.py)在 macOS 根据当前包目录布局和最长示例名预估路径。过长时在 `/private/tmp` 或已有的短目录 `AINATIVE_CI_WORKSPACE` 下创建唯一工作区。实际位置写入输出目录的 `workspace.txt`。验收脚本检查完整日志，发现上述通信错误即失败。交付前应保留报告并按 `workspace.txt` 定位临时内容。跨卷移动已有开发内容副本的分支以注入 `EXDEV` 验证，未使用真实外置卷。

#### Metal 资源生命周期

使用第一轮 SBP 的 35 变体内容，直接 `await WarmupShadersAsync` 后立即关闭批次并关闭模块。一次运行在登记归零后收到 SIGSEGV，堆栈包含 `GpuProgramMetal::PSOCacheEntry`、`Erase` 和 `CreateGraphicsPSOJobFunc`。额外预载和记录中间日志时未稳定复现。修复前，取消、关闭子作用域、立即关闭批次、关闭模块分别在约 14、2、6、5 毫秒内结束。首版延迟释放在模块启动退役时仍等待下一帧，真实 Core 反例先失败，取消清理交由批次所属作用域后同步返回取消。

[新增 PlayMode 测试](../scripts/unity/ShaderLifetimeTests.cs)由[专项脚本](../scripts/verify_shader_collection.py)注入隔离工程，使用该轮刚构建的目录。覆盖零时间缩放下立即关闭、首次预热后取消和关闭作用域、模块关闭、等待中强退、并发重载、模块启动中退役。每轮并发测试以 64 个消费者请求同一个集合，关闭并重载共 3 次。强退先检查句柄失效与 Bundle 已卸载，再由测试释放自身引用、延后主动回收并按实例标识确认集合已销毁。生产路径没有执行全局 GC 或资源清扫。

| 检查 | 第一轮 | 第二轮 |
| --- | --- | --- |
| 完整 AssetsDemo，Domain Reload On 和 Off | 每种 EditMode 114、PlayMode 71 | 每种 EditMode 114、PlayMode 71，逐名一致 |
| Shader 收集，On 和 Off | 各 6 | 各 6，两个后端分别预热与卸载 |
| 生产生命周期 | 未覆盖 | Builtin、SBP 各跑 On 和 Off，每组 7 项，共 28 项通过 |
| 重现原生崩溃的直接调用 | 未覆盖 | 同一探针在默认并行配置另启 3 个进程，全部通过 |
| 额外条件 | 未覆盖 | 单作业线程限制、关闭并行 PSO 对照各 7 项。另在隔离副本把探针和集合拆成两组，目录确认两组依赖同一共享包，两后端各 7 项通过 |
| 构建及脚本 | 37 项目、898 个 .NET 用例、64 项 Python | 37 项目零警告零错误，898 个用例逐名保留，69 项 Python 通过 |

复验仍使用下方两条命令，每次指定空闲的新输出路径。完整回归采用 Builtin 作为示例内容后端。独立审查后仅补了工作流调用和开发内容跨卷移动，后者单独复验。本次 Unity 完整副本中没有待迁移的预构建内容。代码及相关文档均在当前工作区，临时验证树不代表用户仓库已经提交。

本轮没有验证实际 Player、其他平台、真机长时压力或远端 CI。1 秒保留窗口未得到原生作业完成信号保证。强制退出时已加载的对象可能继续占用内存，后续需要实机测量。Editor 冷导入仍有既存的 `DemoControlsLifecycle.cs` CS4014 警告，与本轮着色器通信错误分开跟踪。

### 2026-12-17 macOS Metal 复验

[第八批](architecture-batch-08.md#平台证据与未解决项)的 AssetsDemo 完整 EditMode 有一项失败。本轮在 Apple M4 Pro、macOS 26.7.3、Unity 6000.3.23f1、URP 17.3.0、SBP 2.6.2 的独立工程复验。[机器记录](evidence/assets-shader-auto-collection/2026-12-17-metal.json)保存基线树、源码及结果指纹、命令、时间线和失败尝试。原始材料在本机 `TestResults/stability-shader-dc46c19-20261217-1431/`，以下命令从仓库根目录运行，每次使用新输出目录。

```sh
python3 scripts/verify_shader_collection.py TestResults/shader-collection-metal
python3 scripts/verify_unity_assets.py --backend builtin TestResults/assets-metal
```

#### 触发条件与修复

1. 原测试用 `AssetBuilder.Build(groups, output)`，默认目标为 Windows x64。在本机播放、取色和合并均已执行，构建报 `Switching to WindowsStandaloneSupport is disabled`。现在[录制测试](../packages/com.ainative.unitycore.assets/Tests/EditMode/AssetShaderRecordingTests.cs)显式传入活动目标并校验产物目录中的平台。公共构建默认值不变。
2. 隔离副本改用 StandaloneOSX 后，SBP 的集合已预热，立即执行 `Unload(true)`，随后 Metal 工作线程在 `CreateGraphicsPSOJobFunc` 和 `GpuProgramMetal::PSOCacheEntry` 的缓存移除路径触发 SIGSEGV。使用同一份 35 变体 Bundle 单独复验，移除录制、Play 切换和第二后端构建仍能复现。仅在隔离 Editor 执行故障复现。
3. [Unity 6000.3 的 WarmUp 接口](https://docs.unity3d.com/6000.3/Documentation/ScriptReference/ShaderVariantCollection.WarmUp.html)返回 `void`。在发生崩溃的进程中，`isWarmedUp` 已为真、预热数量为 35、`ShaderUtil.anythingCompiling` 已为假。这些值不足以证明并行管线状态对象（PSO）作业已结束。对照支持资源过早销毁与后台作业发生竞争，未验证引擎内部指针的具体失效原因。

| 同一 Bundle 的独立进程对照 | 结果 |
| --- | --- |
| 仅加载和立即卸载 | 正常退出 |
| 默认并行，预热后立即卸载 | SIGSEGV，退出信号 11 |
| 默认并行，预热后让 Editor 继续运行并持有 Bundle 1 秒 | 卸载并验证集合已销毁，正常退出 |
| 仅在诊断进程传 `-max-async-pso-job-count 0`，预热后立即卸载 | 正常退出，未计入默认配置通过数 |

[录制测试](../packages/com.ainative.unitycore.assets/Tests/EditMode/AssetShaderRecordingTests.cs)只在 Metal 且支持并行 PSO 时采用上述 1 秒保留窗口。协程让出 Editor 更新，检查预热数与载入变体数相等，在 `finally` 中卸载全部 Bundle，确认集合已销毁后才写 `warmup.json`。没有更改玩家侧 `WarmupShadersAsync`、关闭流程或全局图形选项。**该窗口是测试缓解措施，无法保证高负载、其他设备或协程提前中止时的原生作业完成。** 若再次复现，应保存对应 Bundle、原生日志和版本，在隔离环境重新做时序对照。

#### 与第八批比较

| 实测内容 | Domain Reload On | Domain Reload Off |
| --- | --- | --- |
| AssetsDemo 完整 EditMode | 第八批 113 通过、1 失败，本轮 114 通过 | 本轮 114 通过 |
| AssetsDemo 完整 PlayMode | 第八批和本轮均为 71 通过 | 本轮 71 通过 |
| 收集专项 | 6 通过，手动 0，合并 40 | 6 通过，手动 0，合并 35 |
| 从真实 Bundle 预热并卸载 | Builtin、SBP 各 40 个变体 | Builtin、SBP 各 35 个变体 |

两组完整用例均与第八批 On 的名称及次数一致，无跳过。整体内容使用 Builtin 后端，录制用例单独构建两种后端。Forward 和 Forward+ 红绿切换、材质像素、实际关键字录制及跨 Play 合并断言保留。Off 有 1 条无效的 ProbeGraph ShadowCaster 录制被拒，未计入通过的变体数。最终用例另起 3 个默认配置 Editor 进程单独复跑，均通过。完整及专项运行的 18 份最终进程日志均未见上述崩溃和 JobTempAlloc 或 TLS 临时分配警告。

原[专项脚本](../scripts/verify_shader_collection.py)第二次复制时混入首次的两个后端报告，导致 On 有 2 份、Off 有 4 份。现逐轮校验并移出产物，两轮各有两份独立报告。[归档反例](../scripts/test_verify_shader_collection.py)覆盖重复、缺失、错误目标及不完整的预热和卸载证据。

锁定还原、原生桥构建、37 项目构建及架构检查通过。.NET 898 项通过，逐名比对仅归一化路由测试中的随机标识。Python 复跑 60 项边界、1 项故障注入、3 项归档测试。首次临时克隆尚未把快照设为 HEAD，生成器读到旧代码导致一项检查失败，修正临时验证环境后 64 项通过。

两套新工程的冷导入各记录两次 `Hidden/ProbeVolume/VoxelizeScene` 的 UnityShaderCompiler 通信错误，修改前的原用例冷导入也有相同记录。后续录制与完整测试进程未见该错误，仍需单独排查。未执行 Windows、Player、真机、长时压力、人工画面或远端 CI 验收，发布条件仍按[路线图](roadmap.md)跟踪。

### 本轮验收（2026-11-11）

最终代码经独立 Reviewer 审查后重新验证，Unity 6000.3.23f1 / URP 17.3.0 / SBP 2.6.2，Windows Editor D3D11：

| 检查 | 实际结果 |
| --- | --- |
| 完整 EditMode / PlayMode（Domain Reload on） | 110 / 55 项通过 |
| 新增收集测试，Domain Reload on / off | 各 6 项通过，无跳过 |
| Forward / Forward+ 实际渲染 | 红→绿关键字像素与 Lit / Unlit / Shader Graph 像素断言通过 |
| 自动集合经 Builtin / SBP 构建 | 从真实 Bundle 加载并 WarmUp 成功，Bundle 已卸载 |
| 最终生成结果（两个重载设置） | 静态 23 条、原生录制 21 条、拒绝失效录制 1 条、重复 8 条，合并 35 条；手动补充为 0 |
| 完整进程日志 | 无 JobTempAlloc / TLS Allocator ALLOC_TEMP 警告 |
| 隔离复现脚本 | 全新副本双重载流程通过；末次路径安全修正后另行重跑上述完整回归与双重载收集测试 |

拒绝项为 Unity 原生记录的 `Hidden/Lit/ProbeGraph`、ShadowCaster、`_CASTING_PUNCTUAL_LIGHT_SHADOW _EMISSION` 组合；标准 SVC 校验判定不存在，因此没有宣称它获得预热覆盖。录制数量受实际运行的渲染路径和 Editor 状态影响，不要求每次都得到同样条数。

证据：[摘要](evidence/assets-shader-auto-collection/summary.json)、[源码指纹](evidence/assets-shader-auto-collection/sources.json)、[XML／脱敏日志／生成报告／构建分析／截图归档](evidence/assets-shader-auto-collection/evidence.zip)、[归档 SHA-256](evidence/assets-shader-auto-collection/files.json)。本地工作记录位于 `TestResults/shader-auto-20261111`，脚本首次复现位于 `TestResults/shader-collection-final-20261111`。

本轮没有重跑 Player／IL2CPP 矩阵，也没有验证 Player 端采集或通过鼠标操作 Inspector。截图与像素检查来自实际 Editor 渲染，构建后验证的是集合加载和预热；不将其描述为新一轮 Player 全变体渲染验收。保留原有配置和 StreamingAssets，不部署测试产物。
