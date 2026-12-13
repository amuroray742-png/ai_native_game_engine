using System.Collections.Generic;
using System.Text.Json;

namespace AiNative.Hosting
{
    /// <summary>可选的动作查询。仅在空队列时调用，每个候选都以同一个已结算状态为起点。</summary>
    public interface IGameActions
    {
        /// <summary>为 false 时只枚举代表性的可用输入，参数域由模块描述给出。</summary>
        bool Exhaustive { get; }
        /// <summary>按稳定顺序枚举独立的命令对象，查询不得修改游戏、队列或随机状态。</summary>
        IEnumerable<JsonElement> AvailableActions();
    }
}
