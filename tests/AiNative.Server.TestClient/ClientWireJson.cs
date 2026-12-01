using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using AiNative.GridGame.Multiplayer.Protocol;
using AiNative.Multiplayer.Protocol.Serialization;
using AiNative.Multiplayer.Protocol.Wire;
using Google.Protobuf;

namespace AiNative.Server.TestClient;

/// <summary>JSON adapter for the line-oriented CLI. TCP traffic uses the typed public protocol.</summary>
public static class ClientWireJson
{
    public static ClientEnvelope ReadRequest(string type, string requestId, JsonElement payload)
    {
        var result = new ClientEnvelope { ProtocolVersion = MultiplayerCodec.Version, RequestId = requestId };
        switch (type)
        {
            case "Hello":
                RequireFields(payload, "resumeToken");
                JsonElement token = payload.GetProperty("resumeToken");
                result.Hello = token.ValueKind == JsonValueKind.Null
                    ? new Hello { ResumeTokenNull = true }
                    : new Hello { ResumeToken = token.GetString()! };
                break;
            case "CreateRoom":
                RequireFields(payload, "gameId", "gameVersion");
                result.CreateRoom = new CreateRoom
                {
                    GameId = payload.GetProperty("gameId").GetString()!,
                    GameVersion = payload.GetProperty("gameVersion").GetString()!
                };
                break;
            case "JoinRoom":
            case "ResumeRoom":
            case "GetRoom":
            case "LeaveRoom":
                RequireFields(payload, "match");
                var request = new MatchRequest { Match = ReadMatch(payload.GetProperty("match")) };
                switch (type)
                {
                    case "JoinRoom":
                        result.JoinRoom = request;
                        break;
                    case "ResumeRoom":
                        result.ResumeRoom = request;
                        break;
                    case "GetRoom":
                        result.GetRoom = request;
                        break;
                    case "LeaveRoom":
                        result.LeaveRoom = request;
                        break;
                }
                break;
            case "SubmitCommand":
                RequireFields(payload, "match", "requestSequence", "expectedTick", "command");
                result.SubmitCommand = new SubmitCommand
                {
                    Match = ReadMatch(payload.GetProperty("match")),
                    RequestSequence = ReadCounter(payload, "requestSequence"),
                    ExpectedTick = ReadCounter(payload, "expectedTick"),
                    Command = GridWireJson.EncodeCommand(payload.GetProperty("command"))
                };
                break;
            case "Ping":
            case "Pong":
                RequireFields(payload, "nonce");
                var heartbeat = new Heartbeat { Nonce = ReadCounter(payload, "nonce") };
                if (type == "Ping")
                { result.Ping = heartbeat; }
                else
                { result.Pong = heartbeat; }
                break;
            default:
                throw new ArgumentException("未知的客户端请求。", nameof(type));
        }
        return result;
    }

    public static JsonElement WriteReply(ClientEnvelope envelope)
    {
        object payload = envelope.BodyCase switch
        {
            ClientEnvelope.BodyOneofCase.Welcome => WelcomeBody(envelope.Welcome),
            ClientEnvelope.BodyOneofCase.RoomSnapshot => SnapshotBody(envelope.RoomSnapshot),
            ClientEnvelope.BodyOneofCase.RoomLeft => new { match = MatchBody(envelope.RoomLeft.Match) },
            ClientEnvelope.BodyOneofCase.CommandResult => ResultBody(envelope.CommandResult),
            ClientEnvelope.BodyOneofCase.StateUpdate => UpdateBody(envelope.StateUpdate),
            ClientEnvelope.BodyOneofCase.RoomStatus => StatusBody(envelope.RoomStatus),
            ClientEnvelope.BodyOneofCase.ServiceStatus => new { code = envelope.ServiceStatus.Code, match = MatchBody(envelope.ServiceStatus.Match) },
            ClientEnvelope.BodyOneofCase.Error => ErrorBody(envelope.Error),
            ClientEnvelope.BodyOneofCase.Ping => new { nonce = Counter(envelope.Ping.Nonce) },
            ClientEnvelope.BodyOneofCase.Pong => new { nonce = Counter(envelope.Pong.Nonce) },
            _ => throw new ArgumentException("未知的服务端回复。", nameof(envelope))
        };
        return JsonSerializer.SerializeToElement(payload);
    }

