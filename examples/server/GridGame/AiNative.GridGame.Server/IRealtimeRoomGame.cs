using System;
using Google.Protobuf;

namespace AiNative.GridGame.Server;

/// <summary>A fixed-step game owned by the same room thread as membership and reconnect state.</summary>
public interface IRealtimeRoomGame : IDisposable
{
    long Tick { get; }
    bool Paused { get; }
    ByteString Capture();
    void Step();
    void CancelPending(string reason);
    void Submit(GridRoomRequest request, int seat, Action<string?, long?> complete);
}
