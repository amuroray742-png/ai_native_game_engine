using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AiNative.Core;
using AiNative.GridGame.Hosting;
using AiNative.GridGame.Multiplayer.Protocol;
using AiNative.Server.Diagnostics;
using AiNative.Server.Game;
using AiNative.Server.Protocol.Messages;
using Google.Protobuf;

namespace AiNative.GridGame.Server
{
    /// <summary>只在 DedicatedThreadActor 的线程访问，包括创建、编码公开观察与释放。</summary>
    internal sealed class GridGameRoomState : IRoomBehavior<GridGameRoomState>
    {
        private sealed class Seat(Guid player, int index)
        {
            public Guid Player { get; } = player;
            public int Index { get; } = index;
            public ConnectionRoute? Binding;
            public bool Connected;
            public bool Synchronized;
            public bool Left;
            public GridLeaveReceipt? LeaveReceipt;
            public long? RecoveryStarted;
            public string? Digest;
            public GridRoomReply? Result;
            public long HighWater => Result?.RequestSequence ?? 0;
        }

        private readonly List<Seat> _seats = new(2);
        private readonly RoomRoute _route;
        private readonly ByteString _board;
        private readonly Func<GridHost>? _createHost;
        private readonly TimeProvider _clock;
        private readonly Action _requestStop;
        private readonly Action _wakeDeadline;
        private readonly Func<bool> _overloaded;
        private readonly TaskCompletionSource<GridRoomSnapshot> _closed;
        private readonly Dictionary<Guid, GridClosedMember> _closedMembers;
        private ITimer? _timer;
        private GridHost? _host;
        private readonly GridRoomTrace? _trace;
        private readonly JsonElement _configuration;
        private readonly Func<IRealtimeRoomGame>? _startRealtime;
        private readonly Action? _frameReady;
        private IRealtimeRoomGame? _realtime;
        private long _previousTime;
        private double _accumulatedSeconds;
        private const double StepSeconds = 1d / 60;

        private long? _waitingSince;
        private long? _lastActivity;
        private long? _finished;
        private long _revision;
        private long? _tick;
        private ByteString? _observation;
        private string _status = "WaitingForPlayers";
        private string? _endReason;
        private bool _controlAvailable = true;
        private bool Terminal => _status is "Closed" or "Faulted";

        internal GridGameRoomState(RoomRoute route, ByteString board, Func<GridHost>? createHost, TimeProvider clock,
            Action requestStop, Action wakeDeadline, Func<bool> overloaded, TaskCompletionSource<GridRoomSnapshot> closed,
            Dictionary<Guid, GridClosedMember> closedMembers, GridRoomTrace? trace, JsonElement configuration,
            Func<IRealtimeRoomGame>? startRealtime = null, Action? frameReady = null)
        {
            _route = route;
            _board = board;
            _createHost = createHost;
            _clock = clock;
            _requestStop = requestStop;
            _wakeDeadline = wakeDeadline;
            _overloaded = overloaded;
            _closed = closed;
            _closedMembers = closedMembers;
            _trace = trace;
            _configuration = configuration;
            _startRealtime = startRealtime;
            _frameReady = frameReady;
        }

        public void OnStart()
        {
            try
            {
                _waitingSince = _clock.GetTimestamp();
                _timer = _clock.CreateTimer(_ => _wakeDeadline(), null, TimeSpan.FromSeconds(300), Timeout.InfiniteTimeSpan);
            }
            catch
            {
                _status = "Faulted";
                _endReason = "SimulationFaulted";
                throw;
            }
        }

        public void OnMessage(Action<GridGameRoomState> operation)
        {
            try
            {
                operation(this);
                if (Terminal)
                { return; }
                var remaining = Deadline().Remaining;
                if (ShouldStep)
                { remaining = TimeSpan.FromSeconds(Math.Max(0.001, StepSeconds - _accumulatedSeconds)); }
                _timer!.Change(remaining <= TimeSpan.Zero ? TimeSpan.Zero : remaining, Timeout.InfiniteTimeSpan);
            }
            catch
            {
                Terminate("SimulationFaulted", faulted: true);
                throw;
            }
        }