    private static object WelcomeBody(Welcome welcome) => new
    {
        controlEpoch = Uuid(welcome.ControlEpoch),
        playerId = Uuid(welcome.PlayerId),
        resumeToken = welcome.ResumeToken,
        connectionGeneration = Counter(welcome.ConnectionGeneration),
        activeMatch = MatchBody(welcome.ActiveMatch)
    };

    private static object SnapshotBody(RoomSnapshot snapshot) => new
    {
        match = MatchBody(snapshot.Match),
        revision = Counter(snapshot.Revision),
        status = snapshot.Status,
        seat = snapshot.Seat,
        players = Players(snapshot.Players),
        configuration = GridWireJson.DecodeConfiguration(snapshot.Configuration),
        tick = snapshot.TickNull ? null : Counter(snapshot.Tick),
        observation = snapshot.ObservationNull ? (JsonElement?)null : GridWireJson.DecodeObservation(snapshot.Observation),
        lastRequestSequence = Counter(snapshot.LastRequestSequence),
        lastCommandResult = snapshot.LastCommandResultNull ? null : ResultBody(snapshot.LastCommandResult),
        endReason = snapshot.EndReasonNull ? null : snapshot.EndReason
    };

    private static object ResultBody(CommandResult result) => new
    {
        match = MatchBody(result.Match),
        requestSequence = Counter(result.RequestSequence),
        consumed = result.Consumed,
        code = result.Code,
        inputSequence = result.InputSequenceNull ? null : Counter(result.InputSequence),
        tick = result.TickNull ? null : Counter(result.Tick),
        accepted = result.Accepted,
        revision = Counter(result.Revision),
        ruleError = result.RuleErrorNull ? null : result.RuleError
    };

    private static object UpdateBody(StateUpdate update) => new
    {
        match = MatchBody(update.Match),
        revision = Counter(update.Revision),
        status = update.Status,
        tick = Counter(update.Tick),
        inputSequence = Counter(update.InputSequence),
        actorSeat = update.ActorSeat,
        requestSequence = Counter(update.RequestSequence),
        accepted = update.Accepted,
        ruleError = update.RuleErrorNull ? null : update.RuleError,
        events = GridWireJson.DecodeEvents(update.Events),
        observation = GridWireJson.DecodeObservation(update.Observation),
        endReason = update.EndReasonNull ? null : update.EndReason
    };

    private static object StatusBody(RoomStatus status) => new
    {
        match = MatchBody(status.Match),
        revision = Counter(status.Revision),
        status = status.Status,
        players = Players(status.Players),
        endReason = status.EndReasonNull ? null : status.EndReason
    };

    private static object ErrorBody(Error error)
    {
        return error.HasMessage
            ? new { code = error.Code, match = MatchBody(error.Match), message = error.Message }
            : new { code = error.Code, match = MatchBody(error.Match) };
    }

    private static object Players(RoomPlayers players) =>
        players.Items.Select(player => new { playerId = Uuid(player.PlayerId), seat = player.Seat, online = player.Online });

    private static object? MatchBody(MatchRef? match) => match == null ? null :
        new { controlEpoch = Uuid(match.ControlEpoch), roomId = Uuid(match.RoomId) };

    private static Guid Uuid(ByteString value) => WireUuid.TryDecode(value, out Guid id) ? id :
        throw new ArgumentException("无效的 UUID。", nameof(value));

    private static MatchRef ReadMatch(JsonElement value)
    {
        RequireFields(value, "controlEpoch", "roomId");
        return new MatchRef
        {
            ControlEpoch = WireUuid.Encode(value.GetProperty("controlEpoch").GetGuid()),
            RoomId = WireUuid.Encode(value.GetProperty("roomId").GetGuid())
        };
    }

    private static string Counter(long value) => value.ToString(CultureInfo.InvariantCulture);
    private static long ReadCounter(JsonElement value, string name)
    {
        string? text = value.GetProperty(name).GetString();
        if (!long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out long result) ||
            result < 0 || Counter(result) != text)
        { throw new ArgumentException("无效的请求计数。", nameof(value)); }
        return result;
    }

    private static void RequireFields(JsonElement value, params string[] names)
    {
        var missing = new HashSet<string>(names, StringComparer.Ordinal);
        foreach (var property in value.EnumerateObject())
        {
            if (!missing.Remove(property.Name))
            { throw new ArgumentException("未知或重复的请求字段。", nameof(value)); }
        }
        if (missing.Count != 0)
        { throw new ArgumentException("缺少请求字段。", nameof(value)); }
    }
}
