# AssetsDemo 第五轮工程稳定性与原生内存专项

2026-12-17 至 18 日，Apple M4 Pro，macOS 26.7.3，Unity 6000.3.23f1，URP 17.3.0，SBP 2.6.2。macOS ARM64 IL2CPP 非开发构建，Metal 并行 PSO。对照[第四轮资源回收专项](assets-metal-reclamation.md)和[本轮机器记录](evidence/assets-shader-auto-collection/2026-12-17-stability-05.json)。

## 从旧包复现

用第四轮的严格匹配专项 Player 原样加载第四轮归档。一次正常循环含仅加载、预热后立即关闭、取消、64 个消费者、持有后关闭和 Core 重启。原包均返回 0，预热数量与输入一致，严格匹配却全部失败。下表计数是 `Shader …: variant … not found` 日志行数，同一变体可涉及多个阶段和多次预热。

| 旧输入和构建条件 | 域重载开，40 变体 | 域重载关，35 变体 |
| --- | ---: | ---: |
| 旧 Builtin | 80 | 50 |
| 旧 SBP | 80 | 50 |
| 旧集合重新打 SBP，质量档含 Forward 和 Forward+ | 50 | 30 |
| 再加关闭阴影的对照管线，允许复用缓存 | 50 | 未测 |
| 保持上一行配置，关闭本次 SBP 缓存 | 40 | 未测 |

录制时切换渲染器只覆盖了绘制时的环境。构建时，示例的六个质量档原来只登记了 Forward。检查本机包源码 `ShaderBuildPreprocessor.cs` 的质量档收集和 `ShaderScriptableStripper.cs` 的反射探针旋转处理，结合复打包发现三件事。

1. 质量档增加 Forward+ 能恢复灯光循环组合。静态扫描的 Lit 空关键字、ProbeGraph 空关键字及单独的 `_EMISSION` 仍不满足目标管线条件。
2. 域重载开启的一次冷录制还包含缺少旋转或阴影词的阶段组合。标准 SVC 构造校验并不验证目标平台实际编译了这些组合。
3. 添加关闭阴影的对照管线后，SBP 复用了前一份 Bundle，SHA-256 相同。关闭本次缓存后产物和缺失数均改变，仅改质量档仍无法解决所有缺失。

## 合并和构建改动

