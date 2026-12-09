using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using AiNative.Server.Game;
using AiNative.Server.Protocol.Messages;

namespace AiNative.Server.Rooms;

public sealed record RoomAllocation(string Code, RoomRoute? Route = null);
public sealed record RoomAdmission(string Code, int? Seat = null);
public sealed record ClosedRoom(RoomRoute Route, RoomFrame Summary, IReadOnlyList<PlayerBinding> Bindings)
{
    internal WorkerRoom? Source { get; init; }
    internal TaskCompletionSource Published { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
}

/// <summary>单个 Worker boot 的控制操作台账。只在线程真实退出后发布关闭和归还线程名额。</summary>
public sealed class RoomDirectory : IAsyncDisposable
{
    private sealed record AllocationBody(Guid RoomId, string GameId, string Version, string Digest);
    private sealed record Allocation(AllocationBody? Body, RoomAllocation Result);
    private sealed record Membership(Guid Player, RoomRoute Route, RoomAdmission Result);
    private sealed class RoomEntry(Guid allocationId, RoomRoute route, WorkerRoom room)
    {
        public Guid AllocationId { get; } = allocationId;
        public RoomRoute Route { get; } = route;
        public WorkerRoom Room { get; } = room;
        public Dictionary<Guid, Guid> Members { get; } = new(2);
        public Dictionary<Guid, Guid> Departures { get; } = new();
        public Task Reaped { get; set; } = Task.CompletedTask;
    }
    private sealed record Archive(Guid Allocation, string Reason, RoomRoute Route, IReadOnlyDictionary<Guid, ClosedMember> Members, Task Published);

    private readonly SemaphoreSlim _gate = new(1);
    private readonly Guid _epoch;
    private readonly string _worker;
    private readonly Guid _boot;
    private readonly string _game;
    private readonly string _version;
    private readonly string _digest;
    private readonly int _threads;
    private readonly int _rooms;
    private readonly int _operationBudget;
    private readonly Func<RoomRoute, WorkerRoom> _create;
    private readonly TimeProvider _clock;
    private readonly Dictionary<Guid, RoomEntry> _active = new();
    private readonly Dictionary<Guid, Task<RoomAllocation>> _starting = new();
    private readonly HashSet<Guid> _reservedRooms = new();
    private readonly Dictionary<Guid, Archive> _closed = new();
    private readonly Dictionary<Guid, Allocation> _allocations = new();
    private readonly Dictionary<Guid, Membership> _memberships = new();
    private readonly Dictionary<Guid, Task<RoomAdmission>> _pendingAdmissions = new();
    private readonly HashSet<Guid> _expiredAllocations = new();
    // 每个曾发布的 roomId 对应唯一成功分配，索引大小受不可回收的 allocation 操作预算约束。
    private readonly HashSet<Guid> _retiredRoomIds = new();
    private readonly HashSet<Guid> _expiredMemberships = new();
    private enum Retention { Allocation, Membership, Room }
    private readonly Queue<(long Since, Retention Kind, Guid Id)> _retention = new();
    private readonly Channel<ClosedRoom> _events;
    private bool _controlAvailable = true;
    private volatile bool _draining;
    private readonly TaskCompletionSource _retirementRequested = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public Task RetirementRequested => _retirementRequested.Task;
    private readonly TaskCompletionSource _drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public Task RoomsDrained => _drained.Task;
    private bool _stopping;

    public RoomDirectory(Guid controlEpoch, string workerId, Guid workerBootId, string gameId,
        string gameVersion, string configurationDigest, int maxRoomThreads, Func<RoomRoute, WorkerRoom> createRoom,
        TimeProvider? clock = null, int operationBudget = 10000, int maxRooms = 100)
    {
        if (maxRoomThreads < 1 || maxRoomThreads > maxRooms)
        { throw new ArgumentOutOfRangeException(nameof(maxRoomThreads)); }
        if (operationBudget is < 1 or > 10000)
        { throw new ArgumentOutOfRangeException(nameof(operationBudget)); }
        ArgumentNullException.ThrowIfNull(createRoom);
        _epoch = controlEpoch;
        _worker = workerId;
        _boot = workerBootId;
        _game = gameId;
        _version = gameVersion;
        _digest = configurationDigest;
        _threads = maxRoomThreads;
        _rooms = maxRooms;
        _operationBudget = operationBudget;
        _create = createRoom;
        _clock = clock ?? TimeProvider.System;
        _events = Channel.CreateBounded<ClosedRoom>(maxRooms);
    }