        public void OnStop()
        {
            try
            {
                try
                { _trace?.Finish(faulted: _status == "Faulted"); }
                finally
                {
                    try
                    { _timer?.Dispose(); }
                    finally { _host?.Dispose(); _realtime?.Dispose(); }
                }
            }
            catch
            {
                _status = "Faulted";
                _endReason = "SimulationFaulted";
                throw;
            }
            finally
            {
                if (!Terminal)
                { _endReason = _overloaded() ? "RoomOverloaded" : "ServerStopping"; }
                _trace?.Publish(_status == "Faulted" || _overloaded() ? _endReason : null);
                if (_status != "Closed")
                { _status = "Closed"; _revision++; }
                foreach (Seat seat in _seats)
                {
                    _closedMembers.Add(seat.Player, new GridClosedMember(seat.Binding, seat.Connected && !seat.Left,
                        Snapshot(seat), seat.LeaveReceipt));
                }
                _closed.TrySetResult(Snapshot());
            }
        }

        public void Terminate(string reason, bool faulted)
        {
            if (Terminal)
            { return; }
            _status = faulted ? "Faulted" : "Closed";
            _endReason = reason;
            _revision++;
            _requestStop();
        }

        private (TimeSpan Remaining, string Reason) Deadline()
        {
            if (_finished.HasValue)
            {
                return (TimeSpan.FromSeconds(120) - _clock.GetElapsedTime(_finished.Value), "GameWon");
            }
            if (_status == "Running")
            {
                return (TimeSpan.FromSeconds(1800) - _clock.GetElapsedTime(_lastActivity!.Value), "IdleTimeout");
            }
            TimeSpan? remaining = _waitingSince.HasValue ? TimeSpan.FromSeconds(300) - _clock.GetElapsedTime(_waitingSince.Value) : null;
            string reason = "WaitingTimeout";
            foreach (Seat seat in _seats)
            {
                if (!seat.RecoveryStarted.HasValue)
                { continue; }
                TimeSpan recovery = TimeSpan.FromSeconds(120) - _clock.GetElapsedTime(seat.RecoveryStarted.Value);
                if (!remaining.HasValue || recovery < remaining.Value)
                {
                    remaining = recovery;
                    reason = "ReconnectTimeout";
                }
            }
            // 首次 Running 后只有正在恢复的席位能让房间再次进入等待状态。
            return (remaining ?? throw new InvalidOperationException("等待中的房间缺少期限。"), reason);
        }

        public void CheckDeadline()
        {
            if (Terminal)
            { return; }
            if (_overloaded())
            { Terminate("RoomOverloaded", faulted: true); return; }
            PumpRealtime();
            var (remaining, reason) = Deadline();
            if (remaining <= TimeSpan.Zero)
            { Terminate(reason, faulted: false); }
        }

        private bool ShouldStep => _realtime is { Paused: false } && _status == "Running" && _controlAvailable;

        private void ResetClock()
        {
            _previousTime = _clock.GetTimestamp();
            _accumulatedSeconds = 0;
        }

        private void PumpRealtime()
        {
            if (!ShouldStep)
            { return; }
            long now = _clock.GetTimestamp();
            _accumulatedSeconds += _clock.GetElapsedTime(_previousTime, now).TotalSeconds;
            _previousTime = now;
            for (int steps = 0; steps < 4 && _accumulatedSeconds >= StepSeconds; steps++)
            {
                _accumulatedSeconds -= StepSeconds;
                _realtime!.Step();
                if (_realtime.Tick % 3 == 0)
                { PublishRealtime(); }
            }
        }

        private void PublishRealtime()
        {
            _tick = _realtime!.Tick;
            _observation = _realtime.Capture();
            _revision++;
            _frameReady!();
        }

