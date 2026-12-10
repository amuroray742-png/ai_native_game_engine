#nullable enable
using System;
using System.Collections.Generic;
using AiNative.Hosting;
using AiNative.Multiplayer.Protocol.Wire;
using AiNative.Multiplayer.Protocol.Serialization;
using AiNative.Physics;
using AiNative.Physics.Jolt;
using AiNative.PhysicsSandbox.Hosting;
using AiNative.PhysicsSandbox.Multiplayer.Protocol;
using AiNative.PhysicsSandbox.Multiplayer.Protocol.Wire;
using AiNative.Unity.Multiplayer;
using AiNative.UnityCore.Network;
using Cysharp.Threading.Tasks;
using Google.Protobuf;
using SandboxAction = AiNative.PhysicsSandbox.Multiplayer.Protocol.Wire.Action;
using Receipt = AiNative.Multiplayer.Protocol.Wire.CommandResult;

namespace AiNative.Examples.PhysicsPlay
{
    internal sealed class SandboxRemoteSession : RoomClientSession
    {
        private readonly Queue<(double Due, UniTaskCompletionSource Ready)> _outbound = new();
        private readonly Queue<(double Arrival, double Due, long Generation, byte[] Bytes)> _inbound = new();
        internal const int MaxSimulatedDelayMs = 500;
        internal int SimulatedDownlinkMs { get; set; }
        internal int SimulatedUplinkMs { get; set; }
        private readonly JoltWorldFactory _factory = new JoltWorldFactory();
        private static RealtimePrediction<SandboxPredictedBodies, Command> CreatePrediction(bool arena) =>
            new((world, command) => world.Push(command), world => world.Step(), arena ? SandboxInputFrame.MaximumLead :
                SandboxWire.PushHistorySteps + MaxSimulatedDelayMs * PhysicsSandboxModule.TicksPerSecond / 1000, useTargetSteps: arena);
        private RealtimePrediction<SandboxPredictedBodies, Command> _prediction = CreatePrediction(false);
        private bool _usesArenaPredictor;
        private int _budgetFrame = -1, _stepsRemaining;
        private long _furthestPredicted;
        internal long ForwardSteps { get; private set; }
        internal long CorrectionSteps { get; private set; }
        internal long MatchedSnapshots { get; private set; }
        internal long RebasedSnapshots { get; private set; }
        private readonly InputTargetClock _inputClock;
        private readonly ButtonInputSender _inputSender;
        private readonly Func<Command?>? _readHeldInput;
        private Command? _lastHeldInput;
        private int _frameSeat;
        private long _lastTarget;
        private Command? _collected;
        private SandboxAction _queuedControl;
        private long _collectedLocalStep, _collectedSequence;
        private bool _delayedView;
        private long _next, _processed, _frameProcessed, _localToServerSteps;
        internal readonly SandboxConfirmedPlayback ConfirmedPlayback = new SandboxConfirmedPlayback();
        private double _frameQueueSeconds, _snapshotQueueSeconds;
        internal SnapshotClock Clock { get; private set; }
        private bool _hasMotion, _replayingServerSteps;
        internal SandboxRemoteSession(IMessageClient client, int resendIntervalSteps = ButtonInputSender.DefaultResendIntervalSteps,
            Func<Command?>? readHeldInput = null, int inputSlackSteps = InputTargetClock.DefaultSlackSteps) : base(client, "physics-sandbox", "2")
        {
            _inputSender = new ButtonInputSender(resendIntervalSteps);
            _readHeldInput = readHeldInput;
            _inputClock = new InputTargetClock(PhysicsSandboxModule.TicksPerSecond, SandboxInputFrame.MaximumLead, inputSlackSteps);
            Changed += ResetUnavailablePrediction;
        }
        protected override string PayloadError => "InvalidSandboxPayload";
        protected override bool UsesContinuousSnapshots => true;
        internal bool CanAct => CanSendCommand && Generation != 0;
        internal bool CanStartMatch => CanSendRoomRequest && Status == "WaitingForPlayers" && Seat == 0 &&
            ReadyPlayerCount >= 2 && ReadyPlayerCount == PlayerCount;
        internal bool ArenaMatch => MotionFrame != null && MotionFrame.Players.Count != 0;
        internal bool ArenaStopped { get; private set; }
        internal bool CanSteer { get; private set; }
        internal long NextJumpTick { get; private set; }
        internal int JumpCooldownSeconds => (int)Math.Ceiling(Math.Max(0L, NextJumpTick - (Tick ?? 0)) /
            (double)AiNative.PhysicsSandbox.ArenaRules.TicksPerSecond);
        internal UniTask StartMatchAsync() => SendCommandAsync(new Command
            { Generation = 1, Action = SandboxAction.StartMatch }.ToByteString(), waitingForStart: true);
        internal bool CanPush => _inputClock.HasSnapshot && Generation != 0 && !Paused && CanPipelineCommand && LastReservedStep - Clock.Tick < SandboxInputFrame.MaximumLead &&
            (!_prediction.HasPending || _next - _processed < MultiplayerCodec.MaximumPipelinedCommands);
        internal ulong Generation { get; private set; }
        internal bool Paused { get; private set; }
        internal IReadOnlyList<ObservedBody> Bodies { get; private set; } = Array.Empty<ObservedBody>();
        internal event System.Action? Frame;
        internal long? LastAppliedTick { get; private set; }
        internal World? MotionFrame { get; private set; }
        internal SandboxPredictedBodies? LocalPrediction => _prediction.World;
        internal long? PredictedBallTick => _prediction.World?.PredictsLocalBall == true ? _prediction.Tick : (long?)null;
        internal bool PredictionEnabled { get; private set; } = true;
        internal ArenaPredictionBenchmark? Benchmark { get; set; }