    public ChannelReader<ClosedRoom> ClosedRooms => _events.Reader;
    public bool IsDraining => _draining;

    private void Expire()
    {
        while (_retention.TryPeek(out var item) && _clock.GetElapsedTime(item.Since) >= TimeSpan.FromSeconds(120))
        {
            _retention.Dequeue();
            switch (item.Kind)
            {
                case Retention.Allocation:
                    _allocations.Remove(item.Id);
                    _expiredAllocations.Add(item.Id);
                    break;
                case Retention.Membership:
                    _memberships.Remove(item.Id);
                    _expiredMemberships.Add(item.Id);
                    break;
                case Retention.Room:
                    _closed.Remove(item.Id);
                    _retiredRoomIds.Add(item.Id);
                    break;
            }
        }
    }

    private bool ReserveOperation()
    {
        int used = _allocations.Count + _memberships.Count + _expiredAllocations.Count + _expiredMemberships.Count;
        if (used + 1 >= _operationBudget)
        {
            _draining = true;
            _retirementRequested.TrySetResult();
        }
        return used < _operationBudget;
    }

    public Task<RoomAllocation> AllocateAsync(Guid allocationId, Guid roomId, string gameId,
        string gameVersion, string configurationDigest) =>
        AllocationAsync(allocationId, new AllocationBody(roomId, gameId, gameVersion, configurationDigest));

    public Task<RoomAllocation> QueryAllocationAsync(Guid allocationId) => AllocationAsync(allocationId, null);

    private async Task<RoomAllocation> AllocationAsync(Guid id, AllocationBody? body)
    {
        Task<RoomAllocation> response;
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            Expire();
            if (_expiredAllocations.Contains(id))
            { return new("OperationExpired"); }
            if (_allocations.TryGetValue(id, out var previous))
            {
                if (body != null && previous.Body != null && body != previous.Body)
                { return new("OperationConflict"); }
                if (!_starting.TryGetValue(id, out response!))
                { return body == null && previous.Result.Code == "Busy" ? new("NotAllocated") : previous.Result; }
            }
            else
            {
                if (!_controlAvailable)
                { return new("ControlUnavailable"); }
                bool wasDraining = _draining;
                if (!ReserveOperation())
                { return new("Busy"); }

                int occupied = _active.Count + _reservedRooms.Count;
                string? refusal = null;
                if (body == null)
                { refusal = "NotAllocated"; }
                else if (wasDraining || _stopping || occupied >= _threads || occupied + _closed.Count >= _rooms ||
                    occupied + _events.Reader.Count >= _rooms || _starting.Count + _pendingAdmissions.Count >= 1024)
                { refusal = "Busy"; }
                else if (body.GameId != _game || body.Version != _version || body.Digest != _digest ||
                    _reservedRooms.Contains(body.RoomId) || _active.ContainsKey(body.RoomId) || _closed.ContainsKey(body.RoomId) ||
                    _retiredRoomIds.Contains(body.RoomId))
                { refusal = "Rejected"; }
                if (refusal != null)
                {
                    var result = new RoomAllocation(refusal);
                    _allocations.Add(id, new Allocation(body, result));
                    Retain(Retention.Allocation, id);
                    return result;
                }
                var route = new RoomRoute(_epoch, body!.RoomId, _worker, _boot, Guid.NewGuid());
                _reservedRooms.Add(route.RoomId);
                _allocations.Add(id, new Allocation(body, new("Pending")));
                response = Task.Run(() => StartRoomAsync(id, route));
                _starting.Add(id, response);
            }
        }
        finally { _gate.Release(); }
        return await response.ConfigureAwait(false);
    }

