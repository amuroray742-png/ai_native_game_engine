using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AiNative.Server.Game;
using AiNative.Server.Protocol.Messages;
using Google.Protobuf;

namespace AiNative.Server.Rooms
{
    /// <summary>只在 DedicatedThreadActor 的线程访问，包括创建、编码公开观察与释放。</summary>
    internal abstract class TwoPlayerRoomState : IRoomBehavior<TwoPlayerRoomState>
    {
        private sealed class Outstanding(RoomInput input, TaskCompletionSource<RoomCommandReply> completion)
        {
            public RoomInput Input { get; } = input;
            public TaskCompletionSource<RoomCommandReply> Completion { get; } = completion;
            public RoomCommandReply? Result;
        }

        private sealed class Seat(Guid player, int index)
        {
            public Guid Player { get; } = player;
            public int Index { get; } = index;
            public ConnectionRoute? Binding;
            public bool Connected;
            public bool Synchronized;
            public bool Left;
            public LeaveReceipt? LeaveReceipt;
            public long? RecoveryStarted;
            public readonly SeatCommandHistory Commands = new();
            public readonly Queue<Outstanding> Frames = new();
        }

        private readonly List<Seat> _seats = new(2);
        private readonly RoomRoute _route;
        private readonly ByteString _configuration;
        private readonly TwoPlayerRoom _room;
        protected readonly TimeProvider Clock;
        private ITimer? _timer;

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

        protected TwoPlayerRoomState(TwoPlayerRoom room, RoomRoute route, ByteString configuration, TimeProvider clock)
        {
            _room = room;
            _route = route;
            _configuration = configuration;
            Clock = clock;
        }

        protected long? Tick => _tick;
        protected long Revision => _revision;
        protected string Status => _status;
        protected string? EndReason => _endReason;
        protected bool ControlAvailable => _controlAvailable;

        protected void RecordActivity() => _lastActivity = Clock.GetTimestamp();
        protected void FinishGame(string reason)
        {
            _status = "Finished";
            _endReason = reason;
            _finished = Clock.GetTimestamp();
        }

        protected void PublishFrame(long tick, ByteString observation)
        {
            _tick = tick;
            _observation = observation;
            _revision++;
        }

        protected abstract ByteString? StartGame();
        protected abstract void DisposeGame();
        protected abstract RoomCommandReply? Apply(RoomInput request, int seat, Action<RoomCommandReply> complete);

        protected virtual TimeSpan NextWake(TimeSpan deadline) => deadline;
        protected virtual void Pump() { }
        protected virtual void ControlChanging(bool available) { }
        protected virtual void RunningChanged() { }
        protected virtual bool RecordRejection(RoomInput request, RoomCommandReply reply) => true;
        protected virtual void FinishTrace(bool faulted) { }
        protected virtual void PublishTrace(string? failure) { }

        public void OnStart()
        {
            try
            {
                _waitingSince = Clock.GetTimestamp();
                _timer = Clock.CreateTimer(_ => _room.WakeDeadline(), null, TimeSpan.FromSeconds(300), Timeout.InfiniteTimeSpan);
            }
            catch
            {
                _status = "Faulted";
                _endReason = "SimulationFaulted";
                throw;
            }
        }

