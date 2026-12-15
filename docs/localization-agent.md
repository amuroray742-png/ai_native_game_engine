# 翻译与审核

[scripts/localization_agent.py](../scripts/localization_agent.py) 只读标准输入中的 JSON。导出、检查和预览都可离线完成。正式文案保留在 Excel，候选文件放在本机 TestResults 或 Unity 的 Library。不要把玩家输入、账号和密钥填进上下文。

## 领取任务

在仓库根目录构建一次配置工具。下面的命令从棋盘游戏导出一个英文任务。

```sh
dotnet build src/AiNative.Config.Tool -c Release -p:RestoreLockedMode=true
mkdir -p TestResults/translation
echo '{"op":"export","language":"en","ids":["Single"]}' |
  python3 scripts/localization_agent.py --root examples/config/GridGame/Localization \
  --project examples/unity/GridGame > TestResults/translation/task.json
```

两个示例使用示例名称，其他目录默认按本机绝对路径隔离。需要多人共用审核记录时请先在 Localization/translation.json 中指定全局唯一的 `{"game":"MyGame"}`。已有审核记录时禁止静默更换游戏。可选的 --project 用于查找界面引用。

| 操作 op | 返回或用途 |
| --- | --- |
| query、export | 按 language、ids、tasks、missing、pending 筛选。export 跳过锁定项，query 可查看其问题。 |
| import、diff | 返回可合并项 changes、冲突 conflicts、无效项 invalid 和待确认的 revision，不修改工作簿。 |
| preview | 同时返回候选词表 catalog。可在 Editor 试调，缺译仍受预览规则约束。 |
| apply | 用上一次差异的 revision 和确认标志写回。冲突与无效项保留，只有有效项进入同一事务。 |
| check、history、memory | 返回错误与警告、审核历史、允许共享的已审核记忆。 |

每项包含游戏、文案键、目标语言、条件、原文、参数、可选上下文、适用术语、当前译文和位置。参数说明与预览值来自 Parameters。可选文案列为 module、category、usage、purpose、role、tone、context、related、hierarchy 和 maxLength。只共享选定条目，并确认上下文适合共享。

## 先看差异，再确认

