# 仓库开发约定

开始修改前阅读[设计文档](docs/ai-native-game-engine-design.md)、[架构与代码规范](docs/engineering-guidelines.md)和涉及的实现与调用方。设计取舍查[架构决策](docs/architecture-review.md)，当前差距查[整改计划](docs/architecture-remediation.md)。按实际源码和对应版本的证据判断现状，不能假设目标 API 已经实现。

## 开始前

- 明确目标、影响模块、依赖方向、生命周期、公共契约和验收范围。模拟与文件格式查[框架 v2](docs/framework-v2.md)，联机查[Protobuf v2](docs/server-protocol.md)，后续优先级查[路线图](docs/roadmap.md)。
- 核对[验收总索引](docs/acceptance-index.md)中的实际版本、平台和缺口。修复缺陷先找复现条件或补反例。旧阶段材料保留历史证据。

## 修改中

- 纯 C# 模拟内核独立于 Unity、文件系统和网络。具体游戏显式装配，每局只有一个推进者，表现层不裁定规则。示例、模板与正式工程同样受约束。
- 优先直接调用和清晰的执行顺序。新增抽象、依赖或跨模块接口须说明当前问题和必要性。不擅自增加全局服务、兼容分支、无依据的防御代码或通用框架。
- 修改保持聚焦，不夹带无关重构或整库格式化。不能为了缩短代码隐藏副作用，也不能靠减弱测试、屏蔽故障或放宽允许列表通过验证。

## 交付前

- 核对依赖、失败路径、提交点和清理责任。改变边界时同步契约、示例、模板及相关验证。代码接受独立审查，审查产生修改后重跑受影响检查。
- Unity 宿主按对应示例复验。[GridGame](docs/unity-play-host.md) 和 [PhysicsSandbox 历史验收](docs/phase-3-physics-sandbox-unity-plan.md)记录第三阶段 Windows Editor 证据，球赛使用[当前验证入口](examples/unity/PhysicsSandbox/README.md#验证)。
- 文档任务检查内容、链接和格式，不安装依赖、不生成空项目、不运行无关引擎测试。交付说明改动、实际执行的验证和未解决问题。未运行、跳过或尚未接入的检查不得报告为通过。
