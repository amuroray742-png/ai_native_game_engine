# 本地化管理与预览

## 打开窗口

先在仓库根目录运行 `dotnet build src/AiNative.Config.Tool -c Release -p:RestoreLockedMode=true`。Unity 从 PATH 运行 python3，Windows 使用 python。两款示例按仓库目录自动找到 Excel，也可指定其他使用[同一契约](localization-authoring.md)的目录。

1. 选择 AI Native → Localization → Manage，核对 Excel 目录，点击「读取」。
2. 输入键名、任一语言的文字、分类、用途或表名。点击条目查看各语言、参数建议与引用。点击语言旁的单元格地址会在文件管理器定位工作簿。
3. 选择目标表，填键名后点击「新建键」。在各语言输入框填文字。可连续修改多条，选择「预览并写回」，核对原文、目标值和位置后确认。当前窗口可对最近一次写回生成反向差异。发生其他编辑时先重新读取。
4. 代码引用按 TextKeys、常见动态格式化和索引访问、序列化 Key、UXML 以及文案嵌套查找。动态拼接或外部生成的键可能查不到，「未见引用」需人工复核。删键、改名和签名变化需要重新生成并编译。参数类型建议只用于辅助填写 Parameters。

## 迁移已有界面

在场景或预制体编辑模式选中界面根节点。点击「扫描选中窗口或预制体」。窗口列出控件、原文和建议的键。只有一个匹配项时自动选中，多个匹配项时手动选择，空选项会跳过。没有适合的译文时，先新建并写回，再扫描。输入框、已有绑定和含参数的动态文案应由程序接管。确认后可用 Unity Undo 撤销控件变更，保存场景或预制体由开发者决定。

由脚本重建的控件应在创建函数中保留键名和参数，例如使用 `label.Set("Play")` 和 `label.Bind(language)`。每个窗口使用所属应用的语言实例。编辑器不会自动改写脚本。

## 查看多语言效果

选中单个标签、窗口或场景根节点，点击「多语言预览」。预览器读取已绑定控件的尺寸、位置与对应文案，在独立离屏纹理中生成各语言图片。pseudo 页用括号和额外字符模拟译文膨胀。可以导出 PNG 和对应的缺译、可能溢出、缺字记录。

预览只复制标签到统一背景，使用 uGUI 估算文本空间。TMP、复杂布局、动态参数、自动换行、运行期动画和阿语最终效果需在实际界面复验。预览不执行游戏脚本，不填写玩家输入，不切换游戏语言或保存偏好。实际阿语 排版检查见[三语样例](../examples/unity/LocalizationDemo/README.md)。

## 命令行

[scripts/localization_editor.py](../scripts/localization_editor.py) 从标准输入接收 JSON。参数 `--root` 指定 Excel 目录，`--project` 指定 Unity 工程供查找引用。list 返回 revision 和 rows。将修改的行及 revision 传给 preview，核对 diff 后把 plan 和同一 revision 传给 apply。源文件变化后旧计划失效。写入使用[工作簿事务](../scripts/localization_workbooks.py)，返回的 undo 行可再次提交预览。

## 同一局里改文字

打开 AI Native → Localization → Watch Excel。默认监听当前游戏的 Localization 目录，保存工作簿后稍等约 220 毫秒，编辑器合并连续通知再调用已构建的配置工具。可关闭监听并用 Reload 手动触发。命令行可运行 `python3 scripts/localization_reload.py --notify examples/unity/GridGame`，它只在工程 Library 写入一次性通知。独立客户端没有监听器或试调接口。

- 自动刷新严格检查整批词表。校验失败保留旧版。Play 中不生成源码、不替换 DLL、不改玩家偏好。名称不变、数量和类型一致的参数可以换显示顺序。删键、改签名和语言集合变化需退出 Play 后重新生成并检查引用。
- 命名参数和翻译可以包含静态嵌套。工具会沿引用查找受影响的外层文案。动态引用在刷新时重新求值。球赛记分牌同时比较语言服务的显示版本。
- 先成功刷新一次，再用 Preview valid cells 试用可用项。仅处理能定位到 Strings 单元格的缺译和错误，最多保留 64 个上次有效值。表结构、重复键和无法安全替换的错误仍阻止整批。宽松预览不能发布。
- 在管理窗口展开「试调和历史」，给草稿命名，保存并试调。未采用的翻译只保存在工程 Library/AiNativeLocalization。停止试调时恢复最近一次校验通过的 Excel。关闭 Play 后再次进入前，按需要生成新接口。
- 使用「合并预览」查看源值、当前值和候选值。确认后只写入无冲突项。已被人工修改的格子或原文变化的候选保留待复核，重新读取后手动决定采用的文字。检查点用于显式恢复，恢复同样需要复核差异和再次确认。

[scripts/localization_trial.py](../scripts/localization_trial.py) 接收 `--root`、`--cache` 与标准输入 JSON，按来源目录隔离。save 保存 changes 数组，每项包含 id、language 和 value。checkpoint 保存整表，list 列出名称。trial 返回可供编辑器预览的 catalog，diff 返回 changes、conflicts 和 revision。apply 须带上相同的 revision。差异和恢复可带 `"selected":[["Single","en"]]` 只处理一个单元格。所有操作在本机执行。

自动刷新按变动键和静态嵌套依赖筛选。运行时传入 TextReference、切换语言、开启和结束试调、首次接入的实例会重新求值。业务主动 Set 不受变动范围限制。检查点写回必须明确选择要恢复的格子，相关原文已改的译文保留为冲突。允许单独选中原文恢复，前提是参数签名不变。Excel 与临时方案独立计数，停止试调不会取消正在进行的正式表校验。

本机复验命令为 `python3 scripts/verify_unity_localization.py --output TestResults/reload-acceptance`。工具只在隔离副本重建工作簿，先验证损坏文件保留原显示，再验证连续保存、局部更新、试调期间换基线、停止后丢弃迟到回调和新实例首轮刷新。

### 单格即时试调

Play 中等待首次 Excel 读取完成，选中已有文案，在对应语言旁点「试调此格」。也可以在 Editor 主线程调用 `LocalizationReload.TrialCell("Single", "en", "Solo")`。每次从最近一次校验通过的表出发，只替换这一格。参数错误时保留当前显示。停止试调会返回正式版本。此操作在内存里同步重建并校验候选词表，耗时随表大小变化。批量修改仍用异步方案。工作簿、语言偏好和对局状态不变。
