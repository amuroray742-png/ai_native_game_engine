using System;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using AiNative.Multiplayer.Protocol.Serialization;
using AiNative.Server.Configuration;
using AiNative.Server.Diagnostics;
using AiNative.Server.Game;
using AiNative.Server.Protocol.Messages;
using AiNative.Server.Protocol.Wire;
using AiNative.Server.Rooms;

namespace AiNative.GridGame.Server;

/// <summary>已注册 GameWorker 的业务入口。按认证信封分派，房间只收到 C# 请求。</summary>
public sealed record RealtimeWorkerOptions(Func<IRealtimeRoomGame> CreateGame, Func<ServerMessage, GridRoomRequest> ReadCommand);

public sealed class GridWorkerService : RoomWorkerService
{
    private readonly GridRoomTraceOptions? _trace;

    public GridWorkerService(ServerPeer local, Guid epoch, ServerPeer lobby, SendWorkerMessage send,
        ServiceConfiguration service, JsonElement configuration, ulong seed, GridRoomTraceOptions? trace = null, ServerLog? log = null,
        RealtimeWorkerOptions? realtime = null)
        : base(local, epoch, lobby, send, service,
            (route, notify) => realtime == null ? GridGameRoom.Create(route, configuration, seed, trace: trace) :
                new GridGameRoom(route, realtime.CreateGame, notify, TimeProvider.System),
            realtime == null ? GridRoomRequest.FromRelay : realtime.ReadCommand, realtime != null, log)
    { _trace = trace; }

    public override async Task StopAsync(CancellationToken token)
    {
        try
        { await base.StopAsync(token); }
        finally
        {
            if (_trace != null)
            { await _trace.Writer.CompleteAsync().WaitAsync(token); }
        }
    }
}
