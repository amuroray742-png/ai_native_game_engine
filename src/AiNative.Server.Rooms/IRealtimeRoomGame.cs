using System;
using Google.Protobuf;

namespace AiNative.Server.Rooms;

/// <summary>双席实时游戏由房间线程创建、推进和释放。Capture 返回两席均有权看到的完整快照。</summary>
public interface IRealtimeRoomGame : IDisposable
{
    long Tick { get; }
    bool Paused { get; }
    ByteString Capture();
    void Step();

    /// <summary>步进触发暂停、控制链路或玩家同步失效时，清理待处理输入并结清其回执。房间在 Dispose 前以 RoomLost 调用此方法。</summary>
    void CancelPending(string reason);

    /// <summary>按可信席位处理请求，在房间线程恰好结算一次。排入模拟的输入在执行后报告输入序号；
    /// 成功的即时操作以空序号完成，房间随即发布快照。</summary>
    void Submit(RoomInput request, int seat, Action<string?, long?> complete);
}
