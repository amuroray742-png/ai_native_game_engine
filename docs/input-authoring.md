# Input 动作与绑定混合方案

[首版设计](input-proposal.md)已确认 JSON 动作定义、Excel 默认绑定、强类型生成、玩家改键和试调方案。本文说明数据来源与更新方式，个人设置的兼容规则见 [Q49](input-review.md#q49-配置更新与玩家改键)。本文表格为设计示例。两款游戏的实际表格、字段与构建命令见[输入构建与玩家偏好](input.md#excel-输入构建与玩家偏好)。

## 谁改什么

| 需求 | 维护位置 | 预期结果 |
| --- | --- | --- |
| 程序增加冲刺动作 | 游戏的 `actions.json` | 新增强类型入口，补默认绑定后重新验证并编译 |
| 策划把跳跃从空格改为 J | `Input.xlsx` 的 Bindings 页 | 更新默认绑定，对局规则和 C# 源码不变 |
| 策划调整移动死区 | `Input.xlsx` 的 Parameters 页 | 只影响指定动作和设备的输入处理 |
| 玩家把键盘跳跃改成 K | 本地玩家的改键记录 | 只覆盖该玩家的键盘绑定，保留手柄和触屏操作 |
| AI 试验另一套键位 | 临时配置副本 | 对照动作和命令，原表不变。写回沿用源摘要检查及显式确认 |

建议为输入单独设客户端配置目录 `Config/Input/`，其中 `schema.json`、`actions.json` 和 `Input.xlsx` 同级。这里的 `schema.json` 是工具提供的表结构，定义列类型、约束和表间引用。具体游戏有哪些动作只在 `actions.json` 声明。独立目录可让轻量项目使用输入配置，避免将输入枚举或默认键位打入服务器代码。

## 动作定义

建议使用稳定的字符串主键。在 C# 中使用独立的符号名，显示文案由策划维护。配置中 Button、Axis、Vector2 是动作值类别的枚举值。实际采集到的向量不存入配置表。

```json
[
  {"id":"move","symbol":"Move","kind":"Vector2","context":"Gameplay"},
  {"id":"jump","symbol":"Jump","kind":"Button","context":"Gameplay"},
  {"id":"confirm","symbol":"Confirm","kind":"Button","context":"UI"}
]
```

每个动作先指定一个默认上下文。多个上下文可以并行激活，按优先级和局部屏蔽范围确定动作能否到达接收者。按下、持续和松开是按钮状态。是否允许跳跃、消耗多少体力等属于玩法规则。

首版还支持独立的 Pointer 和 Gesture。Pointer 保留每个指针的标识、位置和阶段，Gesture 根据指针的操作过程识别意图。手势既可映射为动作，也能查询详情。八种手势和多指归属见[第四轮决定](input-proposal.md#第四轮已确认的权限与手势方案)。以上三个示例只展示基础动作。

## 策划工作簿

沿用[配置工具](configuration.md)六行表头，依次为中文名、字段名、类型、约束及单位、导出目标和说明。第七行开始填写数据。以下仅展示字段名和部分数据，空格表示可空字段留空。

### Bindings 页

一行对应一个可以独立更改的绑定。`bindingId` 为单主键，`actionId` 引用 Actions.id 并建索引。`group` 和 `part` 只用于组合输入。表格排序不会改变绑定身份或优先级。

| bindingId | actionId | device | control | group | part |
| --- | --- | --- | --- | --- | --- |
| move.up | move | Keyboard | W | move.keys | Up |
| move.down | move | Keyboard | S | move.keys | Down |
| move.left | move | Keyboard | A | move.keys | Left |
| move.right | move | Keyboard | D | move.keys | Right |
| move.pad | move | Gamepad | LeftStick | | |
| move.touch | move | Virtual | MoveStick | | |
| jump.key | jump | Keyboard | Space | | |
| jump.pad | jump | Gamepad | ButtonSouth | | |
| jump.touch | jump | Virtual | JumpButton | | |
| confirm.pad | confirm | Gamepad | ButtonSouth | | |

策划从可用控件清单选择设备和控件。特殊设备允许通过高级配置指定并校验原生路径。虚拟控件使用游戏声明的逻辑名称，由场景绑定实际控件。摇杆持续按住时仍可用另一手指跳跃。确认和跳跃是否能复用同一按键，取决于两者是否会同时接收该按键。

### Parameters 页

按动作和设备维护默认值。使用 `actionId` 与 `device` 的组合主键。无效的参数组合要定位到具体单元格。

| actionId | device | sensitivity | deadZone |
| --- | --- | ---: | ---: |
| move | Gamepad | 1.0 | 0.15 |
| move | Virtual | 1.0 | 0.08 |

以上数值只用于说明。需要确保设备适配与框架不会重复应用死区。动作中文名和操作提示可放在以 `actionId` 为主键的 Labels 页，每个动作维护一份。

### 动作的合并与缓冲

[第五轮决定](input-proposal.md#第五轮已确认的时序与回放方案)允许按动作选择多设备合并方式和提前输入策略。以下示例在 Policies 页按 `actionId` 维护跨设备共用的策略，避免在每条设备绑定上重复填写。

| actionId | merge | bufferPolicy | capacity | duration | unit |
| --- | --- | --- | ---: | ---: | --- |
| move | Strongest | Disabled | | | |
| jump | AnyHeld | KeepLatest | 1 | 100 | Milliseconds |

示例中移动取力度最大的方向，跳跃在最后一个来源释放后才松开。跳跃只保留最近一次尚未消费的请求，100 毫秒仅为示例。按模拟步计算有效期时明确标记单位。关闭提前输入仍须保留两步之间的短按。

## 从源文件到游戏

1. 复用现有工具校验表头、标量、枚举、主键和引用，生成客户端分组数据和清单。动作、绑定及参数应作为一批构建和加载。
2. 新增输入专用校验，检查动作符号、控件和值类型是否匹配、组合方向是否齐全，以及明确的默认绑定冲突。比如删掉上表的 Down，报告工作簿、工作表、组合名和缺失方向。把 `jump.pad` 的控件改为 LeftStick 时，定位到控件单元格。Unity 侧另验实际设备布局和场景中的虚拟控件。
3. 由动作定义生成 `GameActions.g.cs`。Agent 读取同一份规范化数据中的动作 ID、类型和上下文。动作符号和类型发生改变时检查调用点。只调整键位或参数时保持生成的 C# 文件内容不变。
4. Unity 适配层根据已校验数据装配运行时动作映射，UI 导航所需的动作也由同一来源绑定。按需导出只读的 `.inputactions` 供原生编辑器检查，修改导出副本不会回写 JSON 或 Excel。
5. 载入玩家改键记录。校验完整候选集，通过后才切换。新默认值不改变已有的有效改键。玩家选择恢复默认时清除相应覆盖。更新失败保留现有可用版本。切换时按动作类型和中断原因决定如何释放和重新激活。

建议的调用示例为 `frame.Read(GameActions.Move)` 读取二维方向，`frame.WasPressed(GameActions.Jump)` 查询本帧按下。按钮查询接口只接受按钮类型，误用移动动作时应在编译期暴露。查询本身不提交命令。

## 更新与兼容示例

游戏初始把 `jump.key` 绑定到 Space，玩家甲改为 K，玩家乙保持默认，玩家丙主动清除该绑定。更新后默认键改成 J，甲仍用 K，乙改用 J，丙的键盘跳跃仍未绑定。甲和丙恢复默认后也使用 J。玩家可按单个绑定、动作、设备或全部恢复默认。

若旧绑定已移除、改属其他动作、类型改变或出现禁止的冲突，停用受影响的覆盖并保留原始记录，向玩家说明原因和实际生效的绑定。其余有效覆盖继续使用。若回退后整个候选配置仍未通过校验，则保留原运行版本。

运行时支持临时试调、比较、回退和 AI 批量实验。例如，调整虚拟摇杆灵敏度后可比较相同拖动轨迹产生的动作值。恢复操作参数与恢复对局检查点分别处理，后者使用[局中试调](configuration.md#局中试调)。切换受影响的绑定时，取消未完成的手势，避免旧按压在新方案下误触发。

默认键位可改变输入配置的内容摘要。纯设备映射不进入对局的 `configHash`。相同的游戏命令仍可交给现有 v2 回放复验。复现设备到命令的转换时，另行记录输入配置版本和有效绑定。

## 可视化编辑和写回

[第六轮 Q43](input-proposal.md#第六轮已确认的工具与开发体验) 确认可视化编辑器分步交付。以策划将跳跃从 Space 改为 J 为例，窗口先展示默认值、玩家覆盖和当前生效值。捕获新按键时屏蔽对应玩法操作，退出录入后等待该键释放。

1. 呈现发生冲突的动作及可同时激活的上下文。允许试调的候选值进入临时副本，原表与玩家存档保持原样。
2. 预览受影响的绑定、实际操作及回退结果。若玩家已经改为 K，应明确显示默认值变动与个人设置的区别。
3. 写回前展示源文件、表、绑定主键、字段和前后值。用户确认后复核源摘要。文件已变化时停止写回并重新载入差异。更新源文件后重建并验证，失败时保留原有运行版本。

现有[配置工具](configuration.md)提供单字段预览、源摘要校验和写回。多处关联改动需要补充整批校验与失败恢复，不能将数次独立写回宣称为一次完整修改。动作定义仍由程序维护，改键操作只更新对应的 Excel 绑定。

## 当前工具边界

| 现有能力 | 本方案需要补充 |
| --- | --- |
| [Schema](../src/AiNative.Config.Tool/Schema.cs) 与 [Workbook](../src/AiNative.Config.Tool/Workbook.cs) 支持同目录多文件、多工作表和单主键引用 | 控件清单、组合绑定校验、输入语义诊断 |
| [Generator](../src/AiNative.Config.Tool/Generator.cs) 根据表结构生成行类型和查询接口 | 按动作数据行生成类型安全的动作标识，检查符号重名和代码兼容性 |
| [游戏配置命令](../scripts/game_config.py) 已有 GridGame 和计分模板的场景装配 | 输入目录的独立构建入口，避免强制轻量项目接入玩法配表或 UnityCore |
| Unity 设备输入与 [运行时改键](https://docs.unity3d.com/Packages/com.unity.inputsystem@1.20/manual/rebind-action-runtime.html) | 将改键结果关联到稳定的绑定 ID，处理冲突、版本变化和失效反馈 |
