using System;
using System.Globalization;
using System.Text;
using System.Text.Json;
using AiNative.Multiplayer.Protocol.Messages;
using AiNative.Multiplayer.Protocol.Serialization;
using AiNative.Server.Protocol.Messages;
using NLog;

namespace AiNative.Server.Gateway;

internal interface IGatewayClient
{
    Guid Id { get; }
    bool TrySend(byte[] wire);
    bool MarkAuthenticated();
    void Close();
    string CloseReason { get; }
    void CloseAfterFlush(string reason);
}

/// <summary>每连接 Actor 的私有状态。网关只转发，提交结果与重试序号由原房间确认。</summary>
internal sealed class GatewaySession(GatewayService service, IGatewayClient client)
{
    private sealed record Pending(Guid Id, string Stage, string RequestId, ServerPeer Peer, long Since);
    private Pending? _pending;
    private ConnectionRoute _connection = new(service.Local.ServiceId, service.Local.BootId, client.Id, 0);
    private Guid _player;
    private Guid? _admission;
    private RoomRoute? _room;
    private RoomRoute? _closedRoom;
    private bool _synchronized;
    private bool _closing;

    internal void Receive(MultiplayerMessage message)
    {
        if (_closing)
        { return; }
        string id = message.RequestId!;
        if (_pending != null)
        { Error(id, "Busy"); return; }
        JsonElement p = message.Payload;
        if (message.Type == "Hello")
        {
            if (_player != Guid.Empty)
            { Error(id, "StaleConnection"); return; }
            if (!service.AcceptsNewIdentities && p.GetProperty("resumeToken").ValueKind == JsonValueKind.Null)
            { Error(id, "ServiceUnavailable"); return; }
            Forward("Authenticate", id, service.Auth, new { connection = Connection(), resumeToken = p.GetProperty("resumeToken") });
            return;
        }
        if (_player == Guid.Empty)
        { Error(id, "InvalidMessage"); return; }
        if (message.Type is "CreateRoom" or "JoinRoom")
        {
            if (_room != null)
            { Error(id, "AlreadyInRoom"); return; }
            if (message.Type == "JoinRoom" && p.GetProperty("match").GetProperty("controlEpoch").GetGuid() != service.Epoch)
            { Error(id, "StaleRoute"); return; }
            object intent = message.Type == "CreateRoom"
                ? new { type = "Create", gameId = p.GetProperty("gameId"), gameVersion = p.GetProperty("gameVersion") }
                : new { type = "Join", match = p.GetProperty("match") };
            Guid member = Guid.NewGuid();
            _admission = member;
            Forward("ReserveMembership", id, service.Lobby, new { membershipOperationId = member, playerId = _player, connection = Connection(), intent }, member);
            if (_pending == null)
            { _admission = null; }
            return;
        }
        var route = _room;
        if (message.Type is "GetRoom" or "LeaveRoom" && Matches(_closedRoom, p))
        { route = _closedRoom; }
        if (!Matches(route, p))
        { Error(id, "NotRoomMember"); return; }
        if (message.Type == "SubmitCommand")
        {
            if (!_synchronized)
            { Error(id, "RoomNotRunning"); return; }
            Forward("RelayCommand", id, Worker(route!), new
            {
                route,
                playerId = _player,
                connection = Connection(),
                requestId = id,
                requestSequence = p.GetProperty("requestSequence"),
                expectedTick = p.GetProperty("expectedTick"),
                command = p.GetProperty("command")
            });
            return;
        }
        if (message.Type is "GetRoom" or "LeaveRoom" or "ResumeRoom")
        {
            RoomRequest(route!, id, message.Type);
            return;
        }
        Error(id, "InvalidMessage");
    }

    private static bool Matches(RoomRoute? route, JsonElement p) => route != null && p.TryGetProperty("match", out var match) &&
        route.ControlEpoch == match.GetProperty("controlEpoch").GetGuid() && route.RoomId == match.GetProperty("roomId").GetGuid();

    private void RoomRequest(RoomRoute route, string id, string type) =>
        Forward(type, id, Worker(route), new { route, playerId = _player, connection = Connection(), requestId = id, requestType = type });