        internal GridRoomSnapshot SetControlAvailable(bool available)
        {
            if (!available)
            { _realtime?.CancelPending("ControlUnavailable"); }
            if (_controlAvailable != available)
            { ResetClock(); }
            _controlAvailable = available;
            return Snapshot();
        }

        internal GridRoomSnapshot Admit(Guid player)
        {
            if (Terminal)
            { throw new RoomAdmissionException("RoomLost"); }
            if (!_controlAvailable)
            { throw new RoomAdmissionException("ControlUnavailable"); }
            Seat? existing = _seats.Find(seat => seat.Player == player);
            if (existing != null && !existing.Left)
            { return Snapshot(existing); }
            if (_seats.Count == 2)
            { throw new RoomAdmissionException("RoomFull"); }
            if (player == Guid.Empty)
            { throw new RoomAdmissionException("InvalidMessage"); }
            var admitted = new Seat(player, _seats.Count);
            _seats.Add(admitted);
            if (_seats.Count == 2)
            {
                _waitingSince = _clock.GetTimestamp();
                if (_startRealtime != null)
                {
                    _realtime = _startRealtime();
                    _observation = _realtime.Capture();
                }
                else
                {
                    try
                    {
                        _host = _createHost!();
                        if (_host.Tick != 0 || _host.Submitted != 0 || _host.Processed != 0 || _host.Pending != 0)
                        {
                            Terminate("SimulationFaulted", faulted: true);
                            return Snapshot(admitted);
                        }
                    }
                    catch { Terminate("SimulationFaulted", faulted: true); return Snapshot(admitted); }
                    try
                    {
                        _observation = GridWire.EncodeObservation(_host.CaptureObservation().State);
                        _trace?.Start(_configuration, _host);
                    }
                    catch { Terminate("ResultEncodingFailed", faulted: true); return Snapshot(admitted); }
                }
                _tick = 0;
                _seats[0].Synchronized = false;
            }
            _revision++;
            return Snapshot(admitted);
        }

        private Seat Member(Guid player) =>
            _seats.Find(seat => seat.Player == player && !seat.Left) ?? throw new RoomAdmissionException("NotRoomMember");

        internal GridRoomSnapshot MemberSnapshot(Guid player) => Snapshot(Member(player));
        internal GridRoomSnapshot MemberSnapshot(Guid player, ConnectionRoute connection) => Snapshot(Bound(player, connection));
        internal GridRoomSnapshot Snapshot() => Snapshot(null);

        private GridRoomSnapshot Snapshot(Seat? seat)
        {
            var players = _seats.Where(item => !item.Left).Select(item =>
                new GridRoomPlayer(item.Player, item.Index, item.Connected && item.Synchronized)).ToArray();
            return new GridRoomSnapshot(_status, _endReason, _revision, _tick, _board, _observation, seat?.Index,
                Array.AsReadOnly(players), seat?.HighWater ?? 0, seat?.Result);
        }

        private Seat Bound(Guid player, ConnectionRoute connection)
        {
            if (Terminal)
            { throw new RoomAdmissionException("RoomLost"); }
            Seat seat = Member(player);
            if (!seat.Connected || seat.Binding != connection)
            { throw new RoomAdmissionException("StaleConnection"); }
            return seat;
        }

        internal GridRoomSnapshot Bind(Guid player, ConnectionRoute connection)
        {
            if (Terminal)
            { throw new RoomAdmissionException("RoomLost"); }
            Seat seat = Member(player);
            if (seat.Binding != null)
            {
                if (seat.Binding == connection && seat.Connected)
                { return Snapshot(seat); }
                if (connection.ConnectionGeneration <= seat.Binding.ConnectionGeneration)
                { throw new RoomAdmissionException("StaleConnection"); }
                seat.RecoveryStarted ??= _clock.GetTimestamp();
            }
            seat.Binding = connection;
            seat.Connected = true;
            seat.Synchronized = false;
            RefreshStatus();
            _revision++;
            return Snapshot(seat);
        }

