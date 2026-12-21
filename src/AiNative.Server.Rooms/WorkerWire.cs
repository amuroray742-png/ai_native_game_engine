using System;
using System.Collections.Generic;
using AiNative.Multiplayer.Protocol.Messages;
using AiNative.Multiplayer.Protocol.Serialization;
using AiNative.Multiplayer.Protocol.Wire;
using AiNative.Server.Game;
using AiNative.Server.Protocol.Messages;
using AiNative.Server.Protocol.Wire;
using Google.Protobuf;

namespace AiNative.Server.Rooms;

internal static class WorkerWire
{
    internal static MatchRef Match(RoomRoute route) => new() { ControlEpoch = WireUuid.Encode(route.ControlEpoch), RoomId = WireUuid.Encode(route.RoomId) };

    internal static ClientEnvelope Left(RoomRoute route) => new() { RoomLeft = new MatchRequest { Match = Match(route) } };

    internal static ByteString Encode(string? requestId, ClientEnvelope message)
    {
        message.ProtocolVersion = MultiplayerCodec.Version;
        if (requestId != null)
        { message.RequestId = requestId; }
        byte[] bytes = MultiplayerCodec.Encode(message, MessageDirection.ServerToClient);
        // 编解码器刚创建此数组，后续只有不可变的 ByteString 会持有它。
        return UnsafeByteOperations.UnsafeWrap(bytes);
    }

    internal static ServerEnvelope Envelope(RoomRoute route, ConnectionRoute target, string? requestId, ClientEnvelope message)
    {
        return new ServerEnvelope
        {
            RoomEnvelope = new RoomEnvelopeBody
            {
                Route = route.ToWire(),
                Connection = target.ToWire(),
                Message = Encode(requestId, message)
            }
        };
    }

    internal static void SendError(SendWorkerMessage send, ServerMessage request, RoomRoute route, ConnectionRoute connection, string code)
    {
        string id = request.Envelope.RelayCommand?.RequestId ?? request.Envelope.RoomRequest.RequestId;
        try
        {
            var error = new ClientEnvelope { Error = new Error { Match = Match(route), Code = code } };
            send(request.Source, request.OperationId, Envelope(route, connection, id, error));
        }
        catch (ArgumentException)
        {
            // 若连错误信封也超出预算，客户端仍可在超时后重新同步。
        }
    }

    internal static ClientEnvelope Result(RoomRoute route, RoomCommandReply result) => new() { CommandResult = CommandResult(route, result) };

    private static CommandResult CommandResult(RoomRoute route, RoomCommandReply result)
    {
        var body = new CommandResult
        {
            Match = Match(route),
            RequestSequence = result.RequestSequence,
            Consumed = result.Consumed,
            Code = result.Code,
            Accepted = result.Accepted == true,
            Revision = result.Revision
        };
        if (result.InputSequence.HasValue)
        { body.InputSequence = result.InputSequence.Value; }
        else
        { body.InputSequenceNull = true; }
        if (result.Tick.HasValue)
        { body.Tick = result.Tick.Value; }
        else
        { body.TickNull = true; }
        if (result.RuleError != null)
        { body.RuleError = result.RuleError; }
        else
        { body.RuleErrorNull = true; }
        return body;
    }

    internal static ClientEnvelope StateUpdate(RoomRoute route, RoomCommandReply result)
    {
        var body = new StateUpdate
        {
            Match = Match(route),
            Revision = result.Revision,
            Status = result.Status!,
            Tick = result.Tick!.Value,
            InputSequence = result.InputSequence!.Value,
            ActorSeat = result.ActorSeat!.Value,
            RequestSequence = result.RequestSequence,
            Accepted = result.Accepted!.Value,
            Events = result.Events!,
            Observation = result.Observation!
        };
        if (result.RuleError != null)
        { body.RuleError = result.RuleError; }
        else
        { body.RuleErrorNull = true; }
        if (result.EndReason != null)
        { body.EndReason = result.EndReason; }
        else
        { body.EndReasonNull = true; }
        return new ClientEnvelope { StateUpdate = body };
    }

    internal static ClientEnvelope Snapshot(RoomRoute route, RoomFrame snapshot)
    {
        var body = new RoomSnapshot
        {
            Match = Match(route),
            Revision = snapshot.Revision,
            Status = snapshot.Status,
            Seat = snapshot.Seat!.Value,
            Players = Players(snapshot.Players),
            Configuration = snapshot.Configuration,
            LastRequestSequence = snapshot.LastRequestSequence
        };
        if (snapshot.Tick.HasValue)
        { body.Tick = snapshot.Tick.Value; }
        else
        { body.TickNull = true; }
        if (snapshot.Observation != null)
        { body.Observation = snapshot.Observation; }
        else
        { body.ObservationNull = true; }
        if (snapshot.LastCommandResult != null)
        { body.LastCommandResult = CommandResult(route, snapshot.LastCommandResult); }
        else
        { body.LastCommandResultNull = true; }
        if (snapshot.EndReason != null)
        { body.EndReason = snapshot.EndReason; }
        else
        { body.EndReasonNull = true; }
        return new ClientEnvelope { RoomSnapshot = body };
    }

    internal static ClientEnvelope Status(RoomRoute route, RoomFrame snapshot)
    {
        var status = new RoomStatus { Match = Match(route), Revision = snapshot.Revision, Status = snapshot.Status, Players = Players(snapshot.Players) };
        if (snapshot.EndReason != null)
        { status.EndReason = snapshot.EndReason; }
        else
        { status.EndReasonNull = true; }
        return new ClientEnvelope { RoomStatus = status };
    }

    private static RoomPlayers Players(IReadOnlyList<RoomMember> players)
    {
        var result = new RoomPlayers();
        foreach (RoomMember player in players)
        {
            result.Items.Add(new RoomPlayer { PlayerId = WireUuid.Encode(player.PlayerId), Seat = player.Seat, Online = player.Online });
        }
        return result;
    }
}