    private void Forward(string stage, string id, ServerPeer? target, object payload, Guid? identity = null)
    {
        if (target == null)
        { Error(id, "ServiceUnavailable"); return; }
        Guid op = identity ?? Guid.NewGuid();
        if (!service.Track(op, client.Id))
        { Error(id, "Busy"); return; }
        _pending = new(op, stage, id, target, service.Clock.GetTimestamp());
        string type = stage is "GetRoom" or "ResumeRoom" or "LeaveRoom" ? "RoomRequest" : stage;
        if (!service.Send(target, type, op, payload))
        {
            ClearPending();
            Error(id, "ServiceUnavailable");
            if (stage is "PrepareBinding" or "ResumeRoom")
            { EndConnection("upstream-send-rejected"); }
        }
    }

    internal void Handle(ServerMessage message)
    {
        if (_closing)
        { service.ReleaseOrphanBinding(message); return; }
        JsonElement p = message.Payload;
        if (message.Type == "SessionReplaced")
        {
            var revoked = ConnectionRoute.Read(p.GetProperty("connection"));
            bool awaitingWelcome = _pending?.Stage == "Authenticate" && revoked.ConnectionId == client.Id;
            if (message.Source == service.Auth && (awaitingWelcome || (revoked == _connection && p.GetProperty("playerId").GetGuid() == _player)))
            { Error(_pending?.RequestId, "StaleConnection"); EndConnection("session-replaced"); }
            return;
        }
        if (message.Type == "RoomEnvelope")
        { Envelope(message); return; }

        var request = _pending;
        if (request == null || message.OperationId != request.Id || message.Source != request.Peer)
        { return; }
        string id = request.RequestId;
        string code = p.GetProperty("code").GetString()!;
        switch (message.Type, request.Stage)
        {
            case ("AuthenticateResult", "Authenticate"):
                var confirmed = ConnectionRoute.Read(p.GetProperty("connection"));
                if (confirmed.GatewayId != _connection.GatewayId || confirmed.GatewayBootId != _connection.GatewayBootId ||
                    confirmed.ConnectionId != client.Id)
                { return; }
                ClearPending();
                if (code != "Ok")
                { Error(id, code); return; }
                _player = p.GetProperty("playerId").GetGuid();
                _connection = confirmed;
                _room = ReadRoute(p);
                if (_room != null && !service.ConnectedTo(Worker(_room)))
                { Error(id, "ServiceUnavailable"); EndConnection("worker-unavailable"); return; }
                if (!client.MarkAuthenticated())
                { return; }
                if (Output("Welcome", id, new
                {
                    controlEpoch = service.Epoch,
                    playerId = _player,
                    resumeToken = p.GetProperty("resumeToken"),
                    connectionGeneration = confirmed.ConnectionGeneration.ToString(CultureInfo.InvariantCulture),
                    activeMatch = p.GetProperty("activeMatch")
                }))
                { Log(confirmed.ConnectionGeneration > 1 ? "player-reconnected" : "player-connected", LogLevel.Info); }
                break;
            case ("ReserveMembershipResult", "ReserveMembership"):
                if (p.GetProperty("playerId").GetGuid() != _player || p.GetProperty("membershipOperationId").GetGuid() != request.Id)
                { return; }
                if (code == "Pending")
                { return; }
                ClearPending();
                if (code != "Ok")
                { _admission = null; Error(id, code); return; }
                _room = RoomRoute.Read(p.GetProperty("route"));
                _synchronized = false;
                Forward("PrepareBinding", id, service.Auth, new { playerId = _player, route = _room, connection = Connection() });
                if (_pending == null)
                { EndConnection("binding-not-started"); }
                break;
            case ("PrepareBindingResult", "PrepareBinding"):
                if (p.GetProperty("playerId").GetGuid() != _player || ConnectionRoute.Read(p.GetProperty("connection")) != _connection ||
                    RoomRoute.Read(p.GetProperty("route")) != _room)
                { return; }
                ClearPending();
                if (code != "Ok")
                { Error(id, code); EndConnection(code); return; }
                RoomRequest(_room!, id, "ResumeRoom");
                break;
        }
    }

