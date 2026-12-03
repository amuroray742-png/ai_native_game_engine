using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AiNative.Hosting;
using AiNative.Server.Game;
using AiNative.Server.Protocol.Messages;
using Google.Protobuf;

namespace AiNative.Server.Rooms;

/// <summary>房间线程独占规则实例和成员表。绑定身份、处理操作及产生每位玩家的视图均在此线程完成。</summary>
internal sealed class HostedRoomState(RoomRoute route, Func<IHostedGame> create, RoomOptions options,
    TimeProvider clock, Action stop, Action wake, Action notify, Action<RoomPublication[]> saveFinalEvents,
    TaskCompletionSource<RoomFrame> closed,
    Dictionary<Guid, ClosedMember> closedMembers) : IRoomBehavior<HostedRoomState>
{
    private sealed class Seat(Guid player, int index, long expires)
    {
        internal readonly Guid Player = player;
        internal readonly int Index = index;
        internal ConnectionRoute? Connection;
        internal bool Bound;
        internal bool Online;
        internal long? Expires = expires;
        internal RoomCommandReply? Last;
        internal string? Digest;
        internal ByteString? Observation;
        internal JsonElement Events = EmptyEvents;
    }

    private sealed record Pending(Seat Seat, RoomInput Request, TaskCompletionSource<RoomCommandReply> Reply);

    private static readonly JsonElement EmptyEvents = JsonSerializer.SerializeToElement(Array.Empty<int>());
    private readonly List<Seat> _seats = new();
    private readonly Dictionary<Guid, ClosedMember> _left = new();
    private readonly List<Guid> _expired = new();
    private readonly List<Pending> _inputs = new();
    private readonly List<RoomPublication> _eventFrames = new();
    private int _eventBytes;
    private Seat? _host;
    private IHostedGame? _game;
    private ITimer? _timer;
    private long _revision;
    private long _nextTick;
    private long _activityDeadline;
    private string _status = "WaitingForPlayers";
    private string? _reason;
    private bool _control = true;
    private bool Terminal => _status is "Closed" or "Faulted";
    private long Now => clock.GetTimestamp();
    private long After(double seconds) => Now + (long)Math.Ceiling(seconds * clock.TimestampFrequency);
    private long Step => Math.Max(1L, clock.TimestampFrequency / _game!.Timing.TicksPerSecond);

    public void OnStart()
    {
        _activityDeadline = After(300);
        _timer = clock.CreateTimer(_ => wake(), null, TimeSpan.FromMinutes(5), Timeout.InfiniteTimeSpan);
    }

    public void OnMessage(Action<HostedRoomState> message)
    {
        try
        { message(this); }
        catch { Terminate("SimulationFaulted", true); throw; }
        finally { ArmTimer(); }
    }

    public void OnStop()
    {
        try
        {
            if (!Terminal)
            { _reason = "ServerStopping"; _status = "Closed"; _revision++; }
            CancelPending();
            foreach (var seat in _seats)
            { closedMembers[seat.Player] = new ClosedMember(seat.Connection, seat.Bound, Snapshot(seat), null); }
            foreach (var pair in _left)
            {
                var archived = pair.Value.Snapshot with { Status = _status, EndReason = _reason, Revision = _revision };
                closedMembers.TryAdd(pair.Key, pair.Value with { Snapshot = archived });
            }
            saveFinalEvents(_eventFrames.ToArray());
            _eventFrames.Clear();
            closed.TrySetResult(Snapshot());
        }
        finally { _timer?.Dispose(); _game?.Dispose(); }
    }

    public void Terminate(string reason, bool faulted)
    {
        if (Terminal)
        { return; }
        _status = faulted ? "Faulted" : "Closed";
        _reason = reason;
        _revision++;
        CancelPending();
        stop();
    }

    private void CancelPending()
    {
        foreach (var input in _inputs)
        { input.Reply.TrySetResult(Reply(input.Request, Terminal ? "RoomLost" : "RoomNotRunning")); }
        _inputs.Clear();
    }

    private void ArmTimer()
    {
        if (Terminal)
        { return; }
        // A reserved seat gets its whole reconnect window, even close to the idle deadline.
        long due = _seats.Any(s => s.Expires.HasValue) ? long.MaxValue : _activityDeadline;
        foreach (var seat in _seats)
        { if (seat.Expires is long expires) { due = Math.Min(due, expires); } }
        if (Ticking)
        { due = Math.Min(due, _nextTick); }
        _timer?.Change(TimeSpan.FromSeconds(Math.Max(0.001, (double)(due - Now) / clock.TimestampFrequency)), Timeout.InfiniteTimeSpan);
    }

    private bool Ticking => _control && _status == "Running" && _game!.Timing.TicksPerSecond > 0;

    public void CheckDeadline()
    {
        if (Terminal)
        { return; }
        long now = Now;
        foreach (var seat in _seats.Where(s => s.Expires.HasValue && s.Expires <= now).ToArray())
        {
            Depart(seat, "ReconnectTimeout");
            if (Terminal)
            { return; }
            _expired.Add(seat.Player);
            notify();
        }
        if (now >= _activityDeadline && !_seats.Any(s => s.Expires.HasValue))
        {
            Terminate(_status == "WaitingForPlayers" ? "WaitingTimeout" : _reason ?? "IdleTimeout", false);
            return;
        }
        if (!Ticking)
        { return; }
        int steps = 0;
        while (_nextTick <= now && Ticking && steps++ < 4)
        {
            Advance();
            _nextTick += Step;
        }
        if (_nextTick <= now)
        { _nextTick = now + Step; }
    }

    internal Guid[] TakeExpiredMembers()
    {
        var result = _expired.ToArray();
        _expired.Clear();
        return result;
    }

    internal RoomFrame Admit(Guid player)
    {
        if (Terminal)
        { throw new RoomAdmissionException("RoomLost"); }
        if (!_control)
        { throw new RoomAdmissionException("ControlUnavailable"); }
        foreach (var pair in _left.Where(p => p.Value.Leave is not { IsCurrent: true }).ToArray())
        { _left.Remove(pair.Key); }
        var existing = _seats.Find(s => s.Player == player);
        if (existing != null)
        { return Snapshot(existing); }
        if (_game != null || _seats.Count >= options.MaxPlayers)
        { throw new RoomAdmissionException("RoomFull"); }
        int index = Enumerable.Range(0, options.MaxPlayers).First(i => !_seats.Any(s => s.Index == i));
        var seat = new Seat(player, index, After(options.ReconnectSeconds));
        _left.Remove(player);
        _seats.Add(seat);
        _host ??= seat;
        Changed();
        return Snapshot(seat);
    }

    private Seat Member(Guid player) => _seats.Find(s => s.Player == player) ?? throw new RoomAdmissionException("NotRoomMember");
    private Seat Bound(Guid player, ConnectionRoute connection)
    {
        var seat = Member(player);
        if (!seat.Bound || seat.Connection != connection)
        { throw new RoomAdmissionException("StaleConnection"); }
        return seat;
    }

    internal RoomFrame Bind(Guid player, ConnectionRoute connection)
    {
        var seat = Member(player);
        if (seat.Bound && seat.Connection == connection)
        { return Snapshot(seat); }
        if (seat.Connection != null && connection.ConnectionGeneration <= seat.Connection.ConnectionGeneration)
        { throw new RoomAdmissionException("StaleConnection"); }
        seat.Connection = connection;
        seat.Bound = true;
        seat.Online = false;
        seat.Expires ??= After(options.ReconnectSeconds);
        Refresh();
        return Snapshot(seat);
    }

    internal RoomFrame Synchronize(Guid player, ConnectionRoute connection)
    {
        var seat = Bound(player, connection);
        if (!seat.Online)
        {
            seat.Online = true;
            seat.Expires = null;
            _host ??= seat;
            if (options.StartMode == "full" && _game == null && _seats.Count == options.MaxPlayers && _seats.All(s => s.Online))
            { Start(); }
            else
            { Refresh(); }
        }
        return Snapshot(seat);
    }

    internal (RoomFrame, bool) AbandonAdmission(Guid player, ConnectionRoute connection)
    {
        var seat = Member(player);
        if (seat.Connection != null && seat.Connection != connection)
        { throw new RoomAdmissionException("StaleConnection"); }
        if (!seat.Bound && seat.Connection != null)
        { return (Snapshot(seat), false); }
        seat.Connection = connection;
        Drop(seat);
        return (Snapshot(seat), true);
    }

    internal RoomFrame Disconnect(Guid player, ConnectionRoute connection)
    {
        var seat = Bound(player, connection);
        Drop(seat);
        return Snapshot(seat);
    }

    private void Drop(Seat seat)
    {
        seat.Bound = seat.Online = false;
        seat.Expires ??= After(options.ReconnectSeconds);
        Refresh();
    }

    internal RoomFrame Leave(Guid player, ConnectionRoute connection)
    {
        if (_left.TryGetValue(player, out var left) && left.Binding == connection && left.Leave is { IsCurrent: true } receipt)
        { return receipt.Reply; }
        return Depart(Bound(player, connection), "PlayerLeft");
    }

    private RoomFrame Depart(Seat seat, string reason)
    {
        _seats.Remove(seat);
        if (_host == seat)
        { _host = _seats.FirstOrDefault(s => s.Online); }
        if (_seats.Count == 0 || (_game != null && !options.ContinueOnLeave && _status != "Finished"))
        { Terminate(reason, false); }
        else
        {
            foreach (var item in _inputs.Where(i => i.Seat == seat).ToArray())
            { _inputs.Remove(item); item.Reply.TrySetResult(Reply(item.Request, "NotRoomMember")); }
            Refresh();
        }
        var frame = Snapshot(seat);
        _left[seat.Player] = new ClosedMember(seat.Connection, false, frame,
            reason == "PlayerLeft" ? new LeaveReceipt(clock, Now, frame) : null);
        return frame;
    }

    private void Refresh()
    {
        if (_status != "Finished")
        { _activityDeadline = After(_game == null ? 300 : 1800); }
        if (_game != null && _status != "Finished")
        {
            var next = options.ContinueOnDisconnect || _seats.All(s => s.Online) ? "Running" : "WaitingForReconnect";
            if (next != _status)
            {
                _status = next;
                if (Ticking)
                { _nextTick = Now + Step; }
                if (next == "WaitingForReconnect")
                { CancelPending(); }
            }
        }
        Changed();
    }

    private void Changed() { _revision++; notify(); }

    internal RoomFrame SetControlAvailable(bool available)
    {
        if (_control == available)
        { return Snapshot(); }
        _control = available;
        if (!available)
        { CancelPending(); }
        else if (Ticking)
        { _nextTick = Now + Step; }
        Changed();
        return Snapshot();
    }

    internal RoomFrame MemberSnapshot(Guid player) => Snapshot(Member(player));
    internal RoomFrame MemberSnapshot(Guid player, ConnectionRoute connection) => Snapshot(Bound(player, connection));
    internal RoomFrame Snapshot() => Snapshot(null);

    private RoomFrame Snapshot(Seat? seat, bool includeEvents = false)
    {
        var metadata = JsonSerializer.SerializeToUtf8Bytes(new
        {
            hostSeat = _host?.Index ?? -1,
            minPlayers = options.MinPlayers,
            maxPlayers = options.MaxPlayers,
            startMode = options.StartMode,
            events = includeEvents ? seat!.Events : EmptyEvents
        });
        var roster = _seats.OrderBy(s => s.Index).Select(s => new RoomMember(s.Player, s.Index, s.Online)).ToArray();
        return new RoomFrame(_status, _reason, _revision, _game?.Tick, ByteString.CopyFrom(metadata),
            seat?.Observation, seat?.Index, roster, seat?.Last?.RequestSequence ?? 0, seat?.Last);
    }

    private void Start()
    {
        _game = create();
        _status = "Running";
        _activityDeadline = After(1800);
        if (Ticking)
        { _nextTick = Now + Step; }
        CaptureViews(EmptyEvents);
        CheckCompletion();
        Refresh();
    }

    private bool CheckCompletion()
    {
        if (_game is not IGameCompletion { IsFinished: true })
        { return false; }
        _status = "Finished";
        _reason = "GameWon";
        _activityDeadline = After(120);
        return true;
    }

    private void CaptureViews(JsonElement events)
    {
        var view = _game as IPlayerGameView;
        var shared = view == null ? ByteString.CopyFrom(JsonData.CanonicalBytes(_game!.Observe())) : null;
        foreach (var seat in _seats)
        {
            seat.Observation = shared ?? ByteString.CopyFrom(JsonData.CanonicalBytes(view!.ObserveFor(seat.Index)));
            seat.Events = view == null ? events : view.EventsFor(seat.Index, events).Clone();
        }
    }

    private RoomCommandReply Reply(RoomInput request, string code, bool consumed = false) =>
        new(request.RequestId, request.RequestSequence, code, consumed, null, _game?.Tick, code == "Ok", null, _revision);

    internal Task<RoomCommandReply> Submit(RoomInput request)
    {
        Task<RoomCommandReply> Deny(string code) => Task.FromResult(Reply(request, code));
        if (Terminal)
        { return Deny("RoomLost"); }
        if (!_control)
        { return Deny("ControlUnavailable"); }
        if (request.Route != route)
        { return Deny("StaleRoute"); }
        var seat = _seats.Find(s => s.Player == request.PlayerId);
        if (seat == null)
        { return Deny("NotRoomMember"); }
        if (!seat.Bound || seat.Connection != request.Connection)
        { return Deny("StaleConnection"); }
        if (!seat.Online)
        { return Deny("NotSynchronized"); }
        long last = seat.Last?.RequestSequence ?? 0;
        if (seat.Last != null && request.RequestSequence == last)
        {
            if (seat.Digest == request.Digest)
            { return Task.FromResult(seat.Last with { RequestId = request.RequestId }); }
            Drop(seat);
            return Deny("SequenceConflict");
        }
        if (request.RequestSequence <= last)
        { return Deny("SequenceTooOld"); }
        if (request.RequestSequence - last != 1)
        { return Deny("SequenceGap"); }
        var outstanding = _inputs.Find(i => i.Seat == seat);
        if (outstanding != null)
        {
            if (outstanding.Request.Digest == request.Digest)
            { return ReplayPending(outstanding.Reply.Task, request.RequestId); }
            _inputs.Remove(outstanding);
            outstanding.Reply.TrySetResult(Reply(outstanding.Request, "SequenceConflict"));
            Drop(seat);
            return Deny("SequenceConflict");
        }

        Task<RoomCommandReply> Complete(string code)
        {
            seat.Digest = request.Digest;
            seat.Last = Reply(request, code, true);
            return Task.FromResult(seat.Last);
        }

        if (request.Payload.IsEmpty)
        {
            if (_game != null || options.StartMode != "host")
            { return Complete("RoomNotWaiting"); }
            if (_host != seat)
            { return Complete("NotRoomHost"); }
            if (_seats.Count < options.MinPlayers || _seats.Any(s => !s.Online))
            { return Complete("NotEnoughPlayers"); }
            Start();
            return Complete("Ok");
        }
        if (_status != "Running")
        { return Complete("RoomNotRunning"); }
        if (request.ExpectedTick > _game!.Tick || (!Ticking && request.ExpectedTick != _game.Tick))
        { return Complete("StaleTick"); }
        var completion = new TaskCompletionSource<RoomCommandReply>(TaskCreationOptions.RunContinuationsAsynchronously);
        _inputs.Add(new Pending(seat, request, completion));
        if (!Ticking)
        { Advance(); }
        return completion.Task;
    }

    private static async Task<RoomCommandReply> ReplayPending(Task<RoomCommandReply> completion, string requestId)
    {
        var result = await completion.ConfigureAwait(false);
        return result with { RequestId = requestId };
    }

    private void Advance()
    {
        var game = _game!;
        var submitted = new Dictionary<long, Pending>();
        foreach (var input in _inputs)
        {
            var command = JsonData.Parse(input.Request.Payload.Memory);
            long sequence = game is IPlayerGameInput scoped ? scoped.SubmitFor(input.Seat.Index, command) : game.Submit(command);
            submitted.Add(sequence, input);
        }
        var frame = game.Advance();
        CaptureViews(frame.GetProperty("events"));
        if (!CheckCompletion() && _inputs.Count > 0)
        { _activityDeadline = After(1800); }

        _revision++;
        foreach (var result in frame.GetProperty("inputs").EnumerateArray())
        {
            long sequence = long.Parse(result.GetProperty("sequence").GetString()!, CultureInfo.InvariantCulture);
            if (!submitted.Remove(sequence, out var input))
            { throw new InvalidOperationException("未提交的操作产生了结果。"); }
            bool accepted = result.GetProperty("accepted").GetBoolean();
            var response = new RoomCommandReply(input.Request.RequestId, input.Request.RequestSequence,
                accepted ? "Ok" : "RuleRejected", true, sequence, game.Tick, accepted, result.GetProperty("error").GetString(), _revision);
            input.Seat.Last = response;
            input.Seat.Digest = input.Request.Digest;
            input.Reply.TrySetResult(response);
        }
        if (submitted.Count != 0)
        { throw new InvalidOperationException("游戏未结算本步操作。"); }
        bool hasInput = _inputs.Count > 0;
        _inputs.Clear();
        // Keep each visible event until the delivery task drains it. Empty fixed-step frames may be coalesced.
        foreach (var seat in _seats.Where(s => s.Online && s.Events.GetArrayLength() > 0))
        {
            var snapshot = Snapshot(seat, includeEvents: true);
            _eventBytes += snapshot.Configuration.Length + (snapshot.Observation?.Length ?? 0) + 1024;
            if (_eventBytes > 1024 * 1024 || _eventFrames.Count >= 256)
            { Terminate("RoomOverloaded", true); return; }
            _eventFrames.Add(new RoomPublication(seat.Player, seat.Connection!, snapshot));
        }
        int interval = Math.Max(1, game.Timing.TicksPerSecond / 20);
        if (hasInput || _eventFrames.Count > 0 || game.Tick % interval == 0 || _status == "Finished")
        { notify(); }
    }

    internal RoomPublication[] CollectPublications(Guid? omitCurrent = null)
    {
        var frames = new List<RoomPublication>(_eventFrames);
        _eventFrames.Clear();
        _eventBytes = 0;
        foreach (var seat in _seats.Where(s => s.Online && s.Player != omitCurrent))
        { frames.Add(new RoomPublication(seat.Player, seat.Connection!, Snapshot(seat))); }
        return frames.ToArray();
    }
}

internal sealed record RoomPublication(Guid Player, ConnectionRoute Connection, RoomFrame Frame);
