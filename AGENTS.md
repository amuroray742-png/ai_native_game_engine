# 仓库开发约定

开始修改前阅读 [设计文档](docs/ai-native-game-engine-design.md) 和 [架构与代码规范](docs/engineering-guidelines.md)，并检查当前任务涉及的模块。详细规则以这两份文档为准，本文件只提供执行入口。

- 模拟与文件格式见[框架 v2](docs/framework-v2.md)，联机传输见[Protobuf v2 契约](docs/server-protocol.md)。按[验收总索引](docs/acceptance-index.md)核对实际被测版本和环境，按[工程路线图](docs/roadmap.md)查后续优先级。旧阶段材料保留历史证据，文档任务不安装依赖或生成空项目。
- 第三阶段的 Windows Editor 验收分别记录在 [GridGame Play 宿主](docs/unity-play-host.md) 和 [PhysicsSandbox 实施与验收](docs/phase-3-physics-sandbox-unity-plan.md)。修改 Unity 宿主时按相应示例复验，PhysicsSandbox 球赛使用[当前运行与验收入口](examples/unity/PhysicsSandbox/README.md#验证)。
- 保持纯 C# 模拟内核独立于 Unity、文件系统和网络；具体玩法由宿主装配，表现层不裁定规则。
- 优先直接、清楚的实现。新增抽象、依赖或跨模块接口时说明当前问题和必要性，不为假设需求建设框架。
- 命名、控制流和目录结构应方便人阅读；不能以缩短代码或方便生成代码为理由隐藏副作用与执行顺序。
- 修改保持聚焦，不夹带无关重构或整库格式化。改变边界或契约时同步更新文档和受影响的验证。
- 交付说明改动、验证证据及未解决问题；只报告实际执行的检查。文档变更检查内容、链接和格式，不运行无关引擎测试。

后续代码交付按设计文档接受独立审查。尚未接入的 CI、分析器和格式检查不得宣称已经自动执行。
