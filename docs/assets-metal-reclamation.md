# AssetsDemo 第四轮工程稳定性与资源回收专项

2026-12-17，Apple M4 Pro，macOS 26.7.3，Unity 6000.3.23f1，ARM64 IL2CPP，Metal 并行 PSO，URP 17.3.0，SBP 2.6.2。对照[第三轮预验收](assets-metal-player.md)与[本轮机器记录](evidence/assets-shader-auto-collection/2026-12-17-stability-04.json)。

**正常重启使用 `Core.RestartAsync`，切场景前等待本轮作用域关闭。** 只有无法继续推进的退出路径才用强制收尾。保留生产中 1 秒的保护窗口和现有公共 API。强退会立即解除登记并卸下 Bundle，脱离 Bundle 的集合和 Shader 仍可能占用内存。本机已复现测试时序问题。合并集合在严格匹配下仍有缺失变体，反复卸载再预热还会增加原生对象数，正式发布暂缓。

## 复现和定位

在隔离工程使用第三轮实际失败的 SBP 产物，域重载开启，40 个变体。原 7 项复跑通过。并行冷导入时，按原步骤重复 48 次，保持预热后等待 1.2 秒并仅扫描一次。第 9、40、45 次扫描卸载 0 个资源且原集合实例仍在，紧随其后的扫描均卸载 34 个，通常每次为 17 个。这里的 17 是 Unity 日志中的全部卸载对象数。

为分离异步加载与预热，在隔离副本做了两组实验。用带 5.5 秒自释放上限的临时终结器控制队列，确认进入后才发起加载，结束时总是放行。记录第一次扫描的结果后才清理现场。生产包和常规回归都不注入这个阻塞器。

| 首次扫描时的路径 | 终结队列仍受阻，残留次数 | 放行并等队列清空，残留次数 |
| --- | ---: | ---: |
| 原模块预热、关闭中强退 | 3 / 3 | 0 / 3 |
| 直接同步加载集合，无预热 | 0 / 3 | 0 / 3 |
| 直接异步加载集合，无预热 | 3 / 3 | 0 / 3 |

