# 本地化

用 Excel 编辑 Localization/Strings.xlsx，保留六行表头和示例已有的键。保存并关闭后执行 `python3 Framework/scripts/game.py prepare`，生成客户端资源和强类型调用。把工作簿、表结构及生成的 C# 一起提交。

在 Canvas 上添加 GameTexts 组件，分别拖入问候、得分两个 uGUI Text 以及含 Text 的语言按钮。调用 ShowScore 更新得分。按钮循环切换语言并保存选择，场景销毁时释放订阅。组件不控制玩法。示例使用整体内置词表，项目需要单独更新业务文案时可接入 [Assets 适配](../Framework/docs/localization.md)。

管理窗口和同局试调的用法见[编辑器说明](../Framework/docs/localization-editor.md)。游戏标识写在 Localization/translation.json，共享审核记录前不要更换它。
