using System;
using System.Collections.Generic;
using AiNative.Multiplayer.Protocol.Messages;
using AiNative.Multiplayer.Protocol.Serialization;
using AiNative.Multiplayer.Protocol.Wire;
using AiNative.Server.Protocol.Messages;
using AiNative.Server.Protocol.Wire;
using Google.Protobuf;
using NLog;
using ClientBody = AiNative.Multiplayer.Protocol.Wire.ClientEnvelope.BodyOneofCase;
using ServerBody = AiNative.Server.Protocol.Wire.ServerEnvelope.BodyOneofCase;

namespace AiNative.Server.Gateway;

internal interface IGatewayClient
{
    Guid Id { get; }
    bool TrySend(ByteString wire);
    bool MarkAuthenticated();
    void Close();
    string CloseReason { get; }
    void CloseAfterFlush(string reason);
}

/// <summary>每连接 Actor 的私有状态。网关只转发，提交结果与重试序号由原房间确认。</summary>
internal sealed class GatewaySession(GatewayService service, IGatewayClient client)
{
    private sealed record Pending(Guid Id, string Stage, string RequestId, ServerPeer Peer, long Since, bool Pipelined);
    private readonly Queue<ClientEnvelope> _queued = new();
    private Pending? _pending;
    private readonly Dictionary<Guid, Pending> _scheduled = new();
    private ConnectionRoute _connection = new(service.Local.ServiceId, service.Local.BootId, client.Id, 0);
    private Guid _player;
    private Guid? _admission;
    private RoomRoute? _room;
    private RoomRoute? _closedRoom;
    private bool _synchronized;
    private bool _closing;

    internal void Receive(ClientEnvelope message)
    {
        if (_closing)
        { return; }
        string id = message.RequestId!;
        if (_scheduled.Count != 0 && (message.SubmitCommand is not { ScheduledInput: true } ||
            _scheduled.Count >= MultiplayerCodec.MaximumPipelinedCommands))
        { Error(id, "Busy"); return; }
        if (_pending != null)
        {
            if (_pending.Pipelined && message.SubmitCommand?.ScheduledInput != true && message.SubmitCommand is { Pipelined: true } queued &&
                Matches(_room, queued.Match) && _queued.Count < MultiplayerCodec.MaximumPipelinedCommands - 1)
            { _queued.Enqueue(message); }
            else
            { Error(id, "Busy"); }
            return;
        }
        var type = message.BodyCase;
        if (type == ClientBody.Hello)
        {
            if (_player != Guid.Empty)
            { Error(id, "StaleConnection"); return; }
            if (!service.AcceptsNewIdentities && message.Hello.ResumeTokenNull)
            { Error(id, "ServiceUnavailable"); return; }
            var login = new AuthenticateBody { Connection = _connection.ToWire() };
            if (message.Hello.ResumeTokenNull)
            { login.ResumeTokenNull = true; }
            else
            { login.ResumeToken = message.Hello.ResumeToken; }
            Forward("Authenticate", id, service.Auth, new ServerEnvelope { Authenticate = login });
            return;
        }
        if (_player == Guid.Empty)
        { Error(id, "InvalidMessage"); return; }
        if (type is ClientBody.CreateRoom or ClientBody.JoinRoom)
        {
            if (_room != null)
            { Error(id, "AlreadyInRoom"); return; }
            if (type == ClientBody.JoinRoom && ServerUuid.Read(message.JoinRoom.Match.ControlEpoch) != service.Epoch)
            { Error(id, "StaleRoute"); return; }
            var intent = type == ClientBody.CreateRoom
                ? new MembershipIntent { Create = new() { GameId = message.CreateRoom.GameId, GameVersion = message.CreateRoom.GameVersion } }
                : new MembershipIntent { Join = new() { ControlEpoch = message.JoinRoom.Match.ControlEpoch, RoomId = message.JoinRoom.Match.RoomId } };
            Guid member = Guid.NewGuid();
            _admission = member;
            Forward("ReserveMembership", id, service.Lobby, new ServerEnvelope { ReserveMembership = new() { MembershipOperationId = WireUuid.Encode(member), PlayerId = WireUuid.Encode(_player), Connection = _connection.ToWire(), Intent = intent } }, member);
            if (_pending == null)
            { _admission = null; }
            return;
        }
        var match = message.SubmitCommand?.Match ?? message.GetRoom?.Match ?? message.ResumeRoom?.Match ?? message.LeaveRoom?.Match;
        var route = _room;
        if (type is ClientBody.GetRoom or ClientBody.LeaveRoom && Matches(_closedRoom, match))
        { route = _closedRoom; }
        if (!Matches(route, match))
        { Error(id, "NotRoomMember"); return; }
        if (message.SubmitCommand is { } command)
        {
            if (!_synchronized)
            { Error(id, "RoomNotRunning"); return; }
            Forward("RelayCommand", id, Worker(route!), new ServerEnvelope
            {
                RelayCommand = new()
                {
                    Route = route!.ToWire(),
                    PlayerId = WireUuid.Encode(_player),
                    Connection = _connection.ToWire(),
                    RequestId = id,
                    RequestSequence = command.RequestSequence,
                    ExpectedTick = command.ExpectedTick,
                    ScheduledInput = command.ScheduledInput,
                    Command = command.Command
                }
            }, pipelined: command.Pipelined, scheduled: command.ScheduledInput);
            return;
        }
        if (type is ClientBody.GetRoom or ClientBody.LeaveRoom or ClientBody.ResumeRoom)
        {
            RoomRequest(route!, id, type.ToString());
            return;
        }
        Error(id, "InvalidMessage");
    }

