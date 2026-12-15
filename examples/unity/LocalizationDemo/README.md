# 本地化排版样例

[独立测试场景](LocalizationDemo.cs)在运行时创建 UI Toolkit 面板。用中文、英语、阿语依次显示房间标题、房间号、人数和换行的状态提示，切回中文后验证整张图一致。另用真实 RTLTextMeshPro 控件检查字形位置。脚本只用 AssetsDemo 的工程设置作为空白宿主，所有改动在隔离副本完成。

## 在 Mac 重跑

安装仓库指定的 Unity 版本和 Unity CLI，准备 Heiti SC Medium、Arial Regular、Geeza Pro Regular 系统字体。先按项目流程确认外部代码来源，测试工具只接受指定摘要的归档。

```sh
mkdir -p TestResults/rtl
gh api repos/pnarimani/RTLTMPro/tarball/f480419bbbffed1be3c129d68cc0182afcfbcac3 > TestResults/rtl/rtl.tar.gz
python3 scripts/verify_localization_rtl.py --archive TestResults/rtl/rtl.tar.gz --output TestResults/rtl/mac
```

打开输出目录内的 zh-CN.png、en.png、ar.png、pseudo.png 和 restored.png。首组为 960 × 540，第二组在 1280x720 子目录中。screen.log 保存字体覆盖、混排字形顺序和尺寸。summary.json 包含每个控件的文案键、请求语言、实际语言、裁切、重叠和截图摘要。

复验时用新输出目录，加上 `--baseline TestResults/rtl/mac` 对照前一次结果。相同文件标为 same，新画面标为 new，有变化时标为 human review。请对照数字顺序、换行、按钮位置和镜像恢复。截图变化和可能重叠需人工判断。详细结果见[综合验收](../../../docs/localization-acceptance.md)。

测试读取已安装的 uGUI TMP Essential Resources，在副本中开启 [Unity 6.3 高级文本生成器](https://docs.unity.com/en-us/engine/6000.3/manual/uitoolkits/uielements/uie-work-with-text/uie-advanced-text-generator/enable-and-use-atg)。正式工程需自行开启对应项目设置并配置动态字体。脚本使用该版本的内部编辑器设置，升级时须复核。

## 字体与依赖

| 项目 | 来源和使用边界 |
| --- | --- |
| UI Toolkit | 在指定标签上调用 TextDirection.Apply，语言方向和对齐同时恢复。使用本机系统字体和 Arial 回退，不复制或分发系统字体文件。 |
| TMP | 仅在隔离工程导入 [RTLTMPro 固定版本](https://github.com/pnarimani/RTLTMPro/tree/f480419bbbffed1be3c129d68cc0182afcfbcac3) 的 Runtime 和 [MIT 许可](https://github.com/pnarimani/RTLTMPro/blob/f480419bbbffed1be3c129d68cc0182afcfbcac3/LICENSE)。依赖 Unity.TextMeshPro。归档 SHA-256 为 `cdf7679a633df27c64e0b6466a02af3d6141353fac831ee5d71680e3d077ab53`。测试用源码、程序集定义及许可共 65,329 字节。本机 Editor 的 RTLTMPro.dll 为 26,112 字节。未加入发行依赖，未测其 IL2CPP 增量。 |
| uGUI 和自定义文本 | 通过 TextBinding 的写入回调连接项目自己的整形与字体服务。普通 Text 不承诺阿语连写。 |

## 验收记录

macOS arm64、Unity 6000.3.23f1，960 × 540。初次 Color32 转换编译失败已修复。第二次发现面板自适应会压缩行高，且 RTLTMPro 中间字符串与视觉顺序不同。改为固定像素、禁止文本行自动压缩并检查最终字形横坐标。初版阿语两个参数相邻，房间号与人数的视觉分组有歧义。补上人数标签后重新看图。冷启动检查还发现图集未就绪时首张截图会拍到色块。等待稳定帧和强制重绘两次均未解决，记录显示第 0 和第 89 帧只有 23 个白色像素。将会改写图集的 HasCharacter 检查移到渲染结束后，首张中文截图有 4,726 个白色像素。保留亮度和连续稳定帧检查，并把有宽度的空格计入覆盖。复验中文 27、英语 29、阿语 29 个样例字符均有字形，切回中文的像素一致。检查了房间号 A-204、数字、换行和右对齐，TMP 独立用例检查了粗体标签内的房间号和 123。当前样本不足以判定所有句子的阿语自然度，尚未覆盖移动字体与设备。