        internal void SetPredictionEnabled(bool enabled)
        {
            if (PredictionEnabled == enabled) { return; }
            PredictionEnabled = enabled;
            _prediction.SetEnabled(enabled && !ArenaStopped);
            if (!enabled)
            {
                ConfirmedPlayback.Reset();
                // The display may have held an older frame while awaiting another local push.
                if (_hasMotion) { CorrectPrediction(Clock.Tick, Bodies, _frameProcessed); }
            }
        }

        protected override async UniTask WriteFrameAsync(IMessageConnection connection, byte[] bytes)
        {
            if (SimulatedUplinkMs > 0 || _outbound.Count > 0)
            {
                var ready = new UniTaskCompletionSource();
                _outbound.Enqueue((UnityEngine.Time.realtimeSinceStartupAsDouble + SimulatedUplinkMs / 1000d, ready));
                await ready.Task;
            }
            await connection.SendAsync(bytes);
        }

        protected override void ReceiveFrame(long generation, ReadOnlySpan<byte> bytes)
        {
            if (SimulatedDownlinkMs == 0 && _inbound.Count == 0)
            {
                _frameQueueSeconds = 0;
                DeliverFrame(generation, bytes);
                return;
            }
            double now = UnityEngine.Time.realtimeSinceStartupAsDouble;
            _inbound.Enqueue((now, now + SimulatedDownlinkMs / 1000d, generation, bytes.ToArray()));
        }

        internal void UpdateNetwork()
        {
            double now = UnityEngine.Time.realtimeSinceStartupAsDouble;
            // Lowering the slider cannot let a newer frame overtake an older frame.
            while (_outbound.Count > 0 && _outbound.Peek().Due <= now)
            {
                _outbound.Dequeue().Ready.TrySetResult();
            }
            while (_inbound.Count > 0 && _inbound.Peek().Due <= now)
            {
                var frame = _inbound.Dequeue();
                _frameQueueSeconds = now - frame.Arrival;
                DeliverFrame(frame.Generation, frame.Bytes);
            }
            FlushButtons(pollHeld: _queuedControl == SandboxAction.None);
            if (_queuedControl != SandboxAction.None && CanAct)
            {
                var key = _queuedControl;
                _queuedControl = SandboxAction.None;
                SubmitAsync(key).Forget();
            }
            PollUplinkLatency();
        }

        protected override void OnDisconnected()
        {
            _queuedControl = SandboxAction.None;
            _inputSender.Resynchronize();
            _inbound.Clear();
            while (_outbound.Count > 0) { _outbound.Dequeue().Ready.TrySetCanceled(); }
        }