    private static bool Matches(RoomRoute? route, MatchRef? match) => route != null && match != null &&
        route.ControlEpoch == ServerUuid.Read(match.ControlEpoch) && route.RoomId == ServerUuid.Read(match.RoomId);

    private void RoomRequest(RoomRoute route, string id, string type) =>
        Forward(type, id, Worker(route), new ServerEnvelope { RoomRequest = new() { Route = route.ToWire(), PlayerId = WireUuid.Encode(_player), Connection = _connection.ToWire(), RequestId = id, RequestType = type } });

    private void Forward(string stage, string id, ServerPeer? target, ServerEnvelope payload, Guid? identity = null, bool pipelined = false, bool scheduled = false)
    {
        if (target == null)
        { Error(id, "ServiceUnavailable"); return; }
        Guid op = identity ?? Guid.NewGuid();
        if (!service.Track(op, client.Id))
        { Error(id, "Busy"); return; }
        var pending = new Pending(op, stage, id, target, service.Clock.GetTimestamp(), pipelined);
        if (scheduled)
        { _scheduled.Add(op, pending); }
        else
        { _pending = pending; }
        if (!service.Send(target, op, payload))
        {
            if (_scheduled.Remove(op))
            { service.Forget(op); }
            else
            { ClearPending(); }
            Error(id, "ServiceUnavailable");
            if (stage is "PrepareBinding" or "ResumeRoom")
            { EndConnection("upstream-send-rejected"); }
        }
    }

    internal void Handle(ServerMessage message)
    {
        if (_closing)
        { service.ReleaseOrphanBinding(message); return; }
        var p = message.Envelope;
        if (message.Envelope.BodyCase == ServerBody.SessionReplaced)
        {
            var revoked = message.Connection!;
            bool awaitingWelcome = _pending?.Stage == "Authenticate" && revoked.ConnectionId == client.Id;
            if (message.Source == service.Auth && (awaitingWelcome || (revoked == _connection && ServerUuid.Read(p.PlayerField!) == _player)))
            { Error(_pending?.RequestId, "StaleConnection"); EndConnection("session-replaced"); }
            return;
        }
        if (message.Envelope.BodyCase == ServerBody.RoomEnvelope)
        { Envelope(message); return; }

        var request = _pending;
        if (request == null || message.OperationId != request.Id || message.Source != request.Peer)
        { return; }
        string id = request.RequestId;
        string code = p.ResultCode!;
        switch (message.Envelope.BodyCase, request.Stage)
        {
            case (ServerBody.AuthenticateResult, "Authenticate"):
                var confirmed = message.Connection!;
                if (confirmed.GatewayId != _connection.GatewayId || confirmed.GatewayBootId != _connection.GatewayBootId ||
                    confirmed.ConnectionId != client.Id)
                { return; }
                ClearPending();
                if (code != "Ok")
                { Error(id, code); return; }
                _player = ServerUuid.Read(p.PlayerField!);
                _connection = confirmed;
                _room = message.Room;
                if (_room != null && !service.ConnectedTo(Worker(_room)))
                { Error(id, "ServiceUnavailable"); EndConnection("worker-unavailable"); return; }
                if (!client.MarkAuthenticated())
                { return; }
                var welcome = new Welcome
                {
                    ControlEpoch = WireUuid.Encode(service.Epoch),
                    PlayerId = WireUuid.Encode(_player),
                    ResumeToken = p.AuthenticateResult.ResumeToken,
                    ConnectionGeneration = confirmed.ConnectionGeneration
                };
                if (_room == null)
                { welcome.ActiveMatchNull = true; }
                else
                { welcome.ActiveMatch = PublicMatch(_room); }
                if (Output(id, new ClientEnvelope { Welcome = welcome }))
                { Log(confirmed.ConnectionGeneration > 1 ? "player-reconnected" : "player-connected", LogLevel.Info); }
                break;
            case (ServerBody.ReserveMembershipResult, "ReserveMembership"):
                if (ServerUuid.Read(p.PlayerField!) != _player || ServerUuid.Read(p.ReserveMembershipResult.MembershipOperationId) != request.Id)
                { return; }
                if (code == "Pending")
                { return; }
                ClearPending();
                if (code != "Ok")
                { _admission = null; Error(id, code); return; }
                _room = message.Room!;
                _synchronized = false;
                Forward("PrepareBinding", id, service.Auth, new ServerEnvelope { PrepareBinding = new() { PlayerId = WireUuid.Encode(_player), Route = _room!.ToWire(), Connection = _connection.ToWire() } });
                if (_pending == null)
                { EndConnection("binding-not-started"); }
                break;
            case (ServerBody.PrepareBindingResult, "PrepareBinding"):
                if (ServerUuid.Read(p.PlayerField!) != _player || message.Connection! != _connection ||
                    message.Room! != _room)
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
        RoomRoute route = message.Room!;
        if (message.Source != Worker(route) || (route != _room && route != _closedRoom) ||
            message.Connection! != _connection)
        { return; }
        var envelope = message.ClientMessage!;
        var type = envelope.BodyCase;
        string? id = envelope.HasRequestId ? envelope.RequestId : null;
        bool scheduled = _scheduled.TryGetValue(message.OperationId, out var request);
        request ??= _pending;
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
            if (scheduled)
            { _scheduled.Remove(request.Id); service.Forget(request.Id); }
            else
            { ClearPending(); }
            if (request.Stage == "ResumeRoom" && type == ClientBody.RoomSnapshot)
            { _synchronized = true; _admission = null; }
        }

        if (!client.TrySend(message.Envelope.RoomEnvelope.Message))
        { client.Close(); return; }
        if (envelope.Error?.Code == "StaleConnection")
        {
            Log("stale-connection-rejected", LogLevel.Warn);
            EndConnection("stale-connection");
        }
        if (envelope.CommandResult?.Code == "SequenceConflict")
        { EndConnection("sequence-conflict"); }
        if (type == ClientBody.RoomLeft || (envelope.RoomStatus?.Status ?? envelope.RoomSnapshot?.Status) is "Closed" or "Faulted")
        {
            if (_room == route)
            { _closedRoom = _room; _room = null; _synchronized = false; }
        }
        // The Worker handles one input at a time. Release the next one as soon as its
        // predecessor settles here, independently of the client receiving either result.
        while (!_closing && _pending == null && _queued.TryDequeue(out var next))
        { Receive(next); }
    }