[合并器](../packages/com.ainative.unitycore.assets/Editor/AssetShaderAutoCollection.cs)支持可选的[目标管线关键字](assets-shader-auto-collection.md#指定目标管线关键字)。AssetsDemo 为两种 Shader 的前向 Pass 各声明两组。候选只能在兼容的组内补词，保留发光等材质状态。报告分别记录静态、实录修订及各自的来源。未配置的组合沿用原路径。显式需求不兼容、原始或补齐后触发排除均拒绝生成。

[录制测试](../packages/com.ainative.unitycore.assets/Tests/EditMode/AssetShaderRecordingTests.cs)先断言原始集合含运行时绿色、双管线 Lit 和双管线发光 Graph，再验证合并结果。只在同步构建期间切换非活动质量档，在 `finally` 还原。实际域重载模式写入各包的预热记录。[构建器](../packages/com.ainative.unitycore.assets/Editor/AssetBuilder.cs)对声明上下文的组关闭本次 SBP 缓存，并写明原因。独立实录对照也显式关缓存。不清空全局缓存，不修改项目默认质量档，不关闭 URP 裁剪或严格变体匹配。

原实现先在 Lit 空词、目标补齐、补齐后的排除检查、显式需求冲突和默认 SBP 缓存上出现预期失败。脚本反例还覆盖了缺失持有者测试、后端缺失、数量不一致、误用实录、不同录制路径混用和域重载标记错误。复查中发现只看目录名会把同一组产物计入两种重载模式，故增加实测标记核验。

## 原生对象定位

复用第四轮两套诊断 Player，先对通过严格匹配的 21 变体实录做对照，再测试本轮一次 34 变体合并。本节的合并包来自独立录制。新建进程时仅给该进程设置 `MallocStackLogging=1`。每组先加载并释放一次、预热并关闭一次。各检查点读取进程中尚存的对象。所有检查点的 ShaderVariantCollection 数均为 0，Shader 为 31 个。

| 输入与各段次数 | 预备结束 | 第一段后 | 重载预热后 | 第三段后 | 诊断清扫后 |
| --- | ---: | ---: | ---: | ---: | ---: |
| 实录，60 次，仅加载对照 | 128 | 128 | 7,808 | 7,808 | 7,808 |
| 实录，25 次，持有对照 | 128 | 256 | 3,456 | 3,584 | 3,584 |
| 合并，60 次，仅加载对照 | 176 | 176 | 10,736 | 10,736 | 10,736 |
| 合并，25 次，持有对照 | 176 | 352 | 4,752 | 4,928 | 4,928 |

表中仅计 `malloc_history` 的 `NSMutableArray` 分配树下经过 `AGXG16XFamilyDevice newRenderPipelineStateWithDescriptor:error:` 的存活实例。第一和第三段分别执行仅加载释放，或持有一个批次再让消费者逐次预热并关闭、核对同一集合，最后关闭持有者。中段每次都重新加载并预热。清扫包括等待托管终结、一次 `UnloadUnusedAssets` 和下一帧。合并持有组第一次的末次取栈遇进程退出，废弃该次数组序列，表中使用只取数组栈的整组重跑。

### 分配栈和持有位置

用 `leaks --autoreleasePools --noContent --nostacks` 单独重复两组 25 次对照。按线程统计标有 `**` 的唯一地址，该标记表示工具只在自动释放池中找到持有关系。下表只取 `Job.Worker` 线程，未使用该命令的退出码判定无泄漏。

| 工作线程自动释放池中的对象 | 预备结束 | 第一段后 | 重载预热后 | 第三段后 | 清扫后 |
| --- | ---: | ---: | ---: | ---: | ---: |
| 仅加载对照，NSMutableArray | 176 | 176 | 4,575 | 4,575 | 4,575 |
| 仅加载对照，NSTaggedPointerStringCStringContainer | 197 | 202 | 5,163 | 5,168 | 5,168 |
| 持有对照，NSMutableArray | 176 | 352 | 4,750 | 4,926 | 4,926 |
| 持有对照，NSTaggedPointerStringCStringContainer | 194 | 395 | 5,369 | 5,569 | 5,569 |

在最终检查点从两类对象各抽取一个地址，用 `malloc_history <pid> -fullStacks <address>` 查询同一进程。使用与 UnityPlayer.dylib 的 ARM64 UUID 一致的 dSYM 和 `atos` 还原栈。仅加载对照的两个样本均在 `Job.Worker 2`。

- 数组从 `CreateGraphicsPSOJobFunc` 进入 `CreateRenderPipeline`，再进入 AGX 的管线状态创建。对应 `GpuProgramsMetal.mm` 第 1334、1273 行。持有对照的数组样本也经过此路径。
- 字符串样本从 `GetShaderGenerateFunctionConstants` 经 `CreateFunctionAndCache`、`LoadBinary` 到 Metal 的 `_MTLLibrary newFunctionWithName:constantValues:functionCache:specializedName:error:`。持有对照的另一个字符串样本经过 `CreateMTLLibraryFromSource`，同一种对象可能有多个来源。

两种探针的统计范围不同。分配栈回答对象从哪里产生，池报告描述采样时的引用。结果支持反复卸载再预热会持续增加工作线程自动释放池中的对象。尚未确定这些池的排空时机、所有分配的最终归属或其他设备上的表现，不能据此断定驱动永久泄漏。

## 生产预热复用

保留现有 `WarmupShadersAsync`、批次和作用域契约，保留并行 Metal 的 1 秒保护窗口。功能开启时预热一次，使用期间保留批次，功能结束后等待 `CloseAsync`。确有独立生命周期的消费者可以各取一个批次，最后一个使用者退出前集合保持有效。[示例](../examples/unity/AssetsDemo/Assets/ShaderVariantDemo.cs)已有作用域持有方式。[新增用例](../scripts/unity/ShaderLifetimeTests.cs)核对三次独立消费者获取、逐次关闭、引用身份和最后的销毁。

合并包对照中，首次预热并持有批次，再发出 25 次请求，合计新增 176 个数组。逐次卸载后重新预热 25 次则新增 4,400 个。持有会占用集合、Bundle 和依赖。重复调用仍执行 Unity 预热并可能推迟释放期限。不要把句柄带过 Core 重启，不引入跨局全局缓存，不以 `isWarmedUp` 推断后台 PSO 作业完成。生产路径不加入强制 GC、全局扫描或工作线程原生池操作。

## 第四轮基线回归

- 在包含未提交工作区源码的独立快照检查架构、锁定依赖、原生桥、.NET 构建和测试。构建 0 警告、0 错误。六个程序集 898 项均通过，按程序集和用例名与第四轮核对，路由测试中每次随机生成的标识按上轮方法归一。脚本从 83 项增至 85 项，旧项均保留。
- AssetsDemo 的 Builtin 完整回归两种域重载各通过 117 项 EditMode 和 71 项 PlayMode。第四轮各 114 和 71 项。另跑的 Shader 专项在两种域重载各通过 9 项收集，两后端各通过 9 项生命周期，合计 18 和 36 次，第四轮为 12 和 32 次。收集用例与完整回归有重叠。逐项核对 XML，未跳过。保留既有 `DemoControlsLifecycle.cs:15` 的 CS4014 警告。
- 普通和专项 Player 均核对 ARM64、部署清单、10 个 Bundle、IL2CPP 元数据和本地临时签名。专项版通过两处故障注入、场景销毁取消、关闭中退出 3 次及重启后 URP 渲染。另在首个立即关闭后强制终止 3 个自建进程，3 次重启均通过部署内容的渲染与清理。被杀进程无法证明应用内清理。
- 普通版启动后初始化 Metal，传入专项参数未生成验收文件。首次因 Mac 锁屏结束了测试进程。解锁后用同一构建和参数重试，确认画面中有两个方块，点击 **Run cleanup checks**。窗口和日志均显示资源共享、对象池、场景、脚本类型、重启与清理通过，正常退出且无验收文件。

| 域重载 | 扫描 / 录制 / 录制拒绝 | 静态补齐 / 实录补齐 | 合并唯一数 | Builtin 严格缺失行 | SBP 严格缺失行 |
| --- | ---: | ---: | ---: | ---: | ---: |
| 开 | 23 / 26 / 0 | 8 / 4 | 35 | 0 | 0 |
| 关 | 23 / 21 / 1 | 8 / 0 | 34 | 0 | 0 |

域重载关时，Graph 的 ShadowCaster 录制组合 `_CASTING_PUNCTUAL_LIGHT_SHADOW _EMISSION` 未通过标准 SVC 校验，已记入报告，不计入覆盖。另用原始实录重打 SBP，21 个变体通过一轮严格匹配。合并包和实录对照不改变示例默认部署。

用显式禁用缓存的夹具和由构建器自动禁用缓存的最终版本各生成了一组。两次独立录制在对应模式的原始与合并 SVC 字节分别相同。分别核对四包严格匹配，并在两个 SBP 域重载开包上执行批处理对照。以下采用最终包。两组进程有并行时段，只比较功能与回收，不以批处理帧间隔评估正常渲染性能。

| 最终合并包，35 变体 | 进程用时 | 清扫前后集合 | 强退期间新增 Shader / 清扫后剩余 | 清扫前后 Unity 分配 |
| --- | ---: | ---: | ---: | ---: |
| 正常 36 轮 | 188.22 秒 | 0 → 0 | 无强退 | 62.33 → 62.18 MiB |
| 混合 120 轮，追加 64 次强退 | 618.80 秒 | 184 → 0 | 2,760 / 0 | 488.29 → 62.60 MiB |

混合组最后的诊断清扫耗时 84.56 毫秒。第四轮严格匹配通过的 21 变体实录对照在混合组也是 184 个集合、2,760 个新增 Shader 清到零，Unity 分配从 480.11 降至 62.71 MiB。强退路径的依赖不是当场回收，诊断清扫未加入运行时。
## 通过严格匹配后的两小时长测

选择域重载开启、由最终 SBP 缓存策略构建的 35 变体包。它包含本轮需要补齐的录制阶段组合。沿用四包检查和混合组的专项 Player，核对可执行文件、GameAssembly 和目录清单哈希。以窗口模式运行 1,440 轮正常循环，不混入强退。

| 指标 | 第四轮历史旧合并包 | 第五轮目标管线合并包 |
| --- | ---: | ---: |
| 完成轮数 | 1,440 | 1,440 |
| 实测循环时长 | 7,700.69 秒 | 7,550.59 秒 |
| 严格匹配缺失日志行 | 72,000 | 0 |
| 预热后立即关闭中位数 | 1,004.18 ms | 1,003.90 ms |
| 最短观测保护时间 | 1,000.26 ms | 1,000.25 ms |
| 末次清扫前后集合 | 0 → 0 | 0 → 0 |
| 进程 RSS 峰值 | 331.19 MiB | 452.97 MiB |

两轮合并包变体数相同，实际内容及裁剪配置不同。第四轮存在大量缺失日志，不能按峰值差异归因。第五轮进程于 12 月 17 日 20 时 58 分启动，12 月 18 日 12 时 18 分结束，均为 UTC+8。期间系统睡眠并唤醒。**同一进程累计有效循环 2 小时 5 分 51 秒，达到两小时负载，未验证连续两小时不休眠。** 按首个采样到第 1,440 轮重启的计时器差值计算，排除进程启动和末次诊断。未把跨夜的墙钟时间计入。

全部 8,640 次操作按序完成，操作后采样的集合数均为 0，进程返回 0。未出现缺失变体、Metal 崩溃或脚本检测到的原生泄漏日志。清扫前后 Unity 分配为 83.30 和 83.21 MiB。立即关闭 p95 为 1,009.71 ms，帧间隔 p99 为 15.17 ms，最大间隔 2,348.89 ms。外部采样和系统唤醒均可能扰动时间，这不是帧率达标证明。

| 进程有效时间 | 物理占用 MiB | MALLOC_SMALL 常驻 MiB | NSMutableArray | NSTaggedPointerStringCStringContainer |
| ---: | ---: | ---: | ---: | ---: |
| 30 秒 | 385.47 | 40.0 | 5,665 | 5,641 |
| 1,804 秒 | 423.67 | 73.7 | 309,705 | 345,289 |
| 3,609 秒 | 455.60 | 108.2 | 619,308 | 691,003 |
| 5,404 秒 | 490.83 | 142.3 | 927,670 | 1,035,549 |
| 7,088 秒 | 523.86 | 174.5 | 1,217,308 | 1,359,137 |

用 `proc_pid_rusage` 按进程身份取得 754 个样本，另采 `heap -s --showSizes --noContent` 与 `vmmap -summary`。表中是进程全部同类对象，区别于带栈诊断的特定分支。五次 `IOAccelerator (graphics)` 常驻均为 50.8 MiB。物理占用从首次快照到最后一次快照增长 138.39 MiB，未见平台期。进程指标不能直接换算为显存或归因给某一个类。

## 复验方法与结论

从仓库根目录使用新的输出路径。先完成两后端和两种重载的生成，再检查严格匹配并进行混合压力，最后选同一份 SBP 内容长测。

```sh
python3 scripts/verify_shader_collection.py TestResults/native-collection
python3 scripts/verify_unity_assets.py --backend builtin TestResults/native-assets
python3 scripts/verify_assets_metal.py TestResults/native-mixed --merged TestResults/native-collection --batch
python3 scripts/verify_assets_metal.py TestResults/native-long --merged TestResults/native-collection --rounds 1440 --burst 0
```

每次独立调用 Metal 脚本都会重新构建 Player。本轮在完成 `--merged` 检查后，还用同一已构建 Player 对由构建器自动禁用缓存后生成的四包调用 `check_merged`，再复用该 Player 调用 `player_cases` 做混合与长测。以 `loopMs >= 7200000`、完整序列、实际变体数、无缺失日志和正常退出共同验收。脚本按轮数执行，复跑时仍要检查实测时长。受控取栈另使用第四轮诊断 Player，不属于上述标准命令。原始证据在本机 `TestResults/stability-05-dc46c19-20261217-2015/`。目录名采用启动日期。

**本机 Shader 合并和生命周期回归通过，正式发布暂缓。** 频繁卸载再预热仍有可观测的原生内存增长。建议在另一台 Apple GPU 和候选 Unity 补丁版本上，用相同包对比作用域持有与逐次重载的长时曲线，重点观察工作线程的自动释放池何时排空。补充不中断长测后再评估内存预算。本轮未覆盖 Windows、移动设备、发行签名或公证。