        public void OnMessage(Action<TwoPlayerRoomState> operation)
        {
            try
            {
                operation(this);
                if (Terminal)
                { return; }
                var remaining = NextWake(Deadline().Remaining);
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
                { FinishTrace(faulted: _status == "Faulted"); }
                finally
                {
                    try
                    { _timer?.Dispose(); }
                    finally { DisposeGame(); }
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
                { _endReason = _room.Overloaded ? "RoomOverloaded" : "ServerStopping"; }
                PublishTrace(_status == "Faulted" || _room.Overloaded ? _endReason : null);
                if (_status != "Closed")
                { _status = "Closed"; _revision++; }
                foreach (Seat seat in _seats)
                {
                    _room.CloseMember(seat.Player, new ClosedMember(seat.Binding, seat.Connected && !seat.Left,
                        Snapshot(seat), seat.LeaveReceipt));
                }
                _room.CompleteClose(Snapshot());
            }
        }

        public void Terminate(string reason, bool faulted)
        {
            if (Terminal)
            { return; }
            _status = faulted ? "Faulted" : "Closed";
            _endReason = reason;
            _revision++;
            _room.RequestStop();
        }

        private (TimeSpan Remaining, string Reason) Deadline()
        {
            if (_finished.HasValue)
            {
                return (TimeSpan.FromSeconds(120) - Clock.GetElapsedTime(_finished.Value), _endReason!);
            }
            if (_status == "Running")
            {
                return (TimeSpan.FromSeconds(1800) - Clock.GetElapsedTime(_lastActivity!.Value), "IdleTimeout");
            }
            TimeSpan? remaining = _waitingSince.HasValue ? TimeSpan.FromSeconds(300) - Clock.GetElapsedTime(_waitingSince.Value) : null;
            string reason = "WaitingTimeout";
            foreach (Seat seat in _seats)
            {
                if (!seat.RecoveryStarted.HasValue)
                { continue; }
                TimeSpan recovery = TimeSpan.FromSeconds(120) - Clock.GetElapsedTime(seat.RecoveryStarted.Value);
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
            if (_room.Overloaded)
            { Terminate("RoomOverloaded", faulted: true); return; }
            Pump();
            var (remaining, reason) = Deadline();
            if (remaining <= TimeSpan.Zero)
            { Terminate(reason, faulted: false); }
        }

        internal RoomFrame SetControlAvailable(bool available)
        {
            ControlChanging(available);
            _controlAvailable = available;
            return Snapshot();
        }

        internal RoomFrame Admit(Guid player)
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
                _waitingSince = Clock.GetTimestamp();
                _observation = StartGame();
                if (Terminal)
                { return Snapshot(admitted); }
                _tick = 0;
                _seats[0].Synchronized = false;
            }
            _revision++;
            return Snapshot(admitted);
        }

        private Seat Member(Guid player) =>
            _seats.Find(seat => seat.Player == player && !seat.Left) ?? throw new RoomAdmissionException("NotRoomMember");

        internal RoomFrame MemberSnapshot(Guid player) => Snapshot(Member(player));
        internal RoomFrame MemberSnapshot(Guid player, ConnectionRoute connection) => Snapshot(Bound(player, connection));
        internal RoomFrame Snapshot() => Snapshot(null);

        private RoomFrame Snapshot(Seat? seat)
        {
            var players = _seats.Where(item => !item.Left).Select(item =>
                new RoomMember(item.Player, item.Index, item.Connected && item.Synchronized)).ToArray();
            return new RoomFrame(_status, _endReason, _revision, _tick, _configuration, _observation, seat?.Index,
                Array.AsReadOnly(players), seat?.Commands.Sequence ?? 0, seat?.Commands.Last);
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

        internal RoomFrame Bind(Guid player, ConnectionRoute connection)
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
                seat.RecoveryStarted ??= Clock.GetTimestamp();
            }
            seat.Binding = connection;
            seat.Connected = true;
            seat.Synchronized = false;
            RefreshStatus();
            _revision++;
            return Snapshot(seat);
        }

        internal RoomFrame Synchronize(Guid player, ConnectionRoute connection)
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

        internal (RoomFrame Snapshot, bool Changed) AbandonAdmission(Guid player, ConnectionRoute connection)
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

        internal RoomFrame Disconnect(Guid player, ConnectionRoute connection)
        {
            Seat seat = Bound(player, connection);
            Disconnect(seat);
            return Snapshot(seat);
        }

        private void Disconnect(Seat seat)
        {
            seat.Connected = false;
            seat.Synchronized = false;
            seat.RecoveryStarted ??= Clock.GetTimestamp();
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
            else if (_tick.HasValue && _seats.TrueForAll(seat => seat.Synchronized))
            {
                _status = "Running";
                _waitingSince = null;
                _lastActivity ??= Clock.GetTimestamp();
            }
            else
            { _status = "WaitingForPlayers"; }
            if (wasRunning != (_status == "Running"))
            { RunningChanged(); }
        }

