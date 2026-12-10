#nullable enable
using System;
using System.Collections.Generic;
using AiNative.Hosting;
using AiNative.Multiplayer.Protocol.Wire;
using AiNative.Multiplayer.Protocol.Serialization;
using AiNative.Physics;
using AiNative.Physics.Jolt;
using AiNative.PhysicsSandbox;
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
        private readonly RealtimePrediction<SandboxPredictedBodies, Command> _prediction =
            new((world, command) => world.ApplyInput(command), world => world.Step(), SandboxInputFrame.MaximumLead, useTargetSteps: true);
        private int _budgetFrame = -1, _stepsRemaining;
        private long _furthestPredicted;
        internal long ForwardSteps { get; private set; }
        internal long CorrectionSteps { get; private set; }
        internal long MatchedSnapshots { get; private set; }
        internal long RebasedSnapshots { get; private set; }
        private readonly InputTargetClock _inputClock;
        private readonly ButtonInputSender _inputSender;
        private readonly Func<Command?>? _readHeldInput;
        private int _lastStickX, _lastStickZ;
        private long _lastTarget;
        private Command? _collected;
        private long _collectedLocalStep, _collectedSequence;
        private long _next, _processed;
        private double _frameQueueSeconds;
        internal SnapshotClock Clock { get; private set; }
        private bool _hasMotion;
        internal SandboxRemoteSession(IMessageClient client, int resendIntervalSteps = ButtonInputSender.DefaultResendIntervalSteps,
            Func<Command?>? readHeldInput = null, int inputSlackSteps = InputTargetClock.DefaultSlackSteps) : base(client, "physics-sandbox", "2")
        {
            _inputSender = new ButtonInputSender(resendIntervalSteps);
            _readHeldInput = readHeldInput;
            _inputClock = new InputTargetClock(ArenaRules.TicksPerSecond, SandboxInputFrame.MaximumLead, inputSlackSteps);
            Changed += ResetUnavailablePrediction;
        }
        protected override string PayloadError => "InvalidSandboxPayload";
        protected override bool UsesContinuousSnapshots => true;
        internal bool CanStartMatch => CanSendRoomRequest && Status == "WaitingForPlayers" && Seat == 0 &&
            ReadyPlayerCount >= 2 && ReadyPlayerCount == PlayerCount;
        internal bool ArenaMatch => MotionFrame != null;
        internal bool ArenaStopped { get; private set; }
        internal bool CanSteer { get; private set; }
        internal long NextJumpTick { get; private set; }
        internal int JumpCooldownSeconds => (int)Math.Ceiling(Math.Max(0L, NextJumpTick - (Tick ?? 0)) /
            (double)ArenaRules.TicksPerSecond);
        internal UniTask StartMatchAsync() => SendCommandAsync(new Command
            { Generation = 1, Action = SandboxAction.StartMatch }.ToByteString(), waitingForStart: true);
        internal bool CanSendInput => CanSteer && _inputClock.HasSnapshot && !Paused && CanPipelineCommand &&
            LastReservedStep - Clock.Tick < SandboxInputFrame.MaximumLead &&
            (!_prediction.HasPending || _next - _processed < MultiplayerCodec.MaximumPipelinedCommands);
        internal ulong Generation { get; private set; }
        private bool Paused { get; set; }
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
            FlushButtons(pollHeld: true);
            PollUplinkLatency();
        }

        protected override void OnDisconnected()
        {
            _inputSender.Resynchronize();
            _inbound.Clear();
            while (_outbound.Count > 0) { _outbound.Dequeue().Ready.TrySetCanceled(); }
        }

        internal IReadOnlyList<ObservedBody>? PredictThrough(long tick)
        {
            using var timing = Benchmark?.Measure();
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
            return _prediction.World?.CurrentBodies;
        }

        internal long DisplayTarget(double now) => _inputClock.HasSnapshot ? _inputClock.Target(now) : Clock.Tick;
        private long LocalStep => _inputClock.Target(UnityEngine.Time.unscaledTimeAsDouble);
        private long LastReservedStep => PredictionEnabled ? Math.Max(_prediction.Tick, _lastTarget) : _lastTarget;
        private long NextInputTarget => Math.Max(LastReservedStep + 1, _inputClock.Target(UnityEngine.Time.unscaledTimeAsDouble));
        internal long? ArenaInputTarget => CanSendInput ? _collected?.TargetTick ?? NextInputTarget : (long?)null;

        private Command NewFrame() => new Command { Buttons = 0, Generation = Generation, TargetTick = NextInputTarget };

        // Combine the jump edge and current stick state in a single target-step input.
        internal void PressButton(SandboxAction key)
        {
            if (!CanSendInput) { return; }
            long local = LocalStep;
            if (_collected != null && (_collectedLocalStep != local || SandboxInputFrame.Has(_collected, key)))
            {
                FlushButtons();
                if (!CanSendInput) { return; }
            }
            if (_collected == null)
            {
                _collected = NewFrame();
                _collectedLocalStep = local;
                _collectedSequence = NextCommandSequence;
            }
            SandboxInputFrame.Press(_collected, key);
        }

        private void FlushButtons(bool pollHeld = false)
        {
            var frame = _collected;
            _collected = null;
            if (frame == null)
            {
                if (pollHeld && CanSendInput)
                { SendSampleAsync(null, LocalStep, NextCommandSequence).Forget(); }
                return;
            }
            if (CanSendInput && NextCommandSequence == _collectedSequence)
            { SendSampleAsync(frame, _collectedLocalStep, _collectedSequence).Forget(); }
        }

        internal void PollHeldButtons() => FlushButtons(pollHeld: true);

        private UniTask SendSampleAsync(Command? frame, long localStep, long sequence)
        {
            var held = _readHeldInput?.Invoke();
            bool directionChanged = held != null && held.Buttons != 0 &&
                (held.StickX != _lastStickX || held.StickZ != _lastStickZ);
            if (!_inputSender.TrySample(localStep, sequence, held?.Buttons ?? 0, frame?.Buttons ?? 0, out ulong buttons, directionChanged))
            { return UniTask.CompletedTask; }
            frame ??= NewFrame();
            frame.Buttons = buttons;
            frame.StickX = held?.StickX ?? 0;
            frame.StickZ = held?.StickZ ?? 0;
            _lastStickX = frame.StickX;
            _lastStickZ = frame.StickZ;
            if (_hasMotion)
            {
                using var timing = Benchmark?.Measure();
                _prediction.Predict(sequence, frame.Clone(), frame.TargetTick);
            }
            _next = sequence;
            _lastTarget = frame.TargetTick;
            return SendPipelinedCommandAsync(sequence, frame.ToByteString(), scheduledInput: true);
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
            _prediction.Reset();
            _furthestPredicted = 0;
            ForwardSteps = CorrectionSteps = MatchedSnapshots = RebasedSnapshots = 0;
            _hasMotion = false;
            _inputClock.Reset();
            _lastTarget = 0;
            _collected = null;
            _next = _processed = 0;
        }

        protected override void ResetView()
        {
            _lastStickX = _lastStickZ = 0;
            _inputSender.Reset();
            ClearPrediction();
            ArenaStopped = false;
            _prediction.SetEnabled(PredictionEnabled);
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
            if (world.Generation < Generation || (world.Generation == Generation && snapshot.Tick < Tick))
            { throw new ProtocolException("InvalidMessage", "Sandbox snapshot moved backwards."); }
            if (world.Generation != Generation || world.Paused || snapshot.Status != "Running")
            {
                _lastStickX = _lastStickZ = 0;
                _inputSender.Reset();
                ClearPrediction();
            }
            else if (snapshot.LastCommandResult is Receipt confirmed && confirmed.Accepted && confirmed.Consumed)
            { _inputSender.Confirm(confirmed.RequestSequence, true); }
            Generation = world.Generation;
            MotionFrame = world;
            CanSteer = false;
            int survivors = 0;
            foreach (var player in world.Players)
            {
                if (player.Lives > 0) { survivors++; }
                if (player.Seat == snapshot.Seat) { CanSteer = player.Lives > 0; NextJumpTick = player.NextJumpTick; }
            }
            ArenaStopped = survivors <= 1;
            CanSteer &= !ArenaStopped;
            // Keep pending inputs and their receipts while the authority freezes the deciding step.
            if (ArenaStopped) { _prediction.SetEnabled(false); }
            Paused = world.Paused;
            Bodies = bodies;
            Clock = new SnapshotClock(snapshot.Tick, UnityEngine.Time.unscaledTimeAsDouble, ArenaRules.TicksPerSecond);
            if (Paused || snapshot.Status != "Running") { return; }
            double roundTrip = (RoundTripMilliseconds ?? (SimulatedUplinkMs + _frameQueueSeconds * 1000)) / 1000d;
            _inputClock.Observe(snapshot.Tick, Clock.ReceivedAt, roundTrip, paced: true);
            if (world.PredictionMotion.Count == 0 || !JoltWorldFactory.SupportsPrediction)
            {
                _hasMotion = false;
                _prediction.Reset();
                return;
            }
            _hasMotion = true;
            // A reconnect carries the latest receipt even if the published physics frame is older.
            var receipt = snapshot.LastCommandResult;
            if (receipt == null || (!receipt.TickNull && receipt.Tick <= snapshot.Tick))
            { _processed = Math.Max(_processed, snapshot.LastRequestSequence); }

            using var timing = Benchmark?.Measure();
            long tick = snapshot.Tick;
            var players = world.Players;
            int seat = snapshot.Seat;
            bool keep = CanSteer && PredictionEnabled && _prediction.World?.Matches(tick, bodies, players) == true;
            if (keep) { MatchedSnapshots++; }
            else if (CanSteer && PredictionEnabled) { RebasedSnapshots++; }
            _prediction.Reconcile(tick, _processed, () => new SandboxPredictedBodies(_factory, bodies, players, seat, tick),
                cmd => cmd.TargetTick, predictFromBaseline: CanSteer, matchesAtTick: keep);
            _prediction.SetEnabled(PredictionEnabled && !ArenaStopped);
        }

        protected override void AfterSnapshot() => Frame?.Invoke();
        protected override void ReadUpdate(StateUpdate update) =>
            throw new ProtocolException("InvalidMessage", "Sandbox requires complete world frames.");
    }
}
