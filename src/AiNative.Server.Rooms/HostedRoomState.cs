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
        internal readonly SeatCommandHistory Commands = new();
        internal ByteString? Observation;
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
    // 游戏可能已推进，但所有席位尚未完成结算。快照及关闭归档只读取房间提交过的步。
    private long? _committedTick;
    private long _revision;
    private readonly RoomStepClock _steps = new(clock);
    private long _activityDeadline;
    private string _status = "WaitingForPlayers";
    private string? _reason;
    private bool _control = true;
    private bool Terminal => _status is "Closed" or "Faulted";
    private long Now => clock.GetTimestamp();
    private long After(double seconds) => Now + (long)Math.Ceiling(seconds * clock.TimestampFrequency);

    public void OnStart()
    {
        _activityDeadline = After(300);
        _timer = clock.CreateTimer(_ => wake(), null, TimeSpan.FromMinutes(5), Timeout.InfiniteTimeSpan);
    }

    public void OnMessage(Action<HostedRoomState> message)
    {
        try
        {
            message(this);
        }
        catch
        {
            Terminate("SimulationFaulted", true);
            throw;
        }
        finally { ArmTimer(); }
    }

    public void OnStop()
    {
        try
        {
            if (!Terminal)
            {
                _reason = "ServerStopping";
                _status = "Closed";
                _revision++;
            }
            CancelPending();
            foreach (var seat in _seats)
            {
                closedMembers[seat.Player] = new ClosedMember(seat.Connection, seat.Bound, Snapshot(seat), null);
            }
            foreach (var pair in _left)
            {
                var archived = pair.Value.Snapshot with
                {
                    Status = _status,
                    EndReason = _reason,
                    Revision = _revision
                };
                closedMembers.TryAdd(pair.Key, pair.Value with
                {
                    Snapshot = archived
                });
            }
            saveFinalEvents(_eventFrames.ToArray());
            _eventFrames.Clear();
            closed.TrySetResult(Snapshot());
        }
        finally
        {
            _timer?.Dispose();
            _game?.Dispose();
        }
    }

    public void Terminate(string reason, bool faulted)
    {
        if (Terminal)
        {
            return;
        }
        _status = faulted ? "Faulted" : "Closed";
        _reason = reason;
        _revision++;
        CancelPending();
        stop();
    }

    private void CancelPending()
    {
        foreach (var input in _inputs)
        {
            input.Reply.TrySetResult(Reply(input.Request, Terminal ? "RoomLost" : "RoomNotRunning"));
        }
        _inputs.Clear();
    }

    private void ArmTimer()
    {
        if (Terminal)
        {
            return;
        }
        // 预留席位享有完整的重连窗口，即使房间接近空闲期限。
        long due = _seats.Any(s => s.Expires.HasValue) ? long.MaxValue : _activityDeadline;
        foreach (var seat in _seats)
        {
            if (seat.Expires is long expires)
            {
                due = Math.Min(due, expires);
            }
        }
        var remaining = TimeSpan.FromSeconds(Math.Max(0.001, (double)(due - Now) / clock.TimestampFrequency));
        if (Ticking)
        {
            remaining = _steps.NextWake(_game!.Timing.TicksPerSecond, remaining);
        }
        _timer?.Change(remaining, Timeout.InfiniteTimeSpan);
    }

    private bool Ticking => _control && _status == "Running" && _game!.Timing.TicksPerSecond > 0;

    public void CheckDeadline()
    {
        if (Terminal)
        {
            return;
        }
        long now = Now;
        foreach (var seat in _seats.Where(s => s.Expires.HasValue && s.Expires <= now).ToArray())
        {
            Depart(seat, "ReconnectTimeout");
            if (Terminal)
            {
                return;
            }
            _expired.Add(seat.Player);
            notify();
        }
        if (now >= _activityDeadline && !_seats.Any(s => s.Expires.HasValue))
        {
            Terminate(_status == "WaitingForPlayers" ? "WaitingTimeout" : _reason ?? "IdleTimeout", false);
            return;
        }
        if (!Ticking)
        {
            return;
        }
        int due = _steps.TakeDueSteps(_game!.Timing.TicksPerSecond);
        for (int step = 0; step < due && Ticking; step++)
        {
            Advance();
        }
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
        {
            throw new RoomAdmissionException("RoomLost");
        }
        if (!_control)
        {
            throw new RoomAdmissionException("ControlUnavailable");
        }
        foreach (var pair in _left.Where(p => p.Value.Leave is not { IsCurrent: true }).ToArray())
        {
            _left.Remove(pair.Key);
        }
        var existing = _seats.Find(s => s.Player == player);
        if (existing != null)
        {
            return Snapshot(existing);
        }
        if (_game != null || _seats.Count >= options.MaxPlayers)
        {
            throw new RoomAdmissionException("RoomFull");
        }
        int index = Enumerable.Range(0, options.MaxPlayers).First(i => !_seats.Any(s => s.Index == i));
        var seat = new Seat(player, index, After(options.ReconnectSeconds));
        _left.Remove(player);
        _seats.Add(seat);
        _host ??= seat;
        Changed();
        return Snapshot(seat);
    }

    private Seat Member(Guid player)
    {
        // 请求停机后，邮箱内的旧绑定和断连仍会被逐项处理，不能再改写已确定的终态。
        if (Terminal)
        {
            throw new RoomAdmissionException("RoomLost");
        }
        return _seats.Find(s => s.Player == player) ?? throw new RoomAdmissionException("NotRoomMember");
    }

    private Seat Bound(Guid player, ConnectionRoute connection)
    {
        var seat = Member(player);
        if (!seat.Bound || seat.Connection != connection)
        {
            throw new RoomAdmissionException("StaleConnection");
        }
        return seat;
    }

    internal RoomFrame Bind(Guid player, ConnectionRoute connection)
    {
        var seat = Member(player);
        if (seat.Bound && seat.Connection == connection)
        {
            return Snapshot(seat);
        }
        if (seat.Connection != null && connection.ConnectionGeneration <= seat.Connection.ConnectionGeneration)
        {
            throw new RoomAdmissionException("StaleConnection");
        }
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
            {
                Start();
            }
            else
            {
                Refresh();
            }
        }
        return Snapshot(seat);
    }

    internal (RoomFrame, bool) AbandonAdmission(Guid player, ConnectionRoute connection)
    {
        var seat = Member(player);
        if (seat.Connection != null && seat.Connection != connection)
        {
            throw new RoomAdmissionException("StaleConnection");
        }
        if (!seat.Bound && seat.Connection != null)
        {
            return (Snapshot(seat), false);
        }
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
        seat.Bound = false;
        seat.Online = false;
        seat.Expires ??= After(options.ReconnectSeconds);
        Refresh();
    }

    internal RoomFrame Leave(Guid player, ConnectionRoute connection)
    {
        if (_left.TryGetValue(player, out var left) && left.Binding == connection && left.Leave is { IsCurrent: true } receipt)
        {
            return receipt.Reply;
        }
        return Depart(Bound(player, connection), "PlayerLeft");
    }

    private RoomFrame Depart(Seat seat, string reason)
    {
        _seats.Remove(seat);
        if (_host == seat)
        {
            _host = _seats.FirstOrDefault(s => s.Online);
        }
        if (_seats.Count == 0 || (_game != null && !options.ContinueOnLeave && _status != "Finished"))
        {
            Terminate(reason, false);
        }
        else
        {
            foreach (var item in _inputs.Where(i => i.Seat == seat).ToArray())
            {
                _inputs.Remove(item);
                item.Reply.TrySetResult(Reply(item.Request, "NotRoomMember"));
            }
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
        {
            _activityDeadline = After(_game == null ? 300 : 1800);
        }
        if (_game != null && _status != "Finished")
        {
            var next = options.ContinueOnDisconnect || _seats.All(s => s.Online) ? "Running" : "WaitingForReconnect";
            if (next != _status)
            {
                _status = next;
                if (Ticking)
                {
                    _steps.Reset();
                }
                if (next == "WaitingForReconnect")
                {
                    CancelPending();
                }
            }
        }
        Changed();
    }

    private void Changed()
    {
        _revision++;
        notify();
    }

    internal RoomFrame SetControlAvailable(bool available)
    {
        if (Terminal || _control == available)
        {
            return Snapshot();
        }
        _control = available;
        if (!available)
        {
            CancelPending();
        }
        else if (Ticking)
        {
            _steps.Reset();
        }
        Changed();
        return Snapshot();
    }

    internal RoomFrame MemberSnapshot(Guid player) => Snapshot(Member(player));
    internal RoomFrame MemberSnapshot(Guid player, ConnectionRoute connection) => Snapshot(Bound(player, connection));
    internal RoomFrame Snapshot() => Snapshot(null);

    private readonly record struct FrameVersion(long? Tick, long Revision, string Status, string? Reason);

    private RoomFrame Snapshot(Seat? seat) => BuildFrame(seat, new FrameVersion(_committedTick, _revision, _status, _reason),
        seat?.Observation, seat?.Commands.Last, EmptyEvents);

    private RoomFrame BuildFrame(Seat? seat, FrameVersion version, ByteString? observation,
        RoomCommandReply? receipt, JsonElement events)
    {
        var metadata = JsonSerializer.SerializeToUtf8Bytes(new
        {
            hostSeat = _host?.Index ?? -1,
            minPlayers = options.MinPlayers,
            maxPlayers = options.MaxPlayers,
            startMode = options.StartMode,
            events
        });
        var roster = _seats.OrderBy(s => s.Index).Select(s => new RoomMember(s.Player, s.Index, s.Online)).ToArray();
        return new RoomFrame(version.Status, version.Reason, version.Revision, version.Tick, ByteString.CopyFrom(metadata),
            observation, seat?.Index, Array.AsReadOnly(roster), receipt?.RequestSequence ?? 0, receipt);
    }

    private RoomCommandReply? Start(RoomInput? request = null)
    {
        _game = create();
        var version = NextVersion(_game);
        var opening = request == null ? null : RoomCommandReply.Started(request, tick: version.Tick!.Value, revision: version.Revision);
        if (opening != null)
        {
            RequireEncodable(opening.RequestId, WorkerWire.Result(route, opening));
        }
        var views = PrepareViews(version, EmptyEvents, seat => seat == _host ? opening : null);
        CommitViews(version, views);
        if (opening != null)
        {
            _host!.Commands.Remember(request!, opening);
        }
        if (Ticking)
        {
            _steps.Reset();
        }
        Refresh();
        return opening;
    }

    private FrameVersion NextVersion(IHostedGame game) =>
        game is IGameCompletion { IsFinished: true }
            ? new FrameVersion(game.Tick, _revision + 1, "Finished", "GameWon")
            : new FrameVersion(game.Tick, _revision + 1, "Running", null);

    private RoomCommandReply Reply(RoomInput request, string code, bool consumed = false) =>
        RoomCommandReply.HostedRejection(request, code, consumed, tick: _committedTick, revision: _revision);

    internal Task<RoomCommandReply> Submit(RoomInput request)
    {
        Task<RoomCommandReply> Deny(string code) => Task.FromResult(Reply(request, code));
        if (Terminal)
        {
            return Deny("RoomLost");
        }
        if (!_control)
        {
            return Deny("ControlUnavailable");
        }
        if (request.Route != route)
        {
            return Deny("StaleRoute");
        }
        var seat = _seats.Find(s => s.Player == request.PlayerId);
        if (seat == null)
        {
            return Deny("NotRoomMember");
        }
        if (!seat.Bound || seat.Connection != request.Connection)
        {
            return Deny("StaleConnection");
        }
        if (!seat.Online)
        {
            return Deny("NotSynchronized");
        }
        string? error = seat.Commands.Check(request, out var replay);
        if (replay != null)
        {
            return Task.FromResult(replay);
        }
        if (error != null)
        {
            if (error == "SequenceConflict")
            {
                Drop(seat);
            }
            return Deny(error);
        }
        var outstanding = _inputs.Find(i => i.Seat == seat);
        if (outstanding != null)
        {
            if (outstanding.Request.Digest == request.Digest)
            {
                return ReplayPending(outstanding.Reply.Task, request.RequestId);
            }
            _inputs.Remove(outstanding);
            outstanding.Reply.TrySetResult(Reply(outstanding.Request, "SequenceConflict"));
            Drop(seat);
            return Deny("SequenceConflict");
        }

        Task<RoomCommandReply> Complete(string code)
        {
            var reply = Reply(request, code, consumed: true);
            seat.Commands.Remember(request, reply);
            return Task.FromResult(reply);
        }

        if (request.Payload.IsEmpty)
        {
            if (_game != null || options.StartMode != "host")
            {
                return Complete("RoomNotWaiting");
            }
            if (_host != seat)
            {
                return Complete("NotRoomHost");
            }
            if (_seats.Count(s => s.Online) < options.MinPlayers)
            {
                return Complete("NotEnoughPlayers");
            }
            return Task.FromResult(Start(request)!);
        }
        if (_status != "Running")
        {
            return Complete("RoomNotRunning");
        }
        if (request.ExpectedTick > _committedTick || (!Ticking && request.ExpectedTick != _committedTick))
        {
            return Complete("StaleTick");
        }
        var completion = new TaskCompletionSource<RoomCommandReply>(TaskCreationOptions.RunContinuationsAsynchronously);
        _inputs.Add(new Pending(seat, request, completion));
        if (!Ticking)
        {
            Advance();
        }
        return completion.Task;
    }

    private static async Task<RoomCommandReply> ReplayPending(Task<RoomCommandReply> completion, string requestId)
    {
        var result = await completion.ConfigureAwait(false);
        return result.Replay(requestId);
    }

    private sealed record Settlement(Pending Input, RoomCommandReply Receipt);
    private sealed record Projection(Seat Seat, ByteString Observation, RoomPublication? Publication);

    private void Advance()
    {
        try
        {
            SettleStep();
        }
        catch (Exception error) when (!Terminal)
        {
            FailStep("SimulationFaulted", error);
            throw;
        }
    }

    private void FailStep(string reason, Exception? error)
    {
        // 已进入游戏的请求可能产生了效果。正常取消路径只适用于仍在排队的请求。
        foreach (var input in _inputs)
        {
            input.Reply.TrySetException(new RoomAdmissionException("OutcomeUnknown", error));
        }
        _inputs.Clear();
        Terminate(reason, faulted: true);
    }

    private void SettleStep()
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
        var version = NextVersion(game);
        var settlements = PrepareReceipts(frame.GetProperty("inputs"), submitted, version);
        var views = PrepareViews(version, frame.GetProperty("events"),
            seat => settlements.Find(item => item.Input.Seat == seat)?.Receipt);
        int interval = Math.Max(1, game.Timing.TicksPerSecond / 20);
        int bytes = _eventBytes;
        int count = _eventFrames.Count;
        foreach (var view in views)
        {
            if (view.Publication is { } publication)
            {
                bytes += publication.Frame.Configuration.Length + view.Observation.Length + 1024;
                count++;
            }
        }
        if (bytes > 1024 * 1024 || count > 256)
        {
            FailStep("RoomOverloaded", null);
            return;
        }

        // 从此处至输入清空只更新房间自己的状态，不调用玩法、编码器或投递端。
        CommitViews(version, views);
        _eventBytes = bytes;
        _revision = version.Revision;
        foreach (var item in settlements)
        {
            item.Input.Seat.Commands.Remember(item.Input.Request, item.Receipt);
        }
        _inputs.Clear();
        foreach (var item in settlements)
        {
            item.Input.Reply.TrySetResult(item.Receipt);
        }
        if (settlements.Count > 0 || _eventFrames.Count > 0 || version.Tick % interval == 0 || _status == "Finished")
        {
            notify();
        }
    }

    private List<Settlement> PrepareReceipts(JsonElement results, Dictionary<long, Pending> submitted, FrameVersion version)
    {
        var settlements = new List<Settlement>(submitted.Count);
        foreach (var result in results.EnumerateArray())
        {
            long sequence = long.Parse(result.GetProperty("sequence").GetString()!, CultureInfo.InvariantCulture);
            if (!submitted.Remove(sequence, out var input))
            {
                throw new InvalidOperationException("未提交的操作产生了结果。");
            }
            bool accepted = result.GetProperty("accepted").GetBoolean();
            var response = RoomCommandReply.Settled(input.Request, inputSequence: sequence, tick: version.Tick!.Value,
                accepted: accepted, ruleError: result.GetProperty("error").GetString(), revision: version.Revision);
            RequireEncodable(response.RequestId, WorkerWire.Result(route, response));
            settlements.Add(new Settlement(input, response));
        }
        if (submitted.Count != 0)
        {
            throw new InvalidOperationException("游戏未结算本步操作。");
        }
        return settlements;
    }

    private static readonly string LongestRequestId = new string('a', 64);

    private void RequireEncodable(string? requestId, AiNative.Multiplayer.Protocol.Wire.ClientEnvelope message)
    {
        try
        {
            WorkerWire.Encode(requestId, message);
        }
        catch (ArgumentException error)
        {
            FailStep("ResultEncodingFailed", error);
            throw new RoomAdmissionException("OutcomeUnknown", error);
        }
    }

    private List<Projection> PrepareViews(FrameVersion version, JsonElement events, Func<Seat, RoomCommandReply?> newReceipt)
    {
        var view = _game as IPlayerGameView;
        var shared = view == null ? ByteString.CopyFrom(JsonData.CanonicalBytes(_game!.Observe())) : null;
        var projections = new List<Projection>(_seats.Count);
        foreach (var seat in _seats)
        {
            var observation = shared ?? ByteString.CopyFrom(JsonData.CanonicalBytes(view!.ObserveFor(seat.Index)));
            var visible = view == null ? events : view.EventsFor(seat.Index, events);
            var receipt = newReceipt(seat) ?? seat.Commands.Last;
            bool publish = visible.GetArrayLength() > 0 && seat.Online;
            // 查询和重连的基线不带事件，但要容纳最长的请求 ID。
            var baseline = BuildFrame(seat, version, observation, receipt, EmptyEvents);
            RequireEncodable(LongestRequestId, WorkerWire.Snapshot(route, baseline));
            RoomPublication? publication = null;
            if (publish)
            {
                var frame = BuildFrame(seat, version, observation, receipt, visible);
                RequireEncodable(null, WorkerWire.Snapshot(route, frame));
                publication = new RoomPublication(seat.Player, seat.Connection!, frame);
            }
            projections.Add(new Projection(seat, observation, publication));
        }
        return projections;
    }

    private void CommitViews(FrameVersion version, List<Projection> views)
    {
        if (version.Status == "Finished" || _inputs.Count > 0 || _committedTick == null)
        {
            _activityDeadline = After(version.Status == "Finished" ? 120 : 1800);
        }
        _committedTick = version.Tick;
        _status = version.Status;
        _reason = version.Reason;
        foreach (var view in views)
        {
            view.Seat.Observation = view.Observation;
            if (view.Publication is { } publication)
            {
                _eventFrames.Add(publication);
            }
        }
    }

    internal RoomPublication[] CollectPublications(Guid? omitCurrent = null)
    {
        var frames = new List<RoomPublication>(_eventFrames);
        _eventFrames.Clear();
        _eventBytes = 0;
        foreach (var seat in _seats.Where(s => s.Online && s.Player != omitCurrent))
        {
            frames.Add(new RoomPublication(seat.Player, seat.Connection!, Snapshot(seat)));
        }
        return frames.ToArray();
    }
}

internal sealed record RoomPublication(Guid Player, ConnectionRoute Connection, RoomFrame Frame);