        internal RoomFrame Leave(Guid player, ConnectionRoute connection)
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
            { Terminate(_endReason!, faulted: false); }
            else
            { _revision++; }
            seat.LeaveReceipt = new LeaveReceipt(Clock, Clock.GetTimestamp(), Snapshot(seat));
            return seat.LeaveReceipt.Reply;
        }

        internal Task<RoomCommandReply> Submit(RoomInput request)
        {
            var pending = new TaskCompletionSource<RoomCommandReply>(TaskCreationOptions.RunContinuationsAsynchronously);
            RoomCommandReply? reply = Process(request, pending);
            if (reply == null)
            { return pending.Task; }
            if (reply.InputSequence == null && !RecordRejection(request, reply))
            { Terminate("RoomOverloaded", faulted: true); }
            return Task.FromResult(reply);
        }

        private RoomCommandReply? Process(RoomInput request, TaskCompletionSource<RoomCommandReply> pending)
        {
            RoomCommandReply DenyAccess(string code) => new(request.RequestId, request.RequestSequence,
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
            if (seat.Frames.Count != 0 && request.RequestSequence > seat.Commands.Sequence)
            {
                foreach (var frame in seat.Frames)
                {
                    if (frame.Input.RequestSequence != request.RequestSequence)
                    { continue; }
                    if (frame.Input.Digest != request.Digest)
                    { Disconnect(seat); return Reject(request, "SequenceConflict"); }
                    _ = ReplayPendingAsync(frame.Completion.Task, pending, request.RequestId);
                    return null;
                }
                if (!request.SupportsScheduledInput || seat.Frames.Count >= AiNative.Multiplayer.Protocol.Serialization.MultiplayerCodec.MaximumPipelinedCommands)
                { return Reject(request, "Busy"); }
                if (request.RequestSequence - seat.Commands.Sequence != seat.Frames.Count + 1)
                { return Reject(request, "SequenceGap"); }
                return SubmitFrame();
            }
            string? error = seat.Commands.Check(request, out var replay);
            if (replay != null)
            { return replay; }
            if (error != null)
            {
                if (error == "SequenceConflict")
                { Disconnect(seat); }
                return Reject(request, error);
            }

            if (request.SupportsScheduledInput && _status == "Running")
            { return SubmitFrame(); }
            RoomCommandReply? result = _status == "Running" ? Apply(request, seat.Index, Complete)
                : Reject(request, "RoomNotRunning", consumed: true);
            if (result?.Consumed == true)
            { seat.Commands.Remember(request, result); }
            return result;

            RoomCommandReply? SubmitFrame()
            {
                var entry = new Outstanding(request, pending);
                seat.Frames.Enqueue(entry);
                RoomCommandReply? immediate = Apply(request, seat.Index, Settle);
                if (immediate != null)
                { Settle(immediate); }
                return null;

                void Settle(RoomCommandReply value)
                {
                    entry.Result = value;
                    long? settledThrough = null;
                    while (seat.Frames.TryPeek(out var first) && first.Result != null)
                    {
                        seat.Frames.Dequeue();
                        // A rejection behind a queued frame cannot advertise an older snapshot watermark.
                        if (settledThrough.HasValue && first.Result.Tick < settledThrough)
                        { first.Result = first.Result with { Tick = settledThrough }; }
                        settledThrough = first.Result.Tick;
                        seat.Commands.Remember(first.Input, first.Result);
                        first.Completion.TrySetResult(first.Result);
                    }
                }
            }

            void Complete(RoomCommandReply reply)
            {
                seat.Commands.Remember(request, reply);
                pending.TrySetResult(reply);
            }
        }

        private static async Task ReplayPendingAsync(Task<RoomCommandReply> original, TaskCompletionSource<RoomCommandReply> retry, string id)
        {
            try
            { retry.TrySetResult((await original) with { RequestId = id }); }
            catch (Exception error) { retry.TrySetException(error); }
        }

        protected RoomCommandReply Reject(RoomInput request, string code, bool consumed = false) =>
            new(request.RequestId, request.RequestSequence, code, consumed, null, _tick, null, null, _revision);
    }
}