        internal IReadOnlyList<ObservedBody>? PredictThrough(long tick)
        {
            using var timing = Benchmark?.Measure();
            if (ArenaMatch)
            {
                if (!CanSteer || !_hasMotion || !PredictionEnabled) { return null; }
                if (_budgetFrame != UnityEngine.Time.frameCount)
                {
                    _budgetFrame = UnityEngine.Time.frameCount;
                    _stepsRemaining = SandboxInputFrame.MaximumLead;
                }
                long start = _prediction.Tick;
                long target = Math.Min(tick, start + _stepsRemaining);
                long replayEnd = Math.Min(_furthestPredicted, target);
                if (start < replayEnd)
                {
                    using var replayTime = Benchmark?.MeasureSteps(replay: true);
                    _prediction.AdvanceTo(replayEnd);
                }
                if (_prediction.Tick < target)
                {
                    using var forwardTime = Benchmark?.MeasureSteps(replay: false);
                    _prediction.AdvanceTo(target);
                }
                long end = _prediction.Tick;
                long repeated = Math.Max(0, Math.Min(end, _furthestPredicted) - start);
                CorrectionSteps += repeated;
                ForwardSteps += end - start - repeated;
                _furthestPredicted = Math.Max(_furthestPredicted, end);
                _stepsRemaining -= (int)(end - start);
            }
            else { _prediction.AdvanceTo(_replayingServerSteps ? checked(tick + _localToServerSteps) : tick); }
            return _prediction.World?.CurrentBodies;
        }

        internal long DisplayTarget(double now)
        {
            if (!ArenaMatch || !_inputClock.HasSnapshot) { return Clock.EstimateTick(now, 24); }
            return _inputClock.Target(now);
        }

        internal void SampleConfirmed(long from, IReadOnlyList<ObservedBody> previous, double ordinaryTick, double now)
        {
            if (Tick.HasValue) { ConfirmedPlayback.Sample(_factory, from, previous, Tick.Value, Bodies, ordinaryTick, now); }
        }

        private long LocalStep => ArenaMatch && _inputClock.HasSnapshot ? _inputClock.Target(UnityEngine.Time.unscaledTimeAsDouble) :
            checked(Clock.EstimateTick(UnityEngine.Time.unscaledTimeAsDouble, SandboxWire.PushHistorySteps - 1) + 1);
        private long LastReservedStep => ArenaMatch && PredictionEnabled ? Math.Max(_prediction.Tick, _lastTarget) : _lastTarget;
        private long NextInputTarget => Math.Max(LastReservedStep + 1, _inputClock.Target(UnityEngine.Time.unscaledTimeAsDouble));
        internal long? ArenaInputTarget => CanSteer && CanPush ? _collected?.TargetTick ?? NextInputTarget : (long?)null;

        private Command NewFrame(long localStep)
        {
            long click = localStep + (long)Math.Round(_snapshotQueueSeconds * Clock.TicksPerSecond);
            return new Command { Buttons = 0, Generation = Generation, PushTick = click,
                TargetTick = NextInputTarget };
        }

        // Collect UI clicks in the same input sample; pressing the same pulse twice requires two distinct steps.
        internal void PressButton(SandboxAction key, ulong target = 0, float x = 0, float z = 0)
        {
            if (SandboxInputFrame.IsControl(key))
            {
                FlushButtons();
                if (CanAct) { SubmitAsync(key).Forget(); }
                else { _queuedControl = key; }
                return;
            }
            if (_collected == null && !CanPush) { return; }
            long local = LocalStep;
            if (_collected != null && (_collectedLocalStep != local || SandboxInputFrame.Has(_collected, key))) { FlushButtons(); }
            if (_collected == null && !CanPush) { return; }
            bool first = _collected == null;
            _collected ??= NewFrame(local);
            _collectedLocalStep = local;
            SandboxInputFrame.Press(_collected, key, target, x, z);
            if (first)
            {
                _collectedSequence = NextCommandSequence;
                if (!ArenaMatch) { Preview(_collected, local, _collectedSequence); }
            }
            else if (!ArenaMatch && _hasMotion) { _prediction.ReplacePending(_collectedSequence, _collected.Clone()); }
        }