1. 在导出的 items 中保留要处理的任务。保留 task、version 和 base，添加 text、origin 和 reason，如 `"text":"Solo","origin":"Human","reason":"按钮太窄"`。任务按游戏、文案键、语言和条件定位，工作表名和行号仅用于提示。
2. 顶层 op 设为 diff，将修改后的 JSON 送给同一命令。核对原值、当前值和候选值。锁定、条目删除、同一格已变和原文过期会分别报告。要保留人工修改就移除该项。需要重新审核时重新领取最新任务，合并后再看差异。
3. 用同一组 items、game 和返回的 revision，设置 `"op":"apply","confirm":true`。修改任何选项后都要重新查看差异。锁定或解锁使用同样的流程，把对应项的 action 设为 lock 或 unlock。只有明确审核通过的译文写入，重复提交相同译文不会重写工作簿。
4. 将 Excel 和 reviews.json 一起提交 Git。中断恢复沿用[多文件写回契约](localization-authoring.md#审核与写回)。有 Excel 占用提示时先保存并关闭文档。

## 维护术语

将[表结构模板](../templates/localization/Terms/schema.json)生成到自己的游戏目录。下面以全新的 Terms 目录为例。

```sh
terms=examples/config/GridGame/Localization/Terms
dotnet src/AiNative.Config.Tool/bin/Release/net10.0/AiNative.Config.Tool.dll template \
  --root templates/localization/Terms --out "$terms"
cp templates/localization/Terms/schema.json "$terms/"
```

保持六行表头。每个目标语言一行，id 唯一。source 是原词，synonyms 用竖线分隔，translation 是对应译法。scope 留空表示通用，也可限定某一文案键、模块或分类。rule 填 required 强制使用、suggested 建议使用或 forbidden 禁用。术语按忽略大小写的子串匹配，不推断词形变化。

检查会标出漏译、标签不匹配、参数和强制术语问题。数字、标点和长度给出人工复核提示。启用术语、审核或 translation.json 的项目通过 prepare_localization 严格出包时也会检查明确错误。字形、遮挡与实际宽度须在[界面预览](localization-editor.md)中核对。

审核状态、锁定、检查结果和过期标记各自独立。原文、译文、参数、用途或适用术语变化后，旧审核不再用于自动复用。memory 只导出有效的已审核译文。跨游戏共享时手动审核导出范围，将 approved 数组显式导入目标游戏的 memory.json，顶层 game 填目标游戏，单条记录保留原游戏标识。上下文与内容摘要完全匹配且只有一种译法时给出 memory。近似匹配和多种译法只列入 hints。记忆不会绕过审核直接写回。

## 按需使用模型

管理窗口与 [命令行队列](../scripts/localization_queue.py) 共享同一个本机工具。使用前先检查项目外发策略。无需模型时不创建 models.json。以下示例把 Localization/models.json 指向本机模拟服务，数字仅说明单位，不代表真实价格。

```json
{
  "allowExternal": false,
  "profiles": {
    "dev": {
      "url": "http://127.0.0.1:8080/v1/chat/completions",
      "model": "example",
      "timeout": 30,
      "maxOutput": 256,
      "inputRate": 1000,
      "outputRate": 2000
    }
  }
}
```

[适配器](../scripts/localization_model.py)使用 [Chat Completions 接口](https://developers.openai.com/api/reference/resources/chat/subresources/completions/methods/create)，返回内容约定为单个 JSON 对象，例如 `{"text":"Solo"}`。有凭据要求时只填写 keyEnv，例如 AINATIVE_LOCALIZATION_KEY_DEV。由启动开发工具的进程提供对应环境变量，按[身份验证文档](https://developers.openai.com/api/reference/overview)设置请求头。不要把实际值写到工程、命令行参数或日志里。也可在本机 Python 中用 execute 的 adapter 参数传入自定义函数，接收配置与消息，返回文本和费用。项目配置不会动态加载代码。

默认只允许回环地址。外部地址要求 HTTPS、项目明确启用 allowExternal、确认本次内容和授权外发。工具展示本次选中内容，按白名单发送原文、参数类型、适用术语和部分用途信息，语义复核时包含现有译文，优化时附带上轮候选及问题。界面截图、引用路径和任意额外列不随请求发送。请人工排除正文或术语中混入的玩家信息。外部服务未启用时，本地检查和本机模型仍可用。

### 操作步骤

1. 从 Unity 的 AI Native / Localization / Manage 读取工作簿，展开「翻译、模型与审核」，点击「读取译文」，勾选目标。可手工填写候选或采用记忆，无需模型。
2. 选择「估价并翻译」或「原表语义复核」，检查服务、价格、条目和实际内容后确认。每次运行一步，在下次调用前停下。点「继续已暂停任务」推进。语义意见仅供参考。迁移扫描中尚未匹配的静态文案也可单独申请 AI 命名，供填入新键。
3. 选中候选试调，回到窗口「核对差异」。只有确认后的有效项会写入。模型、命名和意见接口没有写回权限。检查字形、溢出和布局仍需实际预览。

命令行向 `python3 scripts/localization_queue.py --root examples/config/GridGame/Localization --cache TestResults/translation/cache` 提交以下结构。替换 tasks 数组为 export 返回的 task 标识。

```json
{
  "op": "estimate", "profile": "dev", "mode": "translate",
  "tasks": ["从导出文件复制任务标识"],
  "maxCalls": 10, "budget": 10000, "steps": 1, "rounds": 3, "retries": 1
}
```

- estimate 返回 revision、首轮估价、scope 和待处理数量。run 使用原请求和对应 revision，加 confirm 为 true。外发还需 authorizeExternal 为 true。pause、resume、status 使用相同任务和 revision。可单独传 job 名称区分批次。中途更换来源、模型或限额须重新估价。
- steps 限制本次推进步数，批量时可调大。pause 在当前请求结束后、下次发送前生效。成功项从本机缓存复用。中断时已发出但结果未知的请求标记 InterruptedCheckBilling，不自动重发。未通过检查的候选和原因保留在 history。
- translate 优先使用审核记忆。review 只给出意见。name 使用静态 label 和原始 language，已占用的键不会作为推荐。候选不含布局修改权限。翻译结果仅取 status 为 ready 的项，交回上一节的 diff、preview 和 apply。
- inputRate、outputRate 分别是每千个输入、输出 token 的费用，单位为百万分之一美元。budget、estimated、spent 同样用百万分之一美元。按请求字节数加预留量与最大输出估算，重试与优化共用额度，发送前预扣，收到用量时按配置结算。失败且无法核实用量的调用保留预扣。超出剩余估算额度时停止下一次调用。估算不保证与服务商账单相同。价格未知时显示未知，必须把 budget 设为 0 并显式允许 allowUnpriced，仍受 maxCalls 限制。不要把多次独立任务的上限当成整个账户的上限。
