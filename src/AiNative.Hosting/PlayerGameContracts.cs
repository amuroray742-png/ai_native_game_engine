using System.Text.Json;

namespace AiNative.Hosting
{
    /// <summary>有私有信息的游戏按席位生成观察和事件。宿主只向该席发送其投影。</summary>
    public interface IPlayerGameView
    {
        JsonElement ObserveFor(int seat);
        JsonElement EventsFor(int seat, JsonElement events);
    }

    /// <summary>有身份约束的游戏从宿主获取席位，客户端命令只提供玩法参数。</summary>
    public interface IPlayerGameInput
    {
        long SubmitFor(int seat, JsonElement command);
    }

    public interface IGameCompletion
    {
        bool IsFinished { get; }
    }
}
