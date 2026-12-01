using System;
using System.Collections.Generic;
using System.Linq;
using AiNative.Multiplayer.Protocol.Serialization;
using AiNative.Server.Configuration;
using AiNative.Server.Game;
using AiNative.Server.Lifecycle;
using AiNative.Server.Protocol.Messages;
using AiNative.Server.Protocol.Wire;
using ServerBody = AiNative.Server.Protocol.Wire.ServerEnvelope.BodyOneofCase;

namespace AiNative.Server.Lobby;

/// <summary>目录独占玩家预留与 Worker 选择。尚未确定结果的请求始终指向最初选定的进程。</summary>
internal sealed class LobbyDirectory(DeploymentConfiguration deployment, ServerBudgets budgets, SendWorkerMessage send,
    TimeProvider clock, Action retire) : ControlRole(send, clock, retire)
{
    private sealed class Worker(ServerPeer peer, ServiceConfiguration config)
    {
        internal ServerPeer Peer { get; } = peer;
        internal ServiceConfiguration Config { get; } = config;
        internal bool Draining;
        internal long? LostSince;
        internal long Reported;
        internal Guid? Reconciliation;
        internal Guid? InventoryOperation;
        internal readonly List<InventoryEntry> Inventory = new();
    }

    // 每位已知玩家只保留最新一次认领结果；新代次阻止旧认领和旧网关预留迟到后生效。
    private sealed record Claim(Guid Operation, ConnectionRoute Attempt, ConnectionRoute? Active,
        string Code, Guid? Membership, RoomRoute? Route);

    private sealed class Reservation(Guid id, Guid player, MembershipIntent intent, ServerMessage request, long now)
    {
        internal Guid Id { get; } = id;
        internal Guid Player { get; } = player;
        internal MembershipIntent Intent { get; } = intent.Clone();
        internal ServerPeer Caller { get; } = request.Source;
        internal Guid ReplyId { get; } = request.OperationId;
        internal Guid Allocation { get; } = Guid.NewGuid();
        internal Guid RoomId;
        internal Worker? Owner;
        internal RoomRoute? Route;
        internal string? Result;
        internal long Updated = now;
        internal Guid QueryId;
        internal ConnectionRoute OriginalConnection { get; } = request.Connection!;
        internal Guid? Abandoned;
        internal long? AbandonSent;
    }

    private bool _quiesced;
    internal void StopNewReservations() => _quiesced = true;

    private readonly int _maxClaims = deployment.Services.Single(service => service.Role == ServerRole.Auth).Budgets.MaxSessions;
    private readonly Dictionary<Guid, Claim> _claims = new();
    private readonly Dictionary<string, Worker> _workers = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ServerPeer> _subscribers = new(StringComparer.Ordinal);
    private readonly Dictionary<Guid, (Guid Membership, ServerPeer Gateway)> _envelopes = new();
    private readonly HashSet<Guid> _retiredPlayers = new();
    private readonly Dictionary<Guid, (Guid Player, string Code)> _idleDecisions = new();
    private readonly HashSet<Guid> _joinable = new();
    private readonly Dictionary<Guid, (RoomRoute Route, Guid Allocation, string Reason, long At, Guid[] Members)> _closed = new();
    private readonly HashSet<ServerPeer> _lost = new();
    private readonly Dictionary<Guid, Reservation> _operations = new();
    private readonly HashSet<Guid> _expired = new();
    private readonly Dictionary<Guid, Reservation> _members = new();
    private readonly Dictionary<Guid, Reservation> _allocations = new();
    private readonly Dictionary<Guid, Guid> _roomAllocations = new();
    private readonly Dictionary<Guid, RoomRoute> _rooms = new();

    internal override void Handle(ServerMessage message)
    {
        var p = message.Envelope;
        switch (message.Envelope.BodyCase)
        {
            case ServerBody.WorkerInventoryPage:
            case ServerBody.ReconcileWorker:
                Reconcile(message);
                break;
            case ServerBody.WorkerResumed:
                bool canResume = _workers.TryGetValue(message.Source.ServiceId, out var recovering) && recovering.Peer == message.Source &&
                    recovering.LostSince is long lost && !Elapsed(lost, 30) && recovering.Reconciliation == message.OperationId &&
                    message.OperationId == ServerUuid.Read(p.WorkerResumed.ReconciliationId);
                if (Send(message.Source, message.OperationId, new ServerEnvelope { WorkerResumeResult = new() { Code = canResume ? "Ok" : "Rejected" } }) && canResume)
                { recovering!.Reconciliation = null; recovering.LostSince = null; }
                break;
            case ServerBody.RegisterWorker:
                Register(message);
                break;
            case ServerBody.GatewayReadyQuery:
                var workers = _workers.Values.Where(w => !_quiesced && !w.Draining && w.LostSince == null)
                    .OrderBy(w => w.Peer.ServiceId, StringComparer.Ordinal)
                    .Select(w => new WorkerIdentity { WorkerId = w.Peer.ServiceId, WorkerBootId = WireUuid.Encode(w.Peer.BootId) }).ToArray();
                Send(message.Source, message.OperationId, new ServerEnvelope { GatewayReadyResult = new() { Nonce = p.GatewayReadyQuery.Nonce, Workers = new() { Items = { workers } } } });
                break;
            case ServerBody.AbandonMembership:
                {
                    var id = ServerUuid.Read(p.AbandonMembership.MembershipOperationId);
                    if (_operations.TryGetValue(id, out var op) && op.Caller == message.Source &&
                        op.Player == ServerUuid.Read(p.PlayerField!) && op.OriginalConnection == message.Connection!)
                    { MarkAbandoned(op); }
                    break;
                }
            case ServerBody.SeatAbandoned:
                {
                    Guid id = ServerUuid.Read(p.SeatAbandoned.MembershipOperationId);
                    if (_operations.TryGetValue(id, out var op) && op.Abandoned == message.OperationId &&
                        MatchesMember(op, message) && message.Connection! == op.OriginalConnection &&
                        p.ResultCode is "Ok" or "StaleConnection" or "RoomLost" or "NotRoomMember")
                    { op.Abandoned = null; op.AbandonSent = null; }
                    break;
                }
            case ServerBody.MembershipLeft:
                {
                    Guid id = ServerUuid.Read(p.MembershipLeft.MembershipOperationId);
                    if (_operations.TryGetValue(id, out var op) && MatchesMember(op, message) &&
                        _members.GetValueOrDefault(op.Player) == op)
                    {
                        _members.Remove(op.Player);
                        op.Result = "NotRoomMember";
                        op.Updated = Clock.GetTimestamp();
                    }
                    // 重复事实即使遇到已关闭房间或新关联也可确认，不解除别的席位。
                    Send(message.Source, message.OperationId, new ServerEnvelope { MembershipLeftAck = new() { MembershipOperationId = p.MembershipLeft.MembershipOperationId, PlayerId = p.MembershipLeft.PlayerId, Route = p.MembershipLeft.Route } });
                    break;
                }
            case ServerBody.ClaimSession:
                ClaimSession(message);
                break;
            case ServerBody.CapacityReport:
                if (Registered(message.Source, out var worker))
                {
                    long active = p.CapacityReport.ActiveThreads;
                    long reserved = p.CapacityReport.ReservedThreads;
                    int max = worker.Config.Budgets.MaxRoomThreads;
                    worker.Reported = Math.Min(active, max) + Math.Min(reserved, max);
                    worker.Draining |= p.CapacityReport.Draining;
                }
                break;
            case ServerBody.ControlHeartbeat:
                if (Registered(message.Source, out _))
                { Send(message.Source, message.OperationId, new ServerEnvelope { ControlHeartbeatResult = new() { Nonce = p.ControlHeartbeat.Nonce } }); }
                break;
            case ServerBody.ExpireIdleIdentity:
                ExpireIdentity(message);
                break;
            case ServerBody.ReserveMembership:
                Reserve(message);
                break;
            case ServerBody.ResolveMembership:
                Guid playerId = ServerUuid.Read(p.PlayerField!);
                _members.TryGetValue(playerId, out var member);
                bool committed = member?.Result == "Ok";
                ClaimReply(message, playerId, member == null || committed ? "Ok" : "Pending", committed ? member!.Id : null, committed ? member!.Route : null);
                break;
            case ServerBody.AllocationResult:
                AllocationResult(message);
                break;
            case ServerBody.MembershipResult:
                MembershipResult(message);
                break;
            case ServerBody.RoomClosed:
                Close(message.Room!, p.RoomClosed.Reason);
                break;
        }
    }

    private int MarkerCount => _envelopes.Count + _operations.Count + _expired.Count + _idleDecisions.Count + _retiredPlayers.Count + _lost.Count;

    private bool Registered(ServerPeer peer, out Worker worker) =>
        _workers.TryGetValue(peer.ServiceId, out worker!) && worker.Peer == peer && worker.LostSince == null;

    private void Register(ServerMessage message)
    {
        var peer = message.Source;
        var config = deployment.Services.Single(s => s.ServiceId == peer.ServiceId);
        var p = message.Envelope;
        bool matches = p.RegisterWorker.GameId == config.GameId &&
            p.RegisterWorker.GameVersion == config.GameVersion &&
            p.RegisterWorker.ConfigurationDigest == config.ConfigurationDigest &&
            p.RegisterWorker.MaxRoomThreads == config.Budgets.MaxRoomThreads;
        bool accepted = matches && !_lost.Contains(peer) &&
            (!_workers.ContainsKey(peer.ServiceId) || Registered(peer, out _));
        if (accepted)
        { _workers.TryAdd(peer.ServiceId, new Worker(peer, config)); }
        Send(peer, message.OperationId, new ServerEnvelope { RegisterWorkerResult = new() { Code = accepted ? "Ok" : "Rejected" } });
    }

    private void Reconcile(ServerMessage message)
    {
        if (!_workers.TryGetValue(message.Source.ServiceId, out var worker) || worker.Peer != message.Source ||
            worker.LostSince is not long since || Elapsed(since, 30))
        {
            Send(message.Source, message.OperationId, new ServerEnvelope { ReconcileWorkerResult = new() { Code = "Rejected" } });
            return;
        }
        var page = message.Envelope.WorkerInventoryPage;
        var final = message.Envelope.ReconcileWorker;
        long offset = page?.Offset ?? final.Offset;
        if (offset == 0)
        {
            worker.Inventory.Clear();
            worker.InventoryOperation = message.OperationId;
            worker.Reconciliation = null;
        }
        var rooms = (page?.Rooms ?? final.Rooms).Items;
        bool validPage = worker.InventoryOperation == message.OperationId && offset == worker.Inventory.Count &&
            rooms.Count <= worker.Config.Budgets.MaxRooms - worker.Inventory.Count;
        if (validPage)
        { worker.Inventory.AddRange(rooms); }
        if (validPage && message.Envelope.BodyCase == ServerBody.WorkerInventoryPage && rooms.Count > 0)
        {
            Send(message.Source, message.OperationId, new ServerEnvelope { WorkerInventoryPageResult = new() { NextOffset = worker.Inventory.Count } });
            return;
        }
        bool accepted = validPage && message.Envelope.BodyCase == ServerBody.ReconcileWorker && InventoryMatches(worker, message);
        if (accepted)
        {
            worker.Reconciliation = message.OperationId;
            worker.Draining |= final.Draining;
            worker.Reported = 0;
            foreach (var entry in worker.Inventory)
            {
                var route = InventoryRoute(message, entry);
                if (!entry.EndReasonNull)
                { Close(route, entry.EndReason); }
            }
        }
        worker.Inventory.Clear();
        worker.InventoryOperation = null;
        Send(message.Source, message.OperationId, new ServerEnvelope { ReconcileWorkerResult = new() { Code = accepted ? "Ok" : "Rejected" } });
    }

    private bool InventoryMatches(Worker worker, ServerMessage message)
    {
        var seen = new HashSet<Guid>();
        var allocations = new HashSet<Guid>();
        foreach (var entry in worker.Inventory)
        {
            var route = InventoryRoute(message, entry);
            Guid allocation = ServerUuid.Read(entry.AllocationId);
            if (!seen.Add(route.RoomId) || !allocations.Add(allocation))
            { return false; }
            if (_rooms.TryGetValue(route.RoomId, out var current))
            {
                if (current != route || _roomAllocations[route.RoomId] != allocation)
                { return false; }
            }
            else if (_allocations.TryGetValue(allocation, out var pending))
            {
                if (pending.RoomId != route.RoomId || pending.Owner != worker)
                { return false; }
            }
            else if (_closed.TryGetValue(route.RoomId, out var closed))
            {
                // 关闭事实与旧清单交错时，要求 Worker 重新提供清单。
                if (closed.Route != route || closed.Allocation != allocation ||
                    entry.EndReason != closed.Reason)
                { return false; }
            }
            else if (entry.EndReasonNull)
            { return false; }
        }
        return _rooms.Values.Where(r => r.WorkerId == worker.Peer.ServiceId && r.WorkerBootId == worker.Peer.BootId)
            .All(r => seen.Contains(r.RoomId));
    }

    private static RoomRoute InventoryRoute(ServerMessage message, InventoryEntry entry) =>
        new(message.ControlEpoch!.Value, ServerUuid.Read(entry.RoomId), message.Source.ServiceId, message.Source.BootId,
            ServerUuid.Read(entry.RoomIncarnation));

    private void ClaimSession(ServerMessage message)
    {
        Guid player = ServerUuid.Read(message.Envelope.PlayerField!);
        var candidate = message.Connection!;
        _claims.TryGetValue(player, out var previous);
        if (_retiredPlayers.Contains(player))
        { ClaimReply(message, player, "SessionExpired"); return; }
        if (previous == null && _claims.Count >= _maxClaims)
        { ClaimReply(message, player, "Busy"); return; }
        if (previous?.Operation == message.OperationId && previous.Attempt != candidate)
        { ClaimReply(message, player, "OperationConflict"); return; }
        if (previous != null && candidate.ConnectionGeneration <= previous.Attempt.ConnectionGeneration)
        {
            if (previous.Operation == message.OperationId && previous.Attempt == candidate)
            { ClaimReply(message, player, previous.Code, previous.Membership, previous.Route); }
            else
            { ClaimReply(message, player, "StaleConnection"); }
            return;
        }

        _members.TryGetValue(player, out var member);
        bool pending = member != null && member.Result == null;
        var claim = new Claim(message.OperationId, candidate, pending ? previous?.Active : candidate,
            pending ? "Pending" : "Ok", pending ? null : member?.Id, pending ? null : member?.Route);
        _claims[player] = claim;
        ClaimReply(message, player, claim.Code, claim.Membership, claim.Route);
    }

    private void ClaimReply(ServerMessage message, Guid playerId, string code, Guid? membershipOperationId = null, RoomRoute? route = null)
    {
        var body = new ResolveMembershipResultBody { PlayerId = WireUuid.Encode(playerId), Code = code };
        if (membershipOperationId.HasValue)
        { body.MembershipOperationId = WireUuid.Encode(membershipOperationId.Value); }
        else
        { body.MembershipOperationIdNull = true; }
        if (route != null)
        { body.Route = route.ToWire(); }
        else
        { body.RouteNull = true; }
        Send(message.Source, message.OperationId, new ServerEnvelope { ResolveMembershipResult = body });
    }

    // 和新入席共用目录的串行顺序，避免认证服务先读到空目录、随后误删刚入席玩家的凭证。
    private void ExpireIdentity(ServerMessage message)
    {
        Guid playerId = ServerUuid.Read(message.Envelope.PlayerField!);
        string code;
        if (_idleDecisions.TryGetValue(message.OperationId, out var prior))
        { code = prior.Player == playerId ? prior.Code : "OperationConflict"; }
        else if (MarkerCount + 2 > 10000)
        { code = "Busy"; Retire(); }
        else
        {
            code = _members.ContainsKey(playerId) ? "Busy" : "Ok";
            if (code == "Ok")
            { _retiredPlayers.Add(playerId); _claims.Remove(playerId); }
            _idleDecisions.Add(message.OperationId, (playerId, code));
        }
        Send(message.Source, message.OperationId, new ServerEnvelope { ExpireIdleIdentityResult = new() { PlayerId = WireUuid.Encode(playerId), Code = code } });
    }

    private void Reserve(ServerMessage message)
    {
        var p = message.Envelope;
        Guid id = ServerUuid.Read(p.ReserveMembership.MembershipOperationId);
        Guid player = ServerUuid.Read(p.PlayerField!);
        MembershipIntent intent = p.ReserveMembership.Intent;
        if (_retiredPlayers.Contains(player))
        { Reply(message.Source, message.OperationId, id, player, "SessionExpired", null); return; }
        if (!_claims.TryGetValue(player, out var claim) || claim.Active != message.Connection!)
        { Reply(message.Source, message.OperationId, id, player, "StaleConnection", null); return; }
        if (_quiesced && !_operations.ContainsKey(id) && !_expired.Contains(id) && !_envelopes.ContainsKey(message.OperationId))
        { Reply(message.Source, message.OperationId, id, player, "Busy", null); return; }
        if (_envelopes.TryGetValue(message.OperationId, out var prior))
        {
            if (prior.Membership != id || prior.Gateway != message.Source)
            { Reply(message.Source, message.OperationId, id, player, "OperationConflict", null); return; }
        }
        else
        {
            if (MarkerCount >= 10000)
            { Reply(message.Source, message.OperationId, id, player, "Busy", null); Retire(); return; }
            _envelopes.Add(message.OperationId, (id, message.Source));
        }
        if (_operations.TryGetValue(id, out var existing))
        {
            string code = existing.Player != player || !existing.Intent.Equals(intent)
                ? "OperationConflict" : existing.Result ?? "Pending";
            Reply(message.Source, message.OperationId, id, player, code, code == "Ok" ? existing.Route : null);
            return;
        }
        if (_expired.Contains(id))
        { Reply(message.Source, message.OperationId, id, player, "OperationExpired", null); return; }
        if (MarkerCount >= 10000)
        { Reply(message.Source, message.OperationId, id, player, "Busy", null); Retire(); return; }
        var op = new Reservation(id, player, intent, message, Clock.GetTimestamp());
        _operations.Add(id, op);
        if (_members.TryGetValue(player, out var current))
        { Finish(op, current.Result == "Ok" ? "AlreadyInRoom" : "Busy"); return; }
        if (_members.Values.Count(r => r.Result == null) >= 1024)
        { Finish(op, "Busy"); return; }
        if (intent.Join != null)
        {
            Guid room = ServerUuid.Read(intent.Join.RoomId);
            if (!_joinable.Contains(room) || !_rooms.TryGetValue(room, out var route))
            {
                bool formerMember = _closed.TryGetValue(room, out var summary) && summary.Reason == "RoomLost" &&
                    summary.Members.Contains(player);
                Finish(op, formerMember ? "RoomLost" : "RoomNotFound");
                return;
            }
            if (!_workers.TryGetValue(route.WorkerId, out var worker) || worker.LostSince != null)
            { Finish(op, "ControlUnavailable"); return; }
            op.Owner = worker;
            op.RoomId = room;
            op.Route = route;
        }
        else
        {
            if (_rooms.Count + _allocations.Count + _closed.Count >= budgets.MaxDirectoryEntries)
            { Finish(op, "Busy"); return; }
            op.Owner = SelectWorker(intent.Create.GameId, intent.Create.GameVersion);
            if (op.Owner == null)
            { Finish(op, "Busy"); return; }
            op.RoomId = Guid.NewGuid();
            _allocations.Add(op.Allocation, op);
        }
        _members.Add(player, op);
        Transmit(op, query: false);
    }

    private Worker? SelectWorker(string game, string version)
    {
        Worker? selected = null;
        decimal lowestLoad = decimal.MaxValue;
        foreach (Worker worker in _workers.Values.OrderBy(w => w.Peer.ServiceId, StringComparer.Ordinal))
        {
            if (worker.Draining || worker.LostSince != null || worker.Config.GameId != game || worker.Config.GameVersion != version)
            { continue; }
            int reserved = _allocations.Values.Count(op => op.Owner == worker);
            int active = _rooms.Values.Count(route => route.WorkerId == worker.Peer.ServiceId);
            long used = Math.Max(worker.Reported, active) + reserved;
            int archived = _closed.Values.Count(room => room.Route.WorkerId == worker.Peer.ServiceId && room.Route.WorkerBootId == worker.Peer.BootId);
            ServerBudgets limits = worker.Config.Budgets;
            if (used >= limits.MaxRoomThreads || used + archived >= limits.MaxRooms)
            { continue; }
            decimal load = (decimal)used / limits.MaxRoomThreads;
            if (load < lowestLoad)
            { lowestLoad = load; selected = worker; }
        }
        return selected;
    }

    private void Transmit(Reservation op, bool query)
    {
        Worker worker = op.Owner!;
        op.Updated = Clock.GetTimestamp();
        if (query && op.QueryId == Guid.Empty)
        { op.QueryId = Guid.NewGuid(); }
        if (op.Route == null)
        {
            if (query)
            { Send(worker.Peer, op.QueryId, new ServerEnvelope { QueryAllocation = new() { AllocationId = WireUuid.Encode(op.Allocation) } }); }
            else
            {
                Send(worker.Peer, op.Allocation, new ServerEnvelope
                {
                    AllocateRoom = new()
                    {
                        AllocationId = WireUuid.Encode(op.Allocation),
                        RoomId = WireUuid.Encode(op.RoomId),
                        GameId = worker.Config.GameId,
                        GameVersion = worker.Config.GameVersion,
                        ConfigurationDigest = worker.Config.ConfigurationDigest
                    }
                });
            }
        }
        else
        {
            var id = WireUuid.Encode(op.Id);
            var player = WireUuid.Encode(op.Player);
            var route = op.Route.ToWire();
            Send(worker.Peer, query ? op.QueryId : op.Id, query
                ? new ServerEnvelope { QueryMembership = new() { MembershipOperationId = id, PlayerId = player, Route = route } }
                : new ServerEnvelope { AdmitPlayer = new() { MembershipOperationId = id, PlayerId = player, Route = route } });
        }
    }

    private void AllocationResult(ServerMessage message)
    {
        var p = message.Envelope;
        Guid id = ServerUuid.Read(p.AllocationResult.AllocationId);
        if (!_allocations.TryGetValue(id, out var op) || (message.OperationId != id && message.OperationId != op.QueryId) || op.Owner!.Peer != message.Source)
        { return; }
        string code = p.ResultCode!;
        if (Uncertain(code) || (message.OperationId == op.QueryId && code is "Busy" or "OperationConflict"))
        { return; }
        if (code != "Ok")
        { _allocations.Remove(id); Finish(op, code); return; }
        RoomRoute route = message.Room!;
        if (route.RoomId != op.RoomId)
        { return; }
        _allocations.Remove(id);
        op.QueryId = Guid.Empty;
        op.Route = route;
        _rooms.Add(route.RoomId, route);
        _roomAllocations.Add(route.RoomId, id);
        // 创建者入席成功后才开放 Join，防止另一玩家抢到第一个席位。
        Transmit(op, query: false);
    }

    private static bool MatchesMember(Reservation op, ServerMessage message) =>
        op.Owner?.Peer == message.Source && op.Player == ServerUuid.Read(message.Envelope.PlayerField!) &&
        op.Route == message.Room;

    private void MarkAbandoned(Reservation op)
    {
        if (_members.GetValueOrDefault(op.Player) != op || op.Abandoned.HasValue)
        { return; }
        op.Abandoned = Guid.NewGuid();
        if (op.Result == "Ok")
        { SendAbandon(op); }
    }

    private void SendAbandon(Reservation op)
    {
        var connection = op.OriginalConnection;
        op.AbandonSent = Clock.GetTimestamp();
        Send(op.Owner!.Peer, op.Abandoned!.Value, new ServerEnvelope
        {
            AbandonSeat = new()
            {
                MembershipOperationId = WireUuid.Encode(op.Id),
                PlayerId = WireUuid.Encode(op.Player),
                Route = op.Route!.ToWire(),
                Connection = connection.ToWire()
            }
        });
    }

    private void MembershipResult(ServerMessage message)
    {
        var p = message.Envelope;
        Guid id = ServerUuid.Read(p.MembershipResult.MembershipOperationId);
        if (!_operations.TryGetValue(id, out var op) || (message.OperationId != id && message.OperationId != op.QueryId) || op.Result != null ||
            op.Owner!.Peer != message.Source || op.Player != ServerUuid.Read(p.PlayerField!) ||
            op.Route != message.Room!)
        { return; }
        string code = p.ResultCode!;
        if (Uncertain(code) || (message.OperationId == op.QueryId && code is "Busy" or "OperationConflict"))
        { return; }
        if (code == "Ok")
        { _joinable.Add(op.RoomId); }
        Finish(op, code);
        if (code == "Ok" && op.Abandoned.HasValue)
        { SendAbandon(op); }
    }

    private static bool Uncertain(string code) => code is "Pending" or "OutcomeUnknown" or "ControlUnavailable" or "ServiceUnavailable";

    private void Finish(Reservation op, string code)
    {
        op.Result = code;
        op.Updated = Clock.GetTimestamp();
        if (code != "Ok" && _members.GetValueOrDefault(op.Player) == op)
        { _members.Remove(op.Player); }
        Reply(op.Caller, op.ReplyId, op.Id, op.Player, code, code == "Ok" ? op.Route : null);
    }

    private void Reply(ServerPeer peer, Guid envelope, Guid membershipOperationId, Guid playerId, string code, RoomRoute? route)
    {
        var body = new ReserveMembershipResultBody { Code = code, PlayerId = WireUuid.Encode(playerId), MembershipOperationId = WireUuid.Encode(membershipOperationId) };
        if (route == null)
        { body.RouteNull = true; }
        else
        { body.Route = route.ToWire(); }
        Send(peer, envelope, new ServerEnvelope { ReserveMembershipResult = body });
    }

    private void Close(RoomRoute route, string reason)
    {
        var members = _members.Values.Where(r => r.Route == route ||
            (r.Route == null && r.RoomId == route.RoomId && r.Owner?.Peer.BootId == route.WorkerBootId)).ToArray();
        if (_rooms.GetValueOrDefault(route.RoomId) == route)
        {
            _rooms.Remove(route.RoomId);
            _roomAllocations.Remove(route.RoomId, out var allocation);
            _joinable.Remove(route.RoomId);
            var admitted = members.Where(member => member.Result == "Ok").Select(member => member.Player).ToArray();
            _closed[route.RoomId] = (route, allocation, reason, Clock.GetTimestamp(), admitted);
        }
        foreach (var op in members)
        {
            _allocations.Remove(op.Allocation);
            if (op.Result == null)
            { Finish(op, "RoomLost"); }
            else
            {
                _members.Remove(op.Player);
                op.Result = "RoomLost";
                op.Updated = Clock.GetTimestamp();
            }
        }
    }

    internal override void Connected(ServerPeer peer)
    {
        if (peer.Role is ServerRole.Auth or ServerRole.Gateway)
        { _subscribers[peer.ServiceId] = peer; }
    }

    internal override void Disconnected(ServerPeer peer)
    {
        if (_subscribers.GetValueOrDefault(peer.ServiceId) == peer)
        { _subscribers.Remove(peer.ServiceId); }
        if (peer.Role == ServerRole.Gateway)
        {
            foreach (var op in _members.Values.Where(member => member.Caller == peer))
            { MarkAbandoned(op); }
        }
        if (_workers.TryGetValue(peer.ServiceId, out var worker) && worker.Peer == peer)
        {
            worker.LostSince ??= Clock.GetTimestamp();
            worker.Reconciliation = null;
            worker.InventoryOperation = null;
            worker.Inventory.Clear();
        }
    }

    internal override void Maintain()
    {
        foreach (var member in _members.Values.Where(o => o.Result == "Ok" && o.Owner?.LostSince == null && o.Abandoned.HasValue && o.AbandonSent is long at && Elapsed(at, 5)))
        { SendAbandon(member); }
        foreach (var item in _closed.Where(p => Elapsed(p.Value.At, 120)).ToArray())
        { _closed.Remove(item.Key); }
        foreach (var op in _members.Values.Where(o => o.Result == null && o.Owner?.LostSince == null && Elapsed(o.Updated, 5)).ToArray())
        { Transmit(op, query: true); }
        foreach (var worker in _workers.Values.Where(w => w.LostSince is long time && Elapsed(time, 30)).ToArray())
        {
            if (MarkerCount >= 10000)
            { Retire(); return; }
            _workers.Remove(worker.Peer.ServiceId);
            _lost.Add(worker.Peer);
            foreach (var route in _rooms.Values.Where(r => r.WorkerBootId == worker.Peer.BootId && r.WorkerId == worker.Peer.ServiceId).ToArray())
            { Close(route, "RoomLost"); }
            foreach (var pending in _members.Values.Where(r => r.Owner == worker).ToArray())
            { _allocations.Remove(pending.Allocation); Finish(pending, "RoomLost"); }
            foreach (var subscriber in _subscribers.Values)
            {
                Send(subscriber, Guid.NewGuid(), new ServerEnvelope { WorkerClosed = new() { WorkerId = worker.Peer.ServiceId, WorkerBootId = WireUuid.Encode(worker.Peer.BootId), Reason = "RoomLost" } });
            }
            if (MarkerCount >= 10000)
            { Retire(); return; }
        }
        foreach (var op in _operations.Values.Where(o => o.Result != null && _members.GetValueOrDefault(o.Player) != o && Elapsed(o.Updated, 120)).ToArray())
        { _expired.Add(op.Id); _operations.Remove(op.Id); }
    }
}