        private void FlushButtons(bool pollHeld = false)
        {
            var frame = _collected;
            _collected = null;
            if (frame == null)
            {
                if (pollHeld && CanPush)
                { SendSampleAsync(null, LocalStep, NextCommandSequence).Forget(); }
                return;
            }
            if (CanPipelineCommand && NextCommandSequence == _collectedSequence)
            { SendSampleAsync(frame, _collectedLocalStep, _collectedSequence, previewed: !ArenaMatch).Forget(); }
            else { _prediction.Confirm(_collectedSequence, false, null); }
        }

        internal void PollHeldButtons() => FlushButtons(pollHeld: true);

        internal UniTask SubmitAsync(SandboxAction action, ulong? target = null)
        {
            FlushButtons();
            long local = LocalStep;
            if (SandboxInputFrame.IsControl(action))
            {
                var control = new Command { Buttons = 0, Generation = Generation, TargetTick = Math.Max(1, Clock.Tick + 1) };
                SandboxInputFrame.Press(control, action);
                return SendCommandAsync(control.ToByteString());
            }
            var frame = NewFrame(local);
            SandboxInputFrame.Press(frame, action, target ?? 0);
            return SubmitFrameAsync(frame, local);
        }

        internal UniTask PushHorizontalAsync(ulong target, System.Numerics.Vector3 impulse)
        {
            FlushButtons();
            long local = LocalStep;
            var frame = NewFrame(local);
            SandboxInputFrame.Press(frame, SandboxAction.PushHorizontal, target, impulse.X, impulse.Z);
            return SubmitFrameAsync(frame, local);
        }

        private UniTask SubmitFrameAsync(Command frame, long localStep)
        {
            if (!CanPush) { throw new InvalidOperationException("Cannot queue an input frame in this room."); }
            return SendSampleAsync(frame, localStep, NextCommandSequence);
        }

        private UniTask SendSampleAsync(Command? frame, long localStep, long sequence, bool previewed = false)
        {
            var held = _readHeldInput?.Invoke();
            bool targetsChanged = held != null && held.Buttons != 0 && _lastHeldInput != null &&
                (!held.Targets.Equals(_lastHeldInput.Targets) || held.StickX != _lastHeldInput.StickX ||
                 held.StickZ != _lastHeldInput.StickZ);
            if (!_inputSender.TrySample(localStep, sequence, held?.Buttons ?? 0, frame?.Buttons ?? 0, out ulong buttons, targetsChanged))
            { return UniTask.CompletedTask; }
            _lastHeldInput = held?.Clone();
            frame ??= NewFrame(localStep);
            frame.Buttons = buttons;
            if (ArenaMatch)
            {
                frame.ClearPushTick();
                frame.StickX = held?.StickX ?? 0;
                frame.StickZ = held?.StickZ ?? 0;
            }
            if (held != null && held.Buttons != 0)
            {
                // The live held sample owns the target if a click also reported the same key this step.
                for (int i = frame.Targets.Count - 1; i >= 0; i--)
                {
                    if (SandboxInputFrame.Has(held, frame.Targets[i].Button)) { frame.Targets.RemoveAt(i); }
                }
                frame.Targets.Add(held.Targets);
            }
            if (!previewed && (buttons != 0 || ArenaMatch)) { Preview(frame, localStep, sequence); }
            else if (previewed && held != null && held.Buttons != 0 && _hasMotion)
            { _prediction.ReplacePending(sequence, frame.Clone()); }
            _lastTarget = frame.TargetTick;
            return SendPipelinedCommandAsync(sequence, frame.ToByteString(), scheduledInput: true);
        }