直接对照都同步打开同一个 Bundle，取到集合后调用 [`Unload(false)`](https://docs.unity3d.com/6000.3/Documentation/ScriptReference/AssetBundle.Unload.html)。第一版直接对照遗漏了测试模块初始化，清理阶段空引用，已保留失败记录。修正初始化后完整跑完 12 次。只有异步取资源时，阻塞终结队列才稳定留下集合。Unity 6000.3 的 [AssetBundleRequest](https://github.com/Unity-Technologies/UnityCsReference/blob/6000.3/Modules/AssetBundle/Managed/AssetBundleRequest.bindings.cs) 通过 [ResourceRequest](https://github.com/Unity-Technologies/UnityCsReference/blob/6000.3/Runtime/Export/Resources/Resources.bindings.cs) 继承 [AsyncOperation](https://github.com/Unity-Technologies/UnityCsReference/blob/6000.3/Runtime/Export/Scripting/AsyncOperation.cs)，其终结器调用 `InternalDestroy`。本轮复现了扫描早于异步请求终结的竞态。第三轮现场没有终结队列记录，无法追溯确认当次原因。

[隔离测试](../scripts/unity/ShaderLifetimeTests.cs)在 `GC.Collect()` 后在线程池等待 [GC.WaitForPendingFinalizers](https://learn.microsoft.com/en-us/dotnet/api/system.gc.waitforpendingfinalizers)，主线程继续推进，5 秒未完成即判测试失败。该超时限制等待结果的时间，不能中止正在执行的终结器。只加此等待的对照为 0 / 48 次残留。补上依赖断言后另做 48 次，每次都验证集合与 15 个新 Shader 实例，残留 0 次。两组都保留原等待和单次 [Resources.UnloadUnusedAssets](https://docs.unity3d.com/6000.3/Documentation/ScriptReference/Resources.UnloadUnusedAssets.html)。不把终结等待或全局扫描加入生产模块。

## 回收边界

故意保留 `AI Native/Keyword Probe` 时，旧测试只查集合，仍报告通过。新测试先排除加载前已有的实例，取集合的实际 Shader 依赖 ID，确认强退返回时依赖仍在，扫描后按 ID 检查消失。相同反例现在如期失败。新增的 `RestartDuringClose` 验证真实 Core 在关闭任务等待时重启，要求旧代句柄失效、关闭完成、集合与依赖消失，无需测试清扫。

| Editor 路径 | 集合数 | Shader 数 |
| --- | ---: | ---: |
| 初始和正常关闭 8 次后 | 2 | 136 |
| 模拟连续强退 8 次后 | 10 | 256 |
| 仅对已脱离 Bundle 的 8 个集合做定向卸载后 | 2 | 256 |
| 诊断性全局扫描后 | 2 | 136 |

强退后 Shader 对象的合计估算从 17,295,924 增至 32,574,572 字节。单独销毁集合仍留下 120 个依赖实例，不能据此认定已回收。三个真实 Core 路径各重复 3 次，正常重启以及等关闭完成再退役均未留下本轮实例，关闭中直接退役每次留下 1 个集合和 15 个 Shader，三种路径均无残余 Bundle 和所有者登记。每次退役后借助测试入口重置会话，业务代码不得据此在退役的会话上启动新一局。

[专项 Player](../scripts/unity/AssetsMetalStress.cs)没有 Editor 依赖查询。它在只加载目标集合的独立场景，对每次强退前的加载区间取 Shader 实例 ID 差集，核对强退当场没有提前销毁，最终扫描后再核对这些 ID 都已消失。记录的是加载区间内新增的实例，不能用作通用的依赖归属分析。混合组缺少记录、零样本、重复记录和残留均导致失败。独立审查后将采样提前至强退之前，并让混合循环计时包含末轮强退，排除末尾追加的突发。

## 严格匹配复查

第三轮 35 变体包在严格匹配的 Player 中每轮报告 50 行 `Shader …: variant … not found.`。旧脚本看到预热计数齐全和退出码为零便放行。回查第三轮原日志，同样有这些记录。保留第三轮原始数据，本轮撤回从这组数据推断预热内容完整的结论。下文的行数包括多次预热、顶点与片元阶段，不能当作不同变体数。

| 隔离对照，同一严格匹配 Player | Builtin 每轮缺失行 | SBP 每轮缺失行 |
| --- | ---: | ---: |
| 原配置合并 35 变体，域重载关 | 50 | 50 |
| 原配置合并 40 变体，域重载开 | 80 | 80 |
| 质量档包含 Forward、Forward+ 和关闭附加灯光与阴影的 Forward，合并 35 变体 | 25 | 25 |
| 同一多档配置，仅本次实际录到的 21 个变体 | 0 | 0 |

[录制夹具](../packages/com.ainative.unitycore.assets/Tests/EditMode/AssetShaderRecordingTests.cs)分别渲染两种管线，随后还原设置。原有 6 个质量档只登记 Forward。加入其他质量档后，缺失的 `_CLUSTER_LIGHT_LOOP` 消失，仍有 Lit 和 ProbeGraph 的空关键字及 `_EMISSION` 组合缺失。[合并器](../packages/com.ainative.unitycore.assets/Editor/AssetShaderAutoCollection.cs)还会根据材质产生静态候选。当前 URP 17.3.0 的 `ShaderScriptableStripper.StripUnusedFeatures_ReflectionProbeRotation` 会按全局开关剔除反向组合。实录的相关 Forward Pass 带有 `REFLECTION_PROBE_ROTATION`，这些静态候选没有。仅增加质量档不能保证合并内容可用于该 Player。

在独立副本中关闭 URP 未使用变体裁剪后，Lit 的 ForwardLit 片元阶段保留数从 8 增至 221,184。该对照主动终止，未完成构建。未改变交付配置、例外表或生产裁剪器。

[新日志检查](../scripts/verify_assets_metal.py)会在退出、冒烟及压力验证中拒绝缺失记录。用旧目录复验，在 `quit-0` 即失败。现有 35 和 40 变体合并产物仍不满足严格匹配。新增 `--recording` 用于单独验证实录。两个 Player 构建完成后，[隔离构建入口](../scripts/unity/AssetsMetalRecording.cs)验证运行时绿色关键字以及 Lit、Graph 的 Forward 和 Forward+ 代表组合，临时为一个非当前质量档登记 Forward+ 并通过 SBP 打包。随后恢复质量设置，检查每组 Player 的变体数与导入时一致。误传仅含两个变体的部署集合时，修正前构建成功，修正后明确失败。对照路径不会替换 `--recorded` 指定的内容，也不能证明合并器已经解决候选与裁剪冲突。

## Player 对照

普通版和专项版均在全新隔离工程打包，部署内容和 IL2CPP 元数据经过核对，每包 10 个 Bundle。按最终构建路径打开普通版，传入专项参数仍显示两个方块，点击 **Run cleanup checks** 显示 PASS，未生成验收结果文件。两包均通过本地临时签名检查，未做发行签名或公证。专项版在两个故障注入点均按预期失败，场景销毁取消、3 次关闭未完成时退出、重启后的 URP 渲染和清理检查通过。另对本轮新建的 3 个测试子进程在首轮预热关闭后、取消检查结束前发送 `SIGKILL`，三次重新启动均通过渲染和清理。进程被终止时无法验证应用内清理。

正常循环每轮包括仅加载、预热后立即关闭、预热中取消、64 个共享消费者、持有后关闭和 Core 重启。混合组在每一轮额外模拟一次模块强退，120 轮后再连续强退 64 次。每组只在末尾做一次诊断清扫。

### 通过严格匹配的负载

复用同一测试代码，在严格匹配下重跑完整批处理。默认内容使用原包，实录包由最终 `--recording` 入口为双管线构建。两者均无变体缺失行。冒烟使用内置部署，退出和压力循环使用各自指定的目录。

| 输入 | 负载 | 时长 | 清扫前 → 后集合 | 新增 Shader → 剩余 | Unity 分配量，清扫前 → 后 |
| --- | --- | ---: | ---: | ---: | ---: |
| 默认 2 变体 | 36 轮正常 | 189.98 秒 | 0 → 0 | 未模拟强退 | 62.29 → 62.14 MiB |
| 默认 2 变体 | 120 轮混合加 64 次 | 648.56 秒 | 184 → 0 | 184 → 0 | 72.14 → 62.32 MiB |
| 实录 21 变体 | 36 轮正常 | 187.96 秒 | 0 → 0 | 未模拟强退 | 62.32 → 62.17 MiB |
| 实录 21 变体 | 120 轮混合加 64 次 | 618.35 秒 | 184 → 0 | 2,760 → 0 | 480.11 → 62.71 MiB |

默认与实录混合组的末次诊断分别耗时 7.51 和 80.55 毫秒。两种集合的管线配置、Shader 依赖和编译结果不同，不能按变体数推算内存。本机未复现第二轮的 Metal 原生崩溃。

### 旧合并包的资源诊断

下面四组存在缺失变体，**严格匹配均失败**，仅用于对照回收路径。

| 批处理负载 | 进程用时 | 集合数，清扫前 → 后 | Unity 分配量，清扫前 → 后 |
| --- | ---: | ---: | ---: |
| 第三轮历史混合组 | 744.14 秒 | 184 → 0 | 382.27 → 76.97 MiB |
| 本轮重跑第三轮包，混合组 | 753.51 秒 | 184 → 0 | 380.66 → 60.80 MiB |
| 审查后的正常组，36 轮 | 188.11 秒 | 0 → 0 | 62.34 → 62.19 MiB |
| 审查后的混合组 | 618.97 秒 | 184 → 0 | 382.27 → 62.58 MiB |

审查后的混合组追踪到 2,760 个新增 Shader 实例，清扫后残留 0 个。末次诊断耗时 80.77 毫秒，包含 GC、等待终结、扫描和下一帧。默认部署的 2 变体集合另做窗口对照，3 轮混合加 4 次连续强退，清扫前 7 个集合，7 个新增 Shader，清扫后均为 0。不同组与并行构建的重叠时间不同，不能将进程总用时差异归因于探针优化。Unity 分配量来自 `Profiler.GetTotalAllocatedMemoryLong`，包含测试本身的分配。

## 窗口长测

| 内容和进程 | 轮数 | 进程用时 | 立即关闭中位数 | 最短观测窗口 | 清扫前集合数 | 严格匹配 |
| --- | ---: | ---: | ---: | ---: | ---: | --- |
| 第三轮专项包，原合并 35 变体 | 1,440 | 7,706.82 秒 | 1,004.18 ms | 1,000.26 ms | 0 | 失败 |
| 第四轮专项包，默认 2 变体 | 360 | 1,941.85 秒 | 1,007.83 ms | 1,000.12 ms | 0 | 通过 |
| 第四轮专项包，三质量档隔离实录 21 变体 | 300 | 1,601.47 秒 | 1,005.59 ms | 1,000.39 ms | 0 | 通过 |

长测均为正常循环，未插入模拟强退。首行沿用已核对摘要的第三轮二进制与内容，1,440 轮每轮六个操作，共 8,640 个采样点均无集合残留。主体循环 7,700.69 秒，期间有 72,000 行缺失变体日志。重启时 Unity 分配量在 82.75 至 84.21 MiB 之间。持有约 1.05 秒后关闭的中位数为 0.60 毫秒，64 路共享关闭为 1,004.68 毫秒，重启为 1,005.61 毫秒。未取得通过严格匹配的两小时证据。

最短窗口取预热后的动作与关闭耗时之和，不计载入时间。窗口正常长测的 Update 间隔 P95 分别为 9.24、9.04、9.17 毫秒，最大值分别为 2,833、1,154、3,469 毫秒。期间有构建、其他 Player、进程内存与堆检查，最大值包含外部干扰，不宜用于承诺帧率。另用第四轮专项包运行 `--burst 0` 对应的正常组 60 轮，确认突破原 36 轮上限，旧合并内容仍按严格匹配失败处理。

## macOS 进程内存

只看 Unity 分配量或登记数量，会漏掉进程内的原生对象。长测中途发现 RSS 在构建负载结束后逐步回升，随后用 macOS `vmmap -summary`、`proc_pid_rusage` 和 `heap -s --noContent --showSizes` 采样测试子进程。采样会干扰帧间隔，进程级指标不能换算为独立显存。另做 60 轮诊断，将 35 变体组的调用栈输出缩短后仍观察到常驻内存上升，该组保留原有 3,000 行变体缺失记录，不计入验收。

原合并包长测最后约 41.5 分钟的 250 次采样中，进程物理占用从 474.58 增至 516.13 MiB。进程运行约第 97 至 116 分钟之间，`MALLOC_SMALL` 常驻量从 93.3 增至 112.0 MiB，`IOAccelerator (graphics)` 常驻量两次均为 51.3 MiB。原生对象增长也出现在严格匹配通过的两组，无法仅用缺失变体日志解释。

为直接区分加载和预热，在隔离副本另建了诊断 Player。每组在同一进程中先加载释放一次、预热关闭一次，再按表中次序执行。每阶段记录全部集合、Shader 实例数和进程对象数，结束时使用与专项一致的单次诊断清扫。下表是每个检查点的 `NSMutableArray` 实例数。

| 场景 | 预备结束 | 第一段后 | 第二段后 | 第三段后 | 清扫后 |
| --- | ---: | ---: | ---: | ---: | ---: |
| 实录 21 变体，每段 120 次 | 664 | 666 | 16,032 | 16,030 | 16,028 |
| 默认 2 变体，每段 120 次 | 546 | 546 | 1,506 | 1,508 | 1,506 |
| 实录 21 变体，持有批次对照，每段 60 次 | 664 | 794 | 8,478 | 8,604 | 8,606 |

前两组第一、三段仅加载后释放，第二段每次重新加载、预热、等待关闭。最后一组第一、三段在各自段内持有一个预热批次，再对同一地址预热、关闭并检查实例一致，最后释放持有者。第二段仍每次重新加载。所有检查点的集合数都为 0。实录 21 变体组第二段还观察到 `NSTaggedPointerStringCStringContainer` 从 165 增至 18,639，`@autoreleasepool content` 从 12 增至 88。单次扫描后分别为 18,646 和 88。

**生产建议**是在功能打开时预热一次，在整个使用期间由同一作用域持有，退出时等待 `CloseAsync`。持有会占用资源，作用域结束后应及时释放。不要为了跨局复用而保留旧代句柄。观察到的增长集中在重新加载并预热阶段，测试尚未给出原生对象的分配栈、所有者或最终释放时点。不能凭对象名认定是 Metal 驱动泄漏，也不能靠缩短保护窗口、强制 GC 或手工清空原生池解决。后续需要对这些对象做带分配栈的真机跟踪，并在第二台 Metal 设备复核。

## 回归与复验

- 本轮快照通过架构检查、锁定还原和原生桥构建，37 个 .NET 项目零警告零错误，898 项全部通过。按程序集、名称和次数对照第三轮，只归一化路由用例中的随机 ID。Python 77 → 83 项，保留全部旧用例。
- AssetsDemo 使用 Builtin，两种域重载分别通过 EditMode 114 项、PlayMode 71 项。与第三轮逐名核对。原有 `DemoControlsLifecycle.cs` 的 CS4014 仍在。
- 两种域重载各通过 6 项收集测试。Builtin 和 SBP 的生命周期测试每组从 7 项增到 8 项，共 32 项。四组均包含 `RestartDuringClose`，旧 7 项全部保留，缺一、跳过或重复即失败。
- 本机原始记录位于 `TestResults/stability-04-dc46c19-20261217-1702/`，保存测试 XML、日志、隔离诊断源码、Player 与 RSS 序列。机器记录保留结果和摘要，不含本机许可证和绝对路径。

从仓库根目录运行，选择未使用的新输出目录。先录制，再分别验证部署内容和实录。重新录制的变体数量和文件哈希可能变化。

```sh
python3 scripts/verify_shader_collection.py TestResults/reclaim-collection
python3 scripts/verify_assets_metal.py TestResults/reclaim-deployed --batch
python3 scripts/verify_assets_metal.py TestResults/reclaim-mixed --batch \
  --recording TestResults/reclaim-collection/artifacts-Off/Recorded.shadervariants
python3 scripts/verify_assets_metal.py TestResults/reclaim-normal --rounds 1440 --burst 0 \
  --recording TestResults/reclaim-collection/artifacts-Off/Recorded.shadervariants
```

[验收脚本](../scripts/verify_assets_metal.py)默认执行至多 36 轮正常组和 120 轮混合组，末尾另加 64 次强退。`--burst 0` 只选取指定轮数的正常压力组，保留此前的故障、退出及渲染验证。混合组需要加载时确实新增 Shader 实例的内容。每个报告记录首轮、每 120 轮及末轮的重启采样。`loopMs` 从开始采样至最后一轮最后一个操作，不含启动、连续强退和清扫。使用实测时长判断是否达到多小时目标。

[第五轮原生内存专项](assets-metal-native.md)更新了生成和构建策略。以下复现需要本轮历史产物，当前源码生成的集合已经改变。要复现原合并包的问题，请将上面的 `--recording` 及文件参数替换为 `--recorded TestResults/reclaim-collection/artifacts-Off/ScriptableBuildPipeline-*`。该目录在本机严格匹配下预期被拦截。

**发布结论仍为暂缓。** 需要解决合并候选与目标裁剪冲突，并定位多次预热后的原生对象增长。本机只有一台 Metal 设备，未验证其他 Apple GPU、Windows、低内存真机或休眠恢复。现有结果不证明后台 PSO 已全部完成，也不足以缩短 1 秒保护窗口。