    private async Task<RoomAllocation> StartRoomAsync(Guid id, RoomRoute route)
    {
        WorkerRoom? room = null;
        try
        {
            room = _create(route);
            await room.Started.ConfigureAwait(false);
        }
        catch
        {
            if (room != null)
            {
                try
                { await room.StopAsync().ConfigureAwait(false); }
                catch { /* Started 和 Completion 均可能报告同一个启动故障。 */ }
            }
            room = null;
        }

        Task gateApplied = Task.CompletedTask;
        RoomAllocation result;
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            _starting.Remove(id);
            _reservedRooms.Remove(route.RoomId);
            if (room == null)
            {
                result = new("Rejected");
                Retain(Retention.Allocation, id);
            }
            else
            {
                var entry = new RoomEntry(id, route, room);
                if (!_controlAvailable)
                {
                    // 此时尚无任何成员。先投递门禁，保证所有后到入席/玩法请求排在门禁之后。
                    gateApplied = SetRoomGateAsync(room, false);
                }
                _active.Add(route.RoomId, entry);
                entry.Reaped = ReapAsync(entry);
                result = new("Ok", route);
            }
            _allocations[id] = _allocations[id] with { Result = result };
            CheckDrained();
        }
        finally { _gate.Release(); }
        await gateApplied.ConfigureAwait(false);
        return result;
    }

    private string? RouteError(RoomRoute route)
    {
        if (route.ControlEpoch != _epoch || route.WorkerBootId != _boot || route.WorkerId != _worker)
        { return "StaleRoute"; }
        if (_active.TryGetValue(route.RoomId, out var entry))
        { return entry.Route == route ? null : "StaleRoute"; }
        if (_closed.TryGetValue(route.RoomId, out var archive))
        { return archive.Route == route ? "RoomLost" : "StaleRoute"; }
        return "RoomNotFound";
    }

    public async Task<WorkerRoom> ResolveAsync(RoomRoute route)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            Expire();
            if (RouteError(route) is string error)
            { throw new RoomAdmissionException(error); }
            return _active[route.RoomId].Room;
        }
        finally { _gate.Release(); }
    }

    internal async Task<Guid> MemberOperationAsync(RoomRoute route, Guid player)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (RouteError(route) is string error)
            { throw new RoomAdmissionException(error); }
            var room = _active[route.RoomId];
            if (!room.Members.TryGetValue(player, out Guid membership) &&
                !(room.Departures.TryGetValue(player, out membership) && _memberships.ContainsKey(membership)))
            { throw new RoomAdmissionException("NotRoomMember"); }
            return membership;
        }
        finally { _gate.Release(); }
    }

    internal async Task ConfirmDepartureAsync(RoomRoute route, Guid player, Guid membership)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (RouteError(route) == null && _active[route.RoomId] is var room &&
                room.Members.TryGetValue(player, out var current) && current == membership)
            {
                room.Members.Remove(player);
                room.Departures[player] = membership;
                _memberships[membership] = _memberships[membership] with { Result = new("NotAdmitted") };
                Retain(Retention.Membership, membership);
            }
        }
        finally { _gate.Release(); }
    }

    public Task<RoomAdmission> AdmitAsync(Guid operationId, Guid playerId, RoomRoute route) =>
        MembershipAsync(operationId, playerId, route, false);

    public Task<RoomAdmission> QueryMembershipAsync(Guid operationId, Guid playerId, RoomRoute route) =>
        MembershipAsync(operationId, playerId, route, true);

    private async Task<RoomAdmission> MembershipAsync(Guid id, Guid player, RoomRoute route, bool query)
    {
        Task<RoomAdmission> response;
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            Expire();
            if (_expiredMemberships.Contains(id))
            { return new("OperationExpired"); }
            if (_memberships.TryGetValue(id, out var previous))
            {
                if (previous.Player != player || previous.Route != route)
                { return new("OperationConflict"); }
                if (!_pendingAdmissions.TryGetValue(id, out response!))
                { return query && previous.Result.Code == "Busy" ? new("NotAdmitted") : previous.Result; }
            }
            else
            {
                if (RouteError(route) is string error)
                { return new(error); }
                if (!_controlAvailable)
                { return new("ControlUnavailable"); }
                if (_stopping || _starting.Count + _pendingAdmissions.Count >= 1024 || !ReserveOperation())
                { return new("Busy"); }
                var entry = _active[route.RoomId];
                if (query || entry.Members.ContainsKey(player))
                {
                    var refusal = new RoomAdmission(query ? "NotAdmitted" : "AlreadyInRoom");
                    _memberships.Add(id, new Membership(player, route, refusal));
                    Retain(Retention.Membership, id);
                    return refusal;
                }
                entry.Members.Add(player, id);
                _memberships.Add(id, new Membership(player, route, new("Pending")));
                response = CompleteAdmissionAsync(id, player, entry);
                _pendingAdmissions.Add(id, response);
            }
        }
        finally { _gate.Release(); }
        return await response.ConfigureAwait(false);
    }

    private async Task<RoomAdmission> CompleteAdmissionAsync(Guid id, Guid player, RoomEntry entry)
    {
        RoomAdmission result;
        try
        {
            var state = await entry.Room.AdmitAsync(player).ConfigureAwait(false);
            result = state.Status is "Closed" or "Faulted" ? new("RoomLost") : new("Ok", state.Seat);
        }
        catch (RoomAdmissionException denied)
        { result = new(denied.Code); }
        catch (Exception)
        { result = new("OutcomeUnknown"); }

        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            _pendingAdmissions.Remove(id);
            // 关闭处理可能先取得目录所有权，并已把预留操作终止为 RoomLost。
            if (!_active.TryGetValue(entry.Route.RoomId, out var current) || current != entry)
            { return new("RoomLost"); }
            _memberships[id] = _memberships[id] with { Result = result };
            if (result.Code != "Ok")
            {
                entry.Members.Remove(player);
                Retain(Retention.Membership, id);
            }
            return result;
        }
        finally { _gate.Release(); }
    }

    public async Task<RoomFrame> BindAsync(RoomRoute route, Guid player, ConnectionRoute connection) =>
        await (await ResolveAsync(route).ConfigureAwait(false)).BindAsync(player, connection).ConfigureAwait(false);

    public Task<RoomFrame> GetRoomAsync(RoomRoute route, Guid player) => GetSnapshotAsync(route, player, null);
    public Task<RoomFrame> GetRoomAsync(RoomRoute route, Guid player, ConnectionRoute connection) =>
        GetSnapshotAsync(route, player, connection);

    public Task<RoomFrame> LeaveAsync(RoomRoute route, Guid player, ConnectionRoute connection) =>
        GetSnapshotAsync(route, player, connection, leave: true);

    private async Task<RoomFrame> GetSnapshotAsync(RoomRoute route, Guid player, ConnectionRoute? connection,
        bool leave = false)
    {
        while (true)
        {
            RoomEntry entry;
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                Expire();
                string? error = RouteError(route);
                if (error == "RoomLost")
                {
                    if (!_closed[route.RoomId].Members.TryGetValue(player, out var member))
                    { throw new RoomAdmissionException("NotRoomMember"); }
                    if (connection != null && connection != member.Binding)
                    { throw new RoomAdmissionException("StaleConnection"); }
                    if (leave)
                    {
                        if (member.Leave is not { IsCurrent: true })
                        { throw new RoomAdmissionException("RoomLost"); }
                        return member.Leave.Reply;
                    }
                    return member.Snapshot;
                }
                if (error != null)
                { throw new RoomAdmissionException(error); }
                entry = _active[route.RoomId];
            }
            finally { _gate.Release(); }
            try
            {
                if (leave)
                { return await entry.Room.LeaveAsync(player, connection!).ConfigureAwait(false); }
                return connection == null
                    ? await entry.Room.SnapshotAsync(player).ConfigureAwait(false)
                    : await entry.Room.SnapshotAsync(player, connection).ConfigureAwait(false);
            }
            catch (RoomAdmissionException denied) when (denied.Code == "RoomLost")
            { await entry.Reaped.ConfigureAwait(false); }
        }
    }

    internal async Task WaitForClosedDeliveryAsync(RoomRoute? route, CancellationToken token)
    {
        Task publication;
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (route == null)
            { publication = Task.WhenAll(_closed.Values.Select(room => room.Published)); }
            else
            {
                publication = _closed.TryGetValue(route.RoomId, out var archive) && archive.Route == route
                    ? archive.Published : Task.CompletedTask;
            }
        }
        finally { _gate.Release(); }
        await publication.WaitAsync(token).ConfigureAwait(false);
    }

    private void Retain(Retention kind, Guid id) => _retention.Enqueue((_clock.GetTimestamp(), kind, id));

    private async Task ReapAsync(RoomEntry entry)
    {
        try
        { await entry.Room.Completion.ConfigureAwait(false); }
        catch { /* OnStop 可保留最后可信摘要；Join 仍是归还名额的条件。 */ }
        try
        { await entry.Room.StopAsync().ConfigureAwait(false); }
        catch { /* StopAsync 在 finally 中 Join 已退出的线程。 */ }
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            Expire();
            _active.Remove(entry.Route.RoomId);
            _allocations[entry.AllocationId] = _allocations[entry.AllocationId] with { Result = new("RoomLost") };
            Retain(Retention.Allocation, entry.AllocationId);
            foreach (Guid id in entry.Members.Values)
            {
                _memberships[id] = _memberships[id] with { Result = new("RoomLost") };
                Retain(Retention.Membership, id);
            }
            var summary = await entry.Room.ClosedSummary.ConfigureAwait(false);
            var members = entry.Room.ClosedMembers;
            Retain(Retention.Room, entry.Route.RoomId);
            var bindings = members.Where(pair => pair.Value.Reachable && pair.Value.Binding != null)
                .Select(pair => new PlayerBinding(pair.Key, pair.Value.Binding!)).ToArray();
            var closed = new ClosedRoom(entry.Route, summary, Array.AsReadOnly(bindings)) { Source = entry.Room };
            _closed.Add(entry.Route.RoomId, new Archive(entry.AllocationId, summary.EndReason!, entry.Route, members, closed.Published.Task));
            if (!_events.Writer.TryWrite(closed))
            { throw new InvalidOperationException("房间关闭通知预留容量不足。"); }
            CheckDrained();
        }
        finally { _gate.Release(); }
    }

    private void CheckDrained()
    {
        if (_draining && _active.Count == 0 && _reservedRooms.Count == 0)
        { _drained.TrySetResult(); }
    }

    public async Task<(int Active, int Reserved)> BeginDrainAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            _draining = true;
            CheckDrained();
            return (_active.Count, _reservedRooms.Count);
        }
        finally { _gate.Release(); }
    }

    internal async Task<WorkerInventory> InventoryAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_controlAvailable || _starting.Count != 0 || _pendingAdmissions.Count != 0)
            { throw new InvalidOperationException("对账要求控制入口已暂停，旧链路已排空。"); }
            Expire();
            var rooms = _active.Values.Select(r => new WorkerRoomEntry(r.AllocationId, r.Route.RoomId, r.Route.RoomIncarnation, null))
                .Concat(_closed.Values.Select(r => new WorkerRoomEntry(r.Allocation, r.Route.RoomId, r.Route.RoomIncarnation, r.Reason)))
                .OrderBy(r => r.RoomId).ToArray();
            return new WorkerInventory(rooms, _draining);
        }
        finally { _gate.Release(); }
    }

    public async Task SetControlAvailableAsync(bool available)
    {
        Task propagation;
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            _controlAvailable = available;
            propagation = Task.WhenAll(_active.Values.Select(entry => SetRoomGateAsync(entry.Room, available)));
        }
        finally { _gate.Release(); }
        await propagation.ConfigureAwait(false);
    }

    private static async Task SetRoomGateAsync(WorkerRoom room, bool available)
    {
        try
        { await room.SetControlAvailableAsync(available).ConfigureAwait(false); }
        catch (RoomAdmissionException error) when (error.Code is "RoomLost" or "Busy")
        { /* Room 已关闭或控制队列满导致它正在终止。 */ }
    }

    public async Task StopAsync()
    {
        Task[] pending;
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            _stopping = true;
            _draining = true;
            pending = _active.Values.Select(StopRoomAsync)
                .Concat(_starting.Values.Select(StopStartingRoomAsync)).ToArray();
        }
        finally { _gate.Release(); }
        try
        { await Task.WhenAll(pending).ConfigureAwait(false); }
        finally { _events.Writer.TryComplete(); }

        async Task StopStartingRoomAsync(Task<RoomAllocation> startup)
        {
            var result = await startup.ConfigureAwait(false);
            if (result.Route == null)
            { return; }
            RoomEntry? entry;
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            { _active.TryGetValue(result.Route.RoomId, out entry); }
            finally { _gate.Release(); }
            if (entry != null)
            { await StopRoomAsync(entry).ConfigureAwait(false); }
        }

        static async Task StopRoomAsync(RoomEntry entry)
        {
            try
            { await entry.Room.StopAsync().ConfigureAwait(false); }
            finally { await entry.Reaped.ConfigureAwait(false); }
        }
    }

    public ValueTask DisposeAsync() => new(StopAsync());
}