        private void Preview(Command frame, long localStep, long sequence)
        {
            using var timing = Benchmark?.Measure();
            if (_hasMotion && ArenaMatch)
            { _prediction.Predict(sequence, frame.Clone(), frame.TargetTick); }
            else if (_hasMotion)
            {
                if (!_prediction.HasPending)
                {
                    _replayingServerSteps = false;
                    _localToServerSteps = frame.TargetTick - localStep;
                    _delayedView = _snapshotQueueSeconds * Clock.TicksPerSecond >= 1;
                }
                // Keep the same offset for this prediction chain, including across partial acknowledgements.
                long step = _replayingServerSteps ? frame.TargetTick : frame.TargetTick - _localToServerSteps;
                _prediction.Predict(sequence, frame.Clone(), step);
            }
            _next = sequence;
        }

        private void ResetUnavailablePrediction()
        {
            if (!ControlAvailable) { _inputSender.Resynchronize(); }
            if (!Welcomed || !HasBaseline || Status != "Running" || Paused) { ClearPrediction(); }
        }

        protected override void OnPipelinedCommandError(long sequence) => _inputSender.Confirm(sequence, false);

        protected override void OnCommandResult(Receipt result)
        {
            _inputSender.Confirm(result.RequestSequence, result.Accepted && result.Consumed);
            LastAppliedTick = result.TickNull ? null : (long?)result.Tick;
            // A successful receipt names the revised head, which can precede delivery of its positions.
            if (!result.Accepted) { _prediction.Confirm(result.RequestSequence, false, null); }
            if (!result.Consumed) { ClearPrediction(); }
        }

        private void ClearPrediction()
        {
            ConfirmedPlayback.Reset();
            _prediction.Reset();
            _furthestPredicted = 0;
            ForwardSteps = CorrectionSteps = MatchedSnapshots = RebasedSnapshots = 0;
            _replayingServerSteps = false;
            _localToServerSteps = 0;
            _hasMotion = false;
            _inputClock.Reset();
            _lastTarget = 0;
            _collected = null;
            _next = _processed = _frameProcessed = 0;
        }

        protected override void ResetView()
        {
            _lastHeldInput = null;
            _inputSender.Reset();
            ClearPrediction();
            ArenaStopped = false;
            _prediction.SetEnabled(PredictionEnabled);
            _queuedControl = SandboxAction.None;
            Generation = 0;
            CanSteer = false;
            NextJumpTick = 0;
            MotionFrame = null;
            Paused = false;
            Bodies = Array.Empty<ObservedBody>();
        }