    private void Envelope(ServerMessage message)
    {
        JsonElement p = message.Payload;
        RoomRoute route = RoomRoute.Read(p.GetProperty("route"));
        if (message.Source != Worker(route) || (route != _room && route != _closedRoom) ||
            ConnectionRoute.Read(p.GetProperty("connection")) != _connection)
        { return; }
        JsonElement envelope = p.GetProperty("message");
        string type = envelope.GetProperty("type").GetString()!;
        string? id = envelope.GetProperty("requestId").GetString();
        var request = _pending;
        if (id == null)
        {
            if (route != _room || !_synchronized)
            { return; }
        }
        else
        {
            if (request == null || request.Id != message.OperationId || request.RequestId != id || request.Peer != message.Source ||
                !Expected(request.Stage, type))
            { return; }
            ClearPending();
            if (request.Stage == "ResumeRoom" && type == "RoomSnapshot")
            { _synchronized = true; _admission = null; }
        }

        if (!client.TrySend(Encoding.UTF8.GetBytes(envelope.GetRawText())))
        { client.Close(); return; }
        var payload = envelope.GetProperty("payload");
        if (type == "Error" && payload.GetProperty("code").GetString() == "StaleConnection")
        {
            Log("stale-connection-rejected", LogLevel.Warn);
            EndConnection("stale-connection");
        }
        if (type == "CommandResult" && payload.GetProperty("code").GetString() == "SequenceConflict")
        { EndConnection("sequence-conflict"); }
        if (type == "RoomLeft" || type is "RoomStatus" or "RoomSnapshot" && payload.GetProperty("status").GetString() is "Closed" or "Faulted")
        {
            if (_room == route)
            { _closedRoom = _room; _room = null; _synchronized = false; }
        }
    }

    private static bool Expected(string stage, string type) => type == "Error" || (stage, type) is
        ("RelayCommand", "CommandResult") or ("LeaveRoom", "RoomLeft") or ("GetRoom" or "ResumeRoom", "RoomSnapshot");

    internal void Unavailable(ServerPeer peer)
    {
        if (_closing)
        { return; }
        if (_pending?.Peer == peer || (_room != null && Worker(_room) == peer))
        {
            if (_pending != null)
            { Error(_pending.RequestId, "OutcomeUnknown"); }
            Output("ServiceStatus", null, new { code = "ServiceUnavailable", match = Match() });
            EndConnection("upstream-disconnected");
        }
    }

    internal void Draining() => Output("ServiceStatus", null, new { code = "GatewayDraining", match = Match() });

    internal void CheckTimeout()
    {
        if (!_closing && _pending is { } pending && service.Clock.GetElapsedTime(pending.Since) >= TimeSpan.FromSeconds(5))
        {
            Error(pending.RequestId, "OutcomeUnknown");
            EndConnection("request-timeout");
        }
    }

    private void EndConnection(string reason)
    {
        _closing = true;
        client.CloseAfterFlush(reason);
    }

    internal void Stop()
    {
        Log("player-disconnected", LogLevel.Info, client.CloseReason);
        _closing = true;
        ClearPending();
        if (_admission.HasValue)
        {
            service.Send(service.Lobby, "AbandonMembership", Guid.NewGuid(), new
            { membershipOperationId = _admission.Value, playerId = _player, connection = Connection() });
        }
        if (_room != null)
        { service.RouteLost(_room, _connection); }
        client.Close();
    }

    private void ClearPending()
    {
        if (_pending != null)
        { service.Forget(_pending.Id); _pending = null; }
    }

    private void Log(string name, LogLevel level, string? reason = null) =>
        service.Log?.Write(name, level, reason, _connection, _player == Guid.Empty ? null : _player, _room ?? _closedRoom);

    private void Error(string? id, string code)
    {
        if (code == "StaleConnection")
        { Log("stale-connection-rejected", LogLevel.Warn); }
        Output("Error", id, new { code, match = Match() });
    }
    private object? Match() => _room == null ? null : new { _room.ControlEpoch, _room.RoomId };
    private object Connection() => Wire(_connection);
    internal static object Wire(ConnectionRoute route) => new
    {
        route.GatewayId,
        route.GatewayBootId,
        route.ConnectionId,
        connectionGeneration = route.ConnectionGeneration.ToString(CultureInfo.InvariantCulture)
    };

    internal static ServerPeer Worker(RoomRoute route) => new(route.WorkerId, route.WorkerBootId, ServerRole.Game);
    internal static RoomRoute? ReadRoute(JsonElement p) => p.TryGetProperty("route", out var route) && route.ValueKind == JsonValueKind.Object
        ? RoomRoute.Read(route) : null;

    private bool Output(string type, string? id, object payload)
    {
        var body = JsonSerializer.SerializeToElement(payload, JsonSerializerOptions.Web);
        if (client.TrySend(MultiplayerCodec.Encode(type, id, body, MessageDirection.ServerToClient)))
        { return true; }
        client.Close();
        return false;
    }
}