    private static bool Expected(string stage, ClientBody type) => type == ClientBody.Error || (stage, type) is
        ("RelayCommand", ClientBody.CommandResult) or ("LeaveRoom", ClientBody.RoomLeft) or ("GetRoom" or "ResumeRoom", ClientBody.RoomSnapshot);

    internal void Unavailable(ServerPeer peer)
    {
        if (_closing)
        { return; }
        if (_pending?.Peer == peer || (_room != null && Worker(_room) == peer))
        {
            if (_pending != null)
            { Error(_pending.RequestId, "OutcomeUnknown"); }
            Status("ServiceUnavailable");
            EndConnection("upstream-disconnected");
        }
    }

    internal void Draining() => Status("GatewayDraining");

    internal void CheckTimeout()
    {
        if (_closing)
        { return; }
        foreach (var input in _scheduled.Values)
        {
            if (service.Clock.GetElapsedTime(input.Since) < TimeSpan.FromSeconds(5))
            { continue; }
            Error(input.RequestId, "OutcomeUnknown");
            EndConnection("request-timeout");
            return;
        }
        if (_pending is { } pending && service.Clock.GetElapsedTime(pending.Since) >= TimeSpan.FromSeconds(5))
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
        foreach (var id in _scheduled.Keys)
        { service.Forget(id); }
        _scheduled.Clear();
        if (_admission.HasValue)
        {
            service.Send(service.Lobby, Guid.NewGuid(), new ServerEnvelope { AbandonMembership = new() { MembershipOperationId = WireUuid.Encode(_admission.Value), PlayerId = WireUuid.Encode(_player), Connection = _connection.ToWire() } });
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
        var error = new Error { Code = code };
        if (_room == null)
        { error.MatchNull = true; }
        else
        { error.Match = PublicMatch(_room); }
        Output(id, new ClientEnvelope { Error = error });
    }

    private void Status(string code)
    {
        var status = new ServiceStatus { Code = code };
        if (_room == null)
        { status.MatchNull = true; }
        else
        { status.Match = PublicMatch(_room); }
        Output(null, new ClientEnvelope { ServiceStatus = status });
    }

    private static MatchRef PublicMatch(RoomRoute route) => new() { ControlEpoch = WireUuid.Encode(route.ControlEpoch), RoomId = WireUuid.Encode(route.RoomId) };
    internal static ServerPeer Worker(RoomRoute route) => new(route.WorkerId, route.WorkerBootId, ServerRole.Game);

    private bool Output(string? id, ClientEnvelope envelope)
    {
        envelope.ProtocolVersion = MultiplayerCodec.Version;
        if (id != null)
        { envelope.RequestId = id; }
        if (client.TrySend(UnsafeByteOperations.UnsafeWrap(MultiplayerCodec.Encode(envelope, MessageDirection.ServerToClient))))
        { return true; }
        client.Close();
        return false;
    }
}
