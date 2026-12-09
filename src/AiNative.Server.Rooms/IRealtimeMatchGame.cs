namespace AiNative.Server.Rooms;

/// <summary>一次锁定参赛名单的实时比赛。房间只在回算窗口关闭后发布最终胜负。</summary>
public interface IRealtimeMatchGame : IRealtimeRoomGame
{
    /// <summary>最终结果已确定时返回 GameWon 或 GameDraw。</summary>
    string? FinishReason { get; }

    /// <summary>在房间线程取消此席排队的操作并松开持续输入，保留其参赛资格。</summary>
    void DisconnectSeat(int seat);

    /// <summary>清理此席输入并将其淘汰；其他席位继续比赛。</summary>
    void ForfeitSeat(int seat);
}