        internal GridRoomSnapshot Synchronize(Guid player, ConnectionRoute connection)
        {
            Seat seat = Bound(player, connection);
            if (!seat.Synchronized)
            {
                seat.Synchronized = true;
                seat.RecoveryStarted = null;
                RefreshStatus();
                _revision++;
            }
            return Snapshot(seat);
        }

        internal (GridRoomSnapshot Snapshot, bool Changed) AbandonAdmission(Guid player, ConnectionRoute connection)
        {
            if (Terminal)
            { throw new RoomAdmissionException("RoomLost"); }
            Seat seat = Member(player);
            if (seat.Binding != null && seat.Binding != connection)
            { throw new RoomAdmissionException("StaleConnection"); }
            bool changed = seat.Binding == null || seat.Connected;
            if (changed)
            {
                // 入席已提交，但 Auth 的初次 Bind 可能仍在途中。保留断开代次以拒绝其迟到绑定。
                seat.Binding = connection;
                Disconnect(seat);
            }
            return (Snapshot(seat), changed);
        }

        internal GridRoomSnapshot Disconnect(Guid player, ConnectionRoute connection)
        {
            Seat seat = Bound(player, connection);
            Disconnect(seat);
            return Snapshot(seat);
        }

        private void Disconnect(Seat seat)
        {
            seat.Connected = false;
            seat.Synchronized = false;
            seat.RecoveryStarted ??= _clock.GetTimestamp();
            RefreshStatus();
            _revision++;
        }

        private void RefreshStatus()
        {
            if (_finished.HasValue)
            { return; }
            bool wasRunning = _status == "Running";
            if (_seats.Exists(seat => seat.RecoveryStarted.HasValue))
            { _status = "WaitingForReconnect"; }
            else if ((_host != null || _realtime != null) && _seats.TrueForAll(seat => seat.Synchronized))
            {
                _status = "Running";
                _waitingSince = null;
                _lastActivity ??= _clock.GetTimestamp();
            }
            else
            { _status = "WaitingForPlayers"; }
            if (_realtime != null && wasRunning != (_status == "Running"))
            {
                if (!ShouldStep)
                { _realtime.CancelPending("RoomNotRunning"); }
                ResetClock();
                PublishRealtime();
            }
        }

        internal GridRoomSnapshot Leave(Guid player, ConnectionRoute connection)
        {
            Seat? previous = _seats.Find(item => item.Player == player && item.Left);
            if (previous != null)
            {
                if (previous.Binding != connection)
                { throw new RoomAdmissionException("StaleConnection"); }
                if (!previous.LeaveReceipt!.IsCurrent)
                { throw new RoomAdmissionException("NotRoomMember"); }
                return previous.LeaveReceipt.Reply;
            }
            Seat seat = Bound(player, connection);
            seat.Left = true;
            if (!_finished.HasValue)
            { Terminate("PlayerLeft", faulted: false); }
            else if (_seats.TrueForAll(item => item.Left))
            { Terminate("GameWon", faulted: false); }
            else
            { _revision++; }
            seat.LeaveReceipt = new GridLeaveReceipt(_clock, _clock.GetTimestamp(), Snapshot(seat));
            return seat.LeaveReceipt.Reply;
        }

        internal Task<GridRoomReply> Submit(GridRoomRequest request)
        {
            var pending = new TaskCompletionSource<GridRoomReply>(TaskCreationOptions.RunContinuationsAsynchronously);
            GridRoomReply? reply = Process(request, pending);
            if (reply == null)
            { return pending.Task; }
            if (_trace != null && reply.InputSequence == null && !_trace.RecordRejection(request, reply, _tick, _revision))
            { Terminate("RoomOverloaded", faulted: true); }
            return Task.FromResult(reply);
        }

