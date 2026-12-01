using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AiNative.Server.Configuration;
using AiNative.Server.Game;
using AiNative.Server.Lifecycle;
using AiNative.Server.Protocol.Messages;

namespace AiNative.Server.Auth;

/// <summary>身份和每位玩家的绑定状态在本进程串行推进。Worker 确认后才提交候选连接。</summary>
internal sealed class AuthSessions(Guid epoch, ServerPeer lobby, ServerBudgets budgets, SendWorkerMessage send,
    TimeProvider clock, Action retire) : ControlRole(send, clock, retire)
{
    private sealed class Session(Guid player, long now)
    {
        internal Guid Player { get; } = player;
        internal ConnectionRoute? Current;
        internal long Generation;
        internal Operation? Pending;
        internal long LastUse = now;
        internal Guid? IdleQuery;
        internal bool Retiring;
        internal long IdleSent;
    }

    private enum BindingAttempt { AwaitingReply, LinkUnavailable, OutcomeUnknown }

    private sealed class Operation(ServerMessage request, ConnectionRoute input, string? tokenDigest, RoomRoute? requested, long now)
    {
        internal Guid Id { get; } = request.OperationId;
        internal ServerPeer Gateway { get; } = request.Source;
        internal bool Login { get; } = request.Type == "Authenticate";
        internal Guid? RequestedPlayer { get; } = request.Type == "PrepareBinding" ? request.Payload.GetProperty("playerId").GetGuid() : null;
        internal ConnectionRoute Input { get; } = input;
        internal string? TokenDigest { get; } = tokenDigest;
        internal RoomRoute? Requested { get; } = requested;
        internal Session? Session;
        internal ConnectionRoute Candidate = input;
        internal RoomRoute? Binding;
        internal long Started { get; } = now;
        internal BindingAttempt Attempt;
        internal string? Result;
        internal long Updated = now;
    }

    private readonly byte[] _issuerKey = RandomNumberGenerator.GetBytes(32);
    private readonly Dictionary<string, Session> _tokens = new(StringComparer.Ordinal);
    private readonly Dictionary<Guid, Session> _players = new();
    private readonly Dictionary<Guid, Operation> _operations = new();
    private readonly HashSet<Guid> _expired = new();

    private string Token(Guid player) => epoch.ToString("D") + "." +
        Convert.ToHexString(HMACSHA256.HashData(_issuerKey, player.ToByteArray()));
    private static string Digest(string token) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    internal override void Handle(ServerMessage message)
    {
        switch (message.Type)
        {
            case "Authenticate":
            case "PrepareBinding":
                Begin(message);
                break;
            case "ResolveMembershipResult" when message.Source == lobby:
                Resolved(message);
                break;
            case "WorkerClosed" when message.Source == lobby:
                foreach (var op in _operations.Values.Where(o => o.Result == null && o.Binding != null &&
                    o.Binding.WorkerId == message.Payload.GetProperty("workerId").GetString() &&
                    o.Binding.WorkerBootId == message.Payload.GetProperty("workerBootId").GetGuid()))
                { Finish(op, "RoomLost"); }
                break;
            case "ExpireIdleIdentityResult" when message.Source == lobby:
                ExpirationResult(message);
                break;
            case "BindingResult":
                Bound(message);
                break;
        }
    }

    private void Begin(ServerMessage message)
    {
        JsonElement p = message.Payload;
        bool login = message.Type == "Authenticate";
        var input = ConnectionRoute.Read(p.GetProperty("connection"));
        RoomRoute? requested = login ? null : RoomRoute.Read(p.GetProperty("route"));
        string? token = login ? p.GetProperty("resumeToken").GetString() : null;
        string? digest = token == null ? null : Digest(token);
        var op = new Operation(message, input, digest, requested, Clock.GetTimestamp());
        if (_operations.TryGetValue(op.Id, out var previous))
        {
            if (op.Gateway != previous.Gateway || op.Login != previous.Login || op.Input != previous.Input ||
                op.RequestedPlayer != previous.RequestedPlayer || op.TokenDigest != previous.TokenDigest || op.Requested != previous.Requested)
            { Reply(op, "OperationConflict"); }
            else if (previous.Result == "Ok" && previous.Session?.Current != previous.Candidate)
            { Reply(previous, "StaleConnection"); }
            else
            { Reply(previous, previous.Result ?? "Pending"); }
            return;
        }
        if (_expired.Contains(op.Id))
        { Reply(op, "OperationExpired"); return; }
        if (_operations.Count + _expired.Count >= 10000)
        { Reply(op, "Busy"); Retire(); return; }
        _operations.Add(op.Id, op);
        if (_players.Values.Count(s => s.Pending != null || s.IdleQuery != null) >= 1024)
        { Finish(op, "Busy"); return; }
        Session? session;
        if (!login)
        {
            if (!_players.TryGetValue(op.RequestedPlayer!.Value, out session) || input != session.Current)
            { Finish(op, "StaleConnection"); return; }
        }
        else if (input.ConnectionGeneration != 0)
        { Finish(op, "StaleConnection"); return; }
        else if (token == null)
        {
            if (_players.Count >= budgets.MaxSessions)
            { Finish(op, "Busy"); return; }
            session = new Session(Guid.NewGuid(), Clock.GetTimestamp());
            _players.Add(session.Player, session);
            _tokens.Add(Digest(Token(session.Player)), session);
        }
        else if (!_tokens.TryGetValue(digest!, out session))
        {
            bool oldEpoch = token.Length > 36 && token[36] == '.' &&
                Guid.TryParseExact(token[..36], "D", out Guid supplied) && supplied != epoch;
            Finish(op, oldEpoch ? "SessionExpired" : "InvalidResumeToken");
            return;
        }
        if (session.Pending != null || session.Retiring)
        { Finish(op, "Busy"); return; }
        op.Session = session;
        session.Pending = op;
        session.IdleQuery = null;
        session.LastUse = Clock.GetTimestamp();
        if (login)
        { op.Candidate = input with { ConnectionGeneration = checked(++session.Generation) }; }
        Query(op);
    }

    private void Query(Operation op)
    {
        op.Updated = Clock.GetTimestamp();
        if (op.Binding == null && op.Login)
        {
            Send(lobby, "ClaimSession", op.Id, new { playerId = op.Session!.Player, connection = Wire(op.Candidate) });
        }
        else if (op.Binding == null)
        { Send(lobby, "ResolveMembership", op.Id, new { playerId = op.Session!.Player }); }
        else if (!Send(new ServerPeer(op.Binding.WorkerId, op.Binding.WorkerBootId, ServerRole.Game),
            "BindPlayer", op.Id, new { playerId = op.Session!.Player, route = op.Binding, connection = Wire(op.Candidate) }))
        { BindingUnavailable(op); }
    }

    private void Resolved(ServerMessage message)
    {
        JsonElement p = message.Payload;
        Guid player = p.GetProperty("playerId").GetGuid();
        string code = p.GetProperty("code").GetString()!;
        RoomRoute? route = p.GetProperty("route").ValueKind == JsonValueKind.Null ? null : RoomRoute.Read(p.GetProperty("route"));
        if (!_players.TryGetValue(player, out var session))
        { return; }
        if (session.IdleQuery == message.OperationId)
        {
            if (session.Retiring)
            { return; }
            if (code == "Ok" && route == null)
            {
                session.Retiring = true;
                session.IdleSent = Clock.GetTimestamp();
                Send(lobby, "ExpireIdleIdentity", session.IdleQuery.Value, new { playerId = player });
            }
            else
            {
                session.IdleQuery = null;
                session.LastUse = Clock.GetTimestamp();
            }
            return;
        }
        var op = session.Pending;
        if (op == null || op.Id != message.OperationId)
        { return; }
        if (op.Binding != null)
        {
            if (code == "Ok" && route != op.Binding)
            { Finish(op, "RoomLost"); }
            return;
        }
        if (code != "Ok")
        { Finish(op, code == "Pending" ? "Busy" : code); return; }
        if (!op.Login && route != op.Requested)
        { Finish(op, "NotRoomMember"); return; }
        if (route == null)
        { Finish(op, "Ok"); return; }
        op.Binding = route;
        Query(op);
    }

    private void Bound(ServerMessage message)
    {
        JsonElement p = message.Payload;
        if (!_operations.TryGetValue(message.OperationId, out var op) || op.Result != null ||
            op.Binding == null || op.Binding.WorkerId != message.Source.ServiceId || op.Binding.WorkerBootId != message.Source.BootId ||
            op.Binding != RoomRoute.Read(p.GetProperty("route")) || op.Session?.Player != p.GetProperty("playerId").GetGuid() ||
            op.Candidate != ConnectionRoute.Read(p.GetProperty("connection")))
        { return; }
        string code = p.GetProperty("code").GetString()!;
        if (code is "Pending" or "OutcomeUnknown" or "ControlUnavailable")
        { op.Attempt = BindingAttempt.OutcomeUnknown; return; }
        if (code == "ServiceUnavailable")
        { BindingUnavailable(op); return; }
        Finish(op, code);
    }

    private void BindingUnavailable(Operation op)
    {
        // 本次没进入房间，不能据此推断先前丢失的绑定回包。
        if (op.Attempt == BindingAttempt.OutcomeUnknown)
        { return; }
        if (Elapsed(op.Started, 3))
        { Finish(op, "ServiceUnavailable"); return; }
        op.Attempt = BindingAttempt.LinkUnavailable;
    }

    private void Finish(Operation op, string code)
    {
        op.Result = code;
        op.Updated = Clock.GetTimestamp();
        var previous = op.Session?.Current;
        if (op.Session != null)
        {
            op.Session.Pending = null;
            op.Session.LastUse = op.Updated;
            if (code == "Ok")
            { op.Session.Current = op.Candidate; }
        }
        Reply(op, code);
        if (code == "Ok" && op.Login && previous != null && previous != op.Candidate)
        {
            var oldGateway = new ServerPeer(previous.GatewayId, previous.GatewayBootId, ServerRole.Gateway);
            Send(oldGateway, "SessionReplaced", op.Id, new { playerId = op.Session!.Player, connection = Wire(previous) });
        }
    }

    private static object Wire(ConnectionRoute route) => new
    {
        route.GatewayId,
        route.GatewayBootId,
        route.ConnectionId,
        connectionGeneration = route.ConnectionGeneration.ToString(CultureInfo.InvariantCulture)
    };

    private void Reply(Operation op, string code)
    {
        if (op.Login)
        {
            bool ok = code == "Ok";
            Send(op.Gateway, "AuthenticateResult", op.Id, new
            {
                code,
                connection = Wire(ok ? op.Candidate : op.Input),
                playerId = ok ? (Guid?)op.Session!.Player : null,
                resumeToken = ok ? Token(op.Session!.Player) : null,
                route = ok ? op.Binding : null,
                activeMatch = ok && op.Binding != null ? new { op.Binding.ControlEpoch, op.Binding.RoomId } : null
            });
        }
        else
        {
            Send(op.Gateway, "PrepareBindingResult", op.Id, new
            { code, playerId = op.RequestedPlayer, route = op.Requested, connection = Wire(op.Input) });
        }
    }

    private void ExpirationResult(ServerMessage message)
    {
        Guid player = message.Payload.GetProperty("playerId").GetGuid();
        if (!_players.TryGetValue(player, out var session) || session.IdleQuery != message.OperationId || !session.Retiring)
        { return; }
        session.IdleQuery = null;
        session.Retiring = false;
        if (message.Payload.GetProperty("code").GetString() == "Ok")
        {
            _players.Remove(player);
            _tokens.Remove(Digest(Token(player)));
        }
        else
        { session.LastUse = Clock.GetTimestamp(); }
    }

    internal override void Maintain()
    {
        foreach (var op in _operations.Values.ToArray())
        {
            if (op.Result == null && op.Attempt == BindingAttempt.LinkUnavailable)
            {
                op.Attempt = BindingAttempt.AwaitingReply;
                Query(op);
            }
            else if (op.Result == null && Elapsed(op.Updated, 5))
            {
                if (op.Binding != null)
                {
                    op.Attempt = BindingAttempt.OutcomeUnknown;
                    Send(lobby, "ResolveMembership", op.Id, new { playerId = op.Session!.Player });
                }
                Query(op);
            }
            else if (op.Result != null && Elapsed(op.Updated, 120))
            { _operations.Remove(op.Id); _expired.Add(op.Id); }
        }
        int available = 1024 - _players.Values.Count(s => s.Pending != null || s.IdleQuery != null);
        foreach (var session in _players.Values.Where(s => s.Pending == null && Elapsed(s.LastUse, 300)))
        {
            if (session.IdleQuery != null && !Elapsed(session.IdleSent, 5))
            { continue; }
            if (session.IdleQuery == null)
            {
                if (available <= 0)
                { continue; }
                available--;
                session.IdleQuery = Guid.NewGuid();
            }
            session.IdleSent = Clock.GetTimestamp();
            Send(lobby, session.Retiring ? "ExpireIdleIdentity" : "ResolveMembership", session.IdleQuery.Value, new { playerId = session.Player });
        }
    }
}
