# 玩家存档

Basic 单机局左上角提供 Save A、Load A、Save B、Load B 和 Continue。读档只恢复当前分数，Best 保留历史最高分。超过当前局分数时先手动保存。自动保存使用单独的 auto 点。只有普通本地保存，不能用作联机结算。

游戏拥有 Unity/Assets/PlayerSave 下的示例源码。更改游戏标识和数据结构后同步调整 SaveService 的存储目录与迁移规则。框架接入和恢复机制见 Framework/docs/save.md。
