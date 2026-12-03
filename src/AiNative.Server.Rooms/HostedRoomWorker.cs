using System;
using System.Text.Json;
using AiNative.Hosting;
using AiNative.Server.Configuration;
using AiNative.Server.Diagnostics;
using AiNative.Server.Game;
using AiNative.Server.Protocol.Messages;
using Google.Protobuf;

namespace AiNative.Server.Rooms;

/// <summary>把游戏模块装配到现有 Auth、Lobby、Gateway 与 GameWorker 服务上。</summary>
public sealed class HostedRoomWorker : RoomWorkerService
{
    public HostedRoomWorker(ServerPeer local, Guid epoch, ServerPeer lobby, SendWorkerMessage send,
        ServiceConfiguration service, IGameModule module, JsonElement configuration, ulong seed,
        RoomOptions options, ServerLog? log = null)
        : base(local, epoch, lobby, send, service, Factory(module, configuration, seed, options),
            message => ReadCommand(module, message), publishFrames: true, log, synchronizeOnSecondSeat: false)
    { }

    private static Func<RoomRoute, Action, WorkerRoom> Factory(IGameModule module, JsonElement configuration,
        ulong seed, RoomOptions options)
    {
        var validated = module.ReadConfiguration(configuration).Clone();
        options.Validate();
        return (route, notify) => new HostedRoom(route, () => module.Create(validated, seed), options, notify);
    }

    internal static RoomInput ReadCommand(IGameModule module, ServerMessage message)
    {
        JsonElement value = JsonData.Parse(message.Envelope.RelayCommand.Command.Memory);
        if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty("op", out var op) ||
            op.ValueKind != JsonValueKind.String)
        { throw new ProtocolException("InvalidCommand", "缺少操作名。", "$.op"); }
        if (op.GetString() == "start")
        {
            ProtocolJson.Object(value, "$", "op");
            return RoomInput.FromPayload(message, ByteString.Empty);
        }
        if (op.GetString() != "input")
        { throw new ProtocolException("InvalidCommand", "未知操作。", "$.op"); }
        ProtocolJson.Object(value, "$", "op", "command");
        return RoomInput.FromPayload(message, ByteString.CopyFrom(JsonData.CanonicalBytes(module.ReadCommand(value.GetProperty("command")))));
    }
}
