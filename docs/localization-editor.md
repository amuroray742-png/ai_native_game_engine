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