        private GridRoomReply? Process(GridRoomRequest request, TaskCompletionSource<GridRoomReply> pending)
        {
            GridRoomReply DenyAccess(string code) => new(request.RequestId, request.RequestSequence,
                code, false, null, null, null, null, 0);
            if (!_controlAvailable)
            { return DenyAccess("ControlUnavailable"); }
            if (_route != request.Route)
            { return DenyAccess("StaleRoute"); }
            if (Terminal)
            { return DenyAccess("RoomLost"); }
            Seat? seat = _seats.Find(item => item.Player == request.PlayerId && !item.Left);
            if (seat == null)
            { return DenyAccess("NotRoomMember"); }
            if (!seat.Connected || seat.Binding != request.Connection)
            { return DenyAccess("StaleConnection"); }
            if (!seat.Synchronized)
            { return DenyAccess("RoomNotRunning"); }
            GridRoomReply Reject(string code, bool consumed = false) => new(request.RequestId, request.RequestSequence,
                code, consumed, null, _tick, null, null, _revision);
            if (request.RequestSequence == seat.HighWater && seat.Result != null)
            {
                if (seat.Digest == request.Digest)
                { return seat.Result with { RequestId = request.RequestId }; }
                Disconnect(seat);
                return Reject("SequenceConflict");
            }
            if (request.RequestSequence <= seat.HighWater)
            { return Reject("SequenceTooOld"); }
            if (request.RequestSequence - seat.HighWater != 1)
            { return Reject("SequenceGap"); }

            GridRoomReply result;
            if (_status != "Running")
            { result = Reject("RoomNotRunning", consumed: true); }
            else if (_realtime != null)
            {
                _realtime.Submit(request, seat.Index, (error, input) =>
                {
                    if (error == null)
                    { _lastActivity = _clock.GetTimestamp(); }
                    if (!input.HasValue && error == null)
                    { ResetClock(); PublishRealtime(); }
                    var reply = new GridRoomReply(request.RequestId, request.RequestSequence, error ?? "Ok",
                        true, input, _realtime.Tick, error == null, error, _revision);
                    seat.Digest = request.Digest;
                    seat.Result = reply;
                    pending.TrySetResult(reply);
                });
                return null;
            }
            else if (request.Prepare(seat.Index == 0 ? Side.A : Side.B) is not GridCommand command)
            { result = Reject("InvalidCommand", consumed: true); }
            else if (_tick != request.ExpectedTick)
            { result = Reject("StaleTick", consumed: true); }
            else if (_trace != null && !_trace.CanSubmit())
            {
                Terminate("RoomOverloaded", faulted: true);
                return Reject("RoomLost");
            }
            else
            { result = Advance(request, command, seat.Index); }

            seat.Digest = request.Digest;
            seat.Result = result with { Events = null, Observation = null, ActorSeat = null, Status = null, EndReason = null };
            return result;
        }

        private GridRoomReply Advance(GridRoomRequest request, GridCommand command, int actorSeat)
        {
            GridHost host = _host!;
            long sequence = host.Submit(command);
            _trace?.Submitted(request, command, sequence, _revision);
            long start = ServerMetrics.Start(ServerMetrics.Simulation);
            TickResult<GridGameView> frame = host.AdvanceTick();
            ServerMetrics.Finish(ServerMetrics.Simulation, start);
            ByteString events;
            ByteString observation;
            try
            {
                _trace?.Advanced(host.EncodeTick(frame));
                events = GridWire.EncodeEvents(frame.Events);
                observation = GridWire.EncodeObservation(frame.Observation.State);
            }
            catch
            {
                Terminate("ResultEncodingFailed", faulted: true);
                throw;
            }
            InputResult input = frame.Inputs[0];
            if (input.Result.Succeeded)
            { _lastActivity = _clock.GetTimestamp(); }
            if (frame.Observation.State.Winner.HasValue)
            {
                _status = "Finished";
                _endReason = "GameWon";
                _finished = _clock.GetTimestamp();
            }
            _tick = frame.Tick;
            _observation = observation;
            _revision++;
            return new GridRoomReply(request.RequestId, request.RequestSequence,
                input.Result.Succeeded ? "Ok" : "RuleRejected", true, input.Sequence, _tick,
                input.Result.Succeeded, input.Result.Error, _revision, events, observation, actorSeat, _status, _endReason);
        }
    }
}
