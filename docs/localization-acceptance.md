# 本地化扩展验收

2026-12-15，在 Apple Silicon Mac 上使用 Unity 6000.3.23f1、Metal 和 .NET SDK 10.0.202。范围对应[十批交付计划](localization-review.md#交付顺序)。前九批的最后一个提交为 `91895e0`，下列综合复验使用第十批提交前的源码。验收工程均为隔离副本。Windows 自托管图形执行机待配置，未测移动真机。托管 CI 与本机图形结果分开记录。

## 各批覆盖

| 批次 | 执行内容和结果 |
| --- | --- |
| 1、2 | 旧词表、命名参数、条件选句、CLDR 数量规则、嵌套及循环、缺译、签名校验、真实多表移动、冲突、回滚与恢复。两款游戏的双语源表严格编译通过，棋盘 74 键，球赛 63 键。 |
| 3、4 | 启动资源间接依赖、加载失败、过期结果、取消与释放。uGUI、TMP、UI Toolkit、输入改键、暂停重开和布局恢复。可选包只加入隔离验证工程。 |
| 5 | [排版样例](../examples/unity/LocalizationDemo/README.md)通过 3 项 PlayMode，检查字体覆盖、RTLTMPro 混排和 UI Toolkit 画面。 |
| 6、7 | 真实预制体迁移与撤销、离屏预览、同局保存 Excel、错误保留旧值、临时方案、历史与冲突处理。独立包不监听文件。 |
| 8、9 | 术语变更、跨项目隔离、锁定、人工修改、审核和写回。模型队列使用本机模拟服务及测试替身，覆盖外发限制、预算、无效响应、暂停恢复和三轮停止。未发送真实业务文案，未调用真实模型。 |
| 10 | 两个游戏的 Editor、独立包、启动失败、双语切换、单机与重连。模板覆盖默认不安装、创建时启用、之后增加、过期构建和保护手写文件。新建的独立工程另通过 2 项 PlayMode。 |

## 复验入口

在仓库根目录运行。为每次验收选择新输出目录。图形用例串行执行，避免不同 Editor 争夺输入焦点。两个游戏的构建、联机命令见[客户端本地化](localization.md#验收)。独立模板测试从 Git 提交创建新项目，升级测试还需要历史提交 `2d96cb5`。

```sh
python3 scripts/check_architecture.py
dotnet build
dotnet test tests/AiNative.Localization.Tests --no-build
python3 scripts/test_localization.py -v
python3 scripts/test_game_features.py -v -k localization
python3 scripts/test_game_tools.py -v
dotnet format --no-restore --verify-no-changes
python3 scripts/verify_unity_localization.py --benchmark --output TestResults/loc/measure
```

[隔离工程报告](evidence/localization/editor.json)记录了 7 项 EditMode 和两种 Domain Reload 设置各 8 项 PlayMode，均通过。构建和架构检查通过，39 项 .NET 和 27 项工作簿及工具测试通过，其中 8 项为模型用例。格式验证退出码为 0，加载项目时有 11 个项目引用缺少匹配元数据的警告，诊断日志记录 340 个文件中 0 个需更改。Git 临时快照缺少历史提交，旧项目升级用例改用完整历史复验。临时将 Unity 自带的 CMake 和 Ninja 加入验证进程的 PATH，使用本机已固定版本的 Jolt 与 joltc 源码后，4 项工具测试全部通过。

## 两款游戏

- 棋盘使用 `host10gridfinal-grid`。2 项 EditMode 通过。Domain Reload 开关各 23 项 PlayMode 通过，4 条轨迹与 CLI 一致。两个重载设置各对照 16 帧联机棋盘。首次与球赛并行运行时失焦，虚拟输入和重连用例失败。串行两次复验通过。
- 球赛使用 `host10arenafinal-arena`。Domain Reload 开关各通过 62 项 PlayMode 和 28 项 EditMode。恢复和正常推进共 8 组对照与 CLI 一致。注入启动失败后检查了[中文](evidence/localization/startup-zh-CN.png)与[英文](evidence/localization/startup-en.png)提示，保留原始错误信息，重试后无需重新加载场景。
- 棋盘独立包使用 `loc-grid-panel-1215`，双客户端恢复后对照 16 帧和 13 个 Worker 检查点，服务正常退出。球赛独立包使用 `loc-arena-final-1215`，开局前验证中英文菜单。单机至 Tick 300 后退出，物理世界归零。四客户端在 Tick 300 到 420 之间对照 41 个快照，客户端 3 重连成功。
- 两个 macOS arm64 IL2CPP 验收包各检查 44 和 37 个文件。检查已知开发文件名、Excel、Python、模型密钥环境变量前缀及试调和队列脚本标记，未发现命中。此检查只覆盖列出的标记。

### 缺少业务资源时启动

将 `--app` 参数替换为上一步生成的棋盘验收包路径。脚本只操作副本，临时移走业务资源，等失败窗口出现后放回。通过窗口的重试方法继续启动，退出再重开，验证偏好仍为英语并切回中文。未模拟操作系统鼠标点击，也未测试远程下载服务。

```sh
python3 scripts/verify_localization_player.py --app /path/to/GridGame.app --output TestResults/loc/offline
```

第一轮重试仍读到了旧错误。清理状态后逻辑检查通过，但截图显示 IMGUI 的字体没有绘出。两个游戏已共用随包创建的 uGUI 面板，并对提示和按钮文字分别检查像素。实测画面见[中文错误](evidence/localization/offline.zh.png)、[英文错误](evidence/localization/offline.png)和[重启后切回中文](evidence/localization/restart.png)。

## 多语言画面

[控件记录与截图摘要](evidence/localization/screens.json)包含 30 条检查结果，没有发现裁切或重叠。以第 5 批输出为基线，已有的 4 张图摘要相同，其余 6 张是新增样本。两种尺寸切回中文都与初始画面相同。独立样例验证排版，两个游戏随包支持中文和英语。阿语自然度与不同平台字体仍需单独验收。

| 尺寸 | 中文 | 英语 | 阿语 | 伪本地化 | 切回中文 |
| --- | --- | --- | --- | --- | --- |
| 960 × 540 | [中文](evidence/localization/zh-CN.png) | [英语](evidence/localization/en.png) | [阿语](evidence/localization/ar.png) | [加长](evidence/localization/pseudo.png) | [恢复](evidence/localization/restored.png) |
| 1280 × 720 | [中文](evidence/localization/1280x720/zh-CN.png) | [英语](evidence/localization/1280x720/en.png) | [阿语](evidence/localization/1280x720/ar.png) | [加长](evidence/localization/1280x720/pseudo.png) | [恢复](evidence/localization/1280x720/restored.png) |

## 性能和分配

[原始数据](evidence/localization/performance.json)来自 `measure10gc` 的隔离 Editor。每组首次测量一次，再取 5 次预热样本。表内单位为毫秒，两列数字依次为首次和预热 P95。样本少，P95 按最近秩取值，等于预热最大值。首次指本组第一次调用，不包含 Unity 或应用启动时间。

### 画面响应

同屏 10 个 uGUI 标签。已加载的语言切换和单格试调分别为 0.60 / 0.41 和 1.10 / 1.14，每次都在下一渲染帧检查首个控件的文字、字符数和顶点。初版试调依赖外部进程，按帧计时超出目标。改为 Editor 在内存校验单格替换，写回时仍做完整工作簿校验。

Excel 测试交替覆盖内容不同的 1,000 行双语工作簿。复制完成后开始计时，包含监听等待、编译和渲染。首个标签和整屏在同一帧检查。1,000 行变化中同时可见 10 行。

| 修改行数 | 首个标签 | 整屏 | 目标上限 |
| --- | --- | --- | --- |
| 1 | 691.49 / 672.31 | 691.58 / 672.37 | 2,000 |
| 10 | 649.77 / 654.20 | 649.83 / 654.25 | 2,000 |
| 1,000 | 641.70 / 653.37 | 641.77 / 653.44 | 5,000 |

### 双语词表

查询时间覆盖每个静态键读一次。内存列是解析和准备结束时两次托管内存采样中的较大值减去读取前基线，列出 6 次的最大差值。基线已持有 JSON 字符串，未追踪两个采样点之间的瞬时峰值和原生内存。释放词表并回收后，各组托管内存采样均未高于基线。

| 行数 | JSON 字节 | 解析 | 准备 | 全表查询 | 采样增量上限 |
| --- | --- | --- | --- | --- | --- |
| 10,000 | 596,710 | 13.07 / 11.81 | 5.43 / 4.68 | 3.16 / 3.10 | 1.25 MiB |
| 50,000 | 3,116,710 | 63.16 / 58.48 | 26.30 / 24.32 | 16.22 / 16.58 | 5.41 MiB |
| 100,000 | 6,266,710 | 123.56 / 116.87 | 53.44 / 49.83 | 33.12 / 33.38 | 13.77 MiB |

两款示例不需要增加二进制格式。10 万条的解析和准备会占用明显的主线程时间，适合在加载界面处理。大项目应先测实际语言数、变体、字体和目标设备上的加载预算，再决定是否分包或改格式。

### 重复刷新

使用 Unity Profiler 的 GC.Alloc 事件数。每次先分配 1 KiB，确认记录器能捕获。早期线程计数器对动态格式化也返回零，已弃用。以下是当前线程的同步调用耗时，写入端为计数回调，不含画布渲染。

| 每轮 1,000 次 | 毫秒 | 分配事件首次 / 预热最大 |
| --- | --- | --- |
| 相同静态文字主动刷新 | 0.33 / 0.32 | 1 / 0 |
| 更新带整数参数的得分 | 0.89 / 0.88 | 4,000 / 4,002 |
| 两个绑定在中英文间交替切换 | 1.67 / 1.29 | 3,001 / 3,000 |

每轮空闲 10 帧均未重复写入。该结果只证明空闲时没有重复写标签，未隔离整个 Editor 每帧的分配。动态分数应在数值变化时更新。资源持有另由失败、切换、取消和释放用例验证。
