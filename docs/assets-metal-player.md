# AssetsDemo 第三轮工程稳定性与 macOS Player 预验收

2026-12-17，Apple M4 Pro、macOS 26.7.3、Unity 6000.3.23f1、Xcode 27.2、Unity CLI 1.3.0。使用 ARM64 IL2CPP、Metal、URP 17.3.0 Forward、SBP 2.6.2，普通和专项均关闭 Development Build。对照[第二轮基线](assets-shader-auto-collection.md#第二轮工程稳定性复验)及[本轮机器记录](evidence/assets-shader-auto-collection/2026-12-17-stability-03.json)。

**本机 Player 功能预验收通过，正式发布暂缓。** 保留[生产释放策略](assets-enhancement-urp.md#shader-流程)的 1 秒保护窗口。正常切换使用 `Core.RestartAsync` 或等待正常关闭，`Shut` 只承担退出收尾。强退后在同一进程反复初始化有明确的内存成本。该结论只覆盖本机与所测内容，未取得后台 PSO 的完成信号。

后续[第四轮资源回收专项](assets-metal-reclamation.md)记录了异步请求终结时序和 Shader 依赖复验。第四轮复查发现下文 35 变体合并包有缺失日志，相关压力结果仅可用于生命周期诊断，不能据此认定严格变体匹配通过。下文保留第三轮原始结果。

## 复现入口

在有 macOS ARM64 IL2CPP 构建能力和并行 PSO 的 Metal 机器上，从仓库根目录选择新输出目录。

```sh
python3 scripts/verify_assets_metal.py TestResults/assets-metal-new
```

[验收脚本](../scripts/verify_assets_metal.py)创建独立短路径工程，位置见 `workspace.txt`。仅在副本注入[打包入口](../scripts/unity/AssetsMetalBuild.cs)与[压力探针](../scripts/unity/AssetsMetalStress.cs)，复用仓库的 `StandaloneAcceptanceBuild`，结束时还原构建设置。两包使用相同的已部署目录与 10 个 Bundle。核对架构、程序集、IL2CPP 元数据中的开关和类型、部署文件与源文件摘要。自动执行专项包的故障注入、取消、退出、渲染和循环验证。普通包交互另行检查，打开 `Ordinary/AssetsDemo.app`，确认两个方块可见，点击 **Run cleanup checks** 后应显示 PASS。

默认使用部署的 2 变体集合，正常组最多 36 轮，混合组默认 120 轮，每轮强退一次，末尾连续强退 64 次。`--rounds` 和 `--burst` 可调整次数。`--recorded` 可指定同版本 macOS 单集合目录，包含 `catalog.json` 和对应 Bundle。本轮 35 变体输入为第二轮 `collection-regression/artifacts-Off/ScriptableBuildPipeline-*/` 的实际目录。可通过 `scripts/verify_shader_collection.py` 重新录制，实际数量和内容摘要可能变化。`--batch` 对循环使用批处理，窗口性能使用默认窗口模式。

本机证据根目录为 `TestResults/stability-03-dc46c19-20261217-1615/`。普通包和专项包分别保存在 `players/ordinary/AssetsDemo.app` 与 `players/acceptance/AssetsDemo.app`。本机临时签名通过 `codesign --verify --deep --strict`，未签发发行证书或执行公证。专项包含可触发测试和写入结果的参数，不可分发给用户。

## 复现与整改

1. 原有 AssetsDemo 专项入口固定使用 Windows、D3D11 和 `AINATIVE_ACCEPTANCE`。新增独立的 macOS 验收入口，不改变 Windows 流程。实测普通版传入故障、冒烟、变体、强退和压力参数后仍等待真实按钮输入，未生成验收文件。专项版分别在启动后、首次加载后注入失败，两次都只出现指定异常并以 1 退出。场景销毁取消、URP 像素及关键字、池、场景、脚本类型和重启清理均通过。
2. 首个探针在普通加载回调内看到 1 个待完成操作。`AssetRuntime.LoadResourceAsync` 先发布结果，再在 `finally` 中扣减计数。探针记录同帧计数，下一帧核对归零。强退则先等待预载收尾，确保进入预热保留窗口，要求 `Shut` 返回当场关闭任务完成、句柄失效、集合仍存活且登记与 Bundle 已清空。
3. [反例](../scripts/test_verify_assets_metal.py)覆盖慢加载掩盖提前卸载、强退立即销毁、遗漏或重复步骤、回收后残留、普通版开关泄漏及额外异常。独立审查后，窗口检测排除了加载和预热本身。观测端允许 10 毫秒取时偏差，低于 990 毫秒即失败。生产代码仍使用 1000 毫秒，未增加全局清扫或修改公共 API。

## 负载、退出与内存

每轮执行仅加载、预热后立即关闭、两个集合之间取消、64 个共享消费者并发预热及关闭、持有约 1.05 秒再关闭，以及带未关闭预热批次的真实 Core 重启。混合组另在 Core 已关闭时，对独立模块代际调用 `Shut`。所有组只在结尾执行一次测试用的 GC 和 [Resources.UnloadUnusedAssets](https://docs.unity3d.com/6000.3/Documentation/ScriptReference/Resources.UnloadUnusedAssets.html)。该次回收包含等待下一帧。未把模块强退次数计作进程重启次数。

| 35 变体场景 | 进程时间 | 强退次数 | 回收前后集合数 | Unity 分配量，回收前 → 后 |
| --- | ---: | ---: | ---: | ---: |
| 窗口正常 36 轮 | 219.96 秒 | 0 | 0 → 0 | 83.28 → 83.12 MiB |
| 批处理混合 120 轮，末尾追加 64 次 | 744.14 秒 | 184 | 184 → 0 | 382.27 → 76.97 MiB |
| 审查后窗口正常 12 轮 | 72.37 秒 | 0 | 0 → 0 | 82.21 → 82.05 MiB |
| 审查后窗口混合 12 轮，末尾追加 32 次 | 68.13 秒 | 44 | 44 → 0 | 158.84 → 82.34 MiB |

本机未复现第二轮的原生崩溃。长测与 36 轮使用诊断版探针。审查后增加当场强退断言并以 35 变体重新跑窗口组，另用 2 变体跑通独立构建与短循环。测试用例的数量和时间分开记录。三次预热关闭任务挂起时请求应用退出，均在销毁时确认清理完成。另对专用测试子进程做了三次 SIGKILL，均在一轮立即关闭完成后、下一条取消检查输出之前。三次新进程均重新通过渲染和冒烟。SIGKILL 不提供进程内清理证据。

[AssetBundle.Unload(false)](https://docs.unity3d.com/6000.3/Documentation/ScriptReference/AssetBundle.Unload.html) 会解除 Bundle 与已加载对象的关联。长测 120 次强退后仍有 120 个集合，追加 64 次后分配量从 271.04 增到 382.27 MiB。结尾主动回收耗时 153.03 毫秒。强退定位为终止路径，正常重启从未出现相同累积。避免在全局退出回调里插入资源清扫，也避免通过缩短保护时间换取清理速度。

Unity 分配量取 `Profiler.GetTotalAllocatedMemoryLong`，批处理长测进程 RSS 采样峰值为 540.75 MiB。图形驱动内存计数全程为 0，记为不可用。`vmmap` 的 IOAccelerator 图形区与 RSS 仅供辅助排查，不能折算为独立显存。批处理与其他编译、Editor 回归和系统采样有重叠，曾记录 5376 毫秒的 Update 间隔，未将其作为窗口帧率或归因于保护窗口。

## 保护窗口成本

占用机器进行并行构建时，36 轮窗口正常组中位耗时如下。统计单位为毫秒，取消返回时间与所属作用域完成关闭的时间分别计算。

| 检查 | 结果 |
| --- | ---: |
| 仅加载后释放 | 0.35 |
| 预热完成后立即关闭 | 1007.45 |
| 取消返回 / 作用域清理 | 0.10 / 1007.40 |
| 64 个共享消费者同时关闭 | 1007.56 |
| 保持约 1.05 秒再关闭 | 0.40 |
| 带活跃预热批次重启 | 1007.28 |

36 轮的 Update 间隔 P95 为 9.18 毫秒，P99 为 12.81 毫秒，最大 75.12 毫秒。等待时帧循环仍能推进。立即关闭是可见的切换延迟，预热后持续使用的场景通常已消耗该窗口。该探针没有覆盖所有渲染负载，不能推出 GPU 帧预算或最短安全窗口。

构建与 Editor 回归结束后，使用审查后的窗口探针再跑 10 轮，耗时 56.98 秒。立即关闭中位数 1003.08 毫秒，持有后关闭 0.90 毫秒，64 路共享关闭 1005.12 毫秒，取消返回 0.20 毫秒，Core 重启 1007.63 毫秒。6206 次 Update 间隔 P95 为 9.305 毫秒，P99 为 15.57 毫秒，最大 28.47 毫秒。回收前集合数为 0。

## 第二轮基线回归

完整 AssetsDemo 采用 Builtin。两种域重载各 114 项 EditMode、71 项 PlayMode。37 个 .NET 项目构建零警告零错误，898 个用例按程序集与名称核对通过。脚本 69 → 77 项通过，架构检查通过。模板反例按 HEAD 创建工程，直接在未提交工作区运行读到了旧版本。验证改用本轮源码的临时快照，另清理了该副本中已移除的空 Pool 目录。原始失败均保留。工作流只加入 Python 反例，未运行远端 CI。

首次并行验证期间，SBP 开启域重载时 `ForceDuringClose` 在一次清扫后仍找到了原实例。相同内容不改代码复跑 7 项通过，另做 15 次诊断，首次回收后均已找不到目标。保留原断言和首次失败证据，未定位到该次残留的确切原因。新副本完整复验的 Shader 收集各 6 项，Builtin 与 SBP 在两种域重载下各 7 项生命周期用例，共计 12 + 28 项均通过。所有 .NET 与 Editor 结果按第二轮名称及次数比对。

本次未覆盖其他 Metal 机型、Windows、真机低内存、休眠恢复或多小时压力。既有 `DemoControlsLifecycle.cs` 的 CS4014 警告仍在。后续优先复查 Editor 偶发残留并做跨设备的内存、帧间隔和退出验证。