        protected override void ReadSnapshot(RoomSnapshot snapshot)
        {
            if (snapshot.TickNull) { ResetView(); return; }
            var world = SandboxWire.ReadWorld(snapshot.Observation, out var bodies);
            bool arena = world.Players.Count != 0;
            if (arena != _usesArenaPredictor)
            {
                _prediction.Dispose();
                _prediction = CreatePrediction(arena);
                _prediction.SetEnabled(PredictionEnabled);
                _usesArenaPredictor = arena;
            }
            if (world.HasTrailFirstTick && world.TrailFirstTick + world.Trails[0].Poses.Count / 7 - 1 != snapshot.Tick)
            { throw new ProtocolException("InvalidMessage", "Physics trail does not end at the current snapshot."); }
            if (world.Generation < Generation || (world.Generation == Generation && snapshot.Tick < Tick))
            { throw new ProtocolException("InvalidMessage", "Sandbox snapshot moved backwards."); }
            if (world.Generation != Generation || snapshot.Status != "Running") { _queuedControl = SandboxAction.None; }
            if (world.Generation != Generation || world.Paused || snapshot.Status != "Running")
            {
                _lastHeldInput = null;
                _inputSender.Reset();
                ClearPrediction();
            }
            else if (snapshot.LastCommandResult is Receipt confirmed && confirmed.Accepted && confirmed.Consumed)
            { _inputSender.Confirm(confirmed.RequestSequence, true); }
            Generation = world.Generation;
            _frameSeat = snapshot.Seat;
            MotionFrame = world;
            CanSteer = false;
            int survivors = 0;
            foreach (var player in world.Players)
            {
                if (player.Lives > 0) { survivors++; }
                if (player.Seat == _frameSeat) { CanSteer = player.Lives > 0; NextJumpTick = player.NextJumpTick; }
            }
            ArenaStopped = ArenaMatch && survivors <= 1;
            CanSteer &= !ArenaStopped;
            // Keep pending inputs and their receipts while the authority freezes the deciding step.
            if (ArenaStopped) { _prediction.SetEnabled(false); }
            Paused = world.Paused;
            bool bodiesChanged = Bodies.Count != bodies.Count;
            for (int i = 0; !bodiesChanged && i < bodies.Count; ++i)
            { bodiesChanged = Bodies[i].Id != bodies[i].Id; }
            if (world.PredictionMotion.Count == 0) { ConfirmedPlayback.Reset(); }
            else { ConfirmedPlayback.Frame(); }
            Bodies = bodies;
            Clock = new SnapshotClock(snapshot.Tick, UnityEngine.Time.unscaledTimeAsDouble, PhysicsSandboxModule.TicksPerSecond);
            _snapshotQueueSeconds = _frameQueueSeconds;
            if (Paused || snapshot.Status != "Running") { return; }
            double roundTrip = (RoundTripMilliseconds ?? (SimulatedUplinkMs + _snapshotQueueSeconds * 1000)) / 1000d;
            _inputClock.Observe(snapshot.Tick, Clock.ReceivedAt, roundTrip, paced: ArenaMatch);
            if (world.PredictionMotion.Count == 0 || !JoltWorldFactory.SupportsPrediction)
            {
                _hasMotion = false;
                _prediction.Reset();
                return;
            }
            _hasMotion = true;
            // A reconnect carries the latest receipt even if the published physics frame is older.
            var receipt = snapshot.LastCommandResult;
            long processed = _frameProcessed;
            if (receipt == null || (!receipt.TickNull && receipt.Tick <= snapshot.Tick))
            { processed = Math.Max(processed, snapshot.LastRequestSequence); }
            _frameProcessed = processed;
            // A frame with no new input cannot supersede a local impulse it hasn't seen.
            if (!ArenaMatch && _prediction.Enabled && _prediction.HasPending && processed < _next && !bodiesChanged)
            {
                bool withinOverlap = _prediction.HoldUnrevisedFrame(snapshot.Tick);
                if (processed == _processed || (!_delayedView && withinOverlap && _next - _processed < MultiplayerCodec.MaximumPipelinedCommands)) { return; }
            }
            var previous = _prediction.World;
            using var timing = Benchmark?.Measure();
            long visibleTick = checked(_prediction.Tick + (_replayingServerSteps ? 0 : _localToServerSteps));
            CorrectPrediction(snapshot.Tick, bodies, processed);
            _prediction.SetEnabled(PredictionEnabled && !ArenaStopped);
            if (!ArenaMatch && _replayingServerSteps) { _prediction.AdvanceTo(visibleTick); }
            if (!ArenaMatch && previous != null && !bodiesChanged && _delayedView && visibleTick > snapshot.Tick)
            {
                // A newer local impulse may still own part of the previous collision group.
                var released = new HashSet<ulong>(previous.Affected);
                if (_prediction.World != null) { released.ExceptWith(_prediction.World.Affected); }
                if (released.Count > 0) { ConfirmedPlayback.Start(released, visibleTick, Clock.ReceivedAt); }
            }
        }

        private void CorrectPrediction(long tick, IReadOnlyList<ObservedBody> bodies, long processed)
        {
            _processed = processed;
            var players = ArenaMatch ? MotionFrame!.Players : null;
            int seat = _frameSeat;
            bool keep = players != null && CanSteer && PredictionEnabled &&
                _prediction.World?.Matches(tick, bodies, players) == true;
            if (keep) { MatchedSnapshots++; }
            else if (players != null && CanSteer && PredictionEnabled) { RebasedSnapshots++; }
            _prediction.Reconcile(tick, processed, () => new SandboxPredictedBodies(_factory, bodies, players, seat, tick),
                cmd => cmd.TargetTick, predictFromBaseline: ArenaMatch && CanSteer, matchesAtTick: keep);
            _replayingServerSteps = !ArenaMatch && _prediction.HasPending;
        }

        protected override void AfterSnapshot() => Frame?.Invoke();
        protected override void ReadUpdate(StateUpdate update) =>
            throw new ProtocolException("InvalidMessage", "Sandbox requires complete world frames.");
    }
}
