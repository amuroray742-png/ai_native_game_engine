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
        private readonly JoltWorldFactory _factory = new JoltWorldFactory();
        private readonly RealtimePrediction<SandboxPredictedBodies, Command> _prediction;
        internal event Action<SandboxPredictedBodies>? PredictionStepped;
        internal long ForwardSteps => _prediction.ForwardSteps;
        internal long CorrectionSteps => _prediction.ReplaySteps;
        internal long MatchedSnapshots { get; private set; }
        internal long RebasedSnapshots { get; private set; }
        private readonly InputTargetClock _inputClock;
        private readonly ButtonInputSender _inputSender;
        private readonly Func<Command?>? _readHeldInput;
        private int _lastStickX, _lastStickZ;
        private long _lastTarget;
#if UNITY_EDITOR || DEVELOPMENT_BUILD || AINATIVE_ACCEPTANCE
        internal Func<AiNative.Input.InputHistory?>? History;
        private readonly Dictionary<long, (long Session, long Request)> _submitted = new();
#endif
        private Command? _collected;
        private long _collectedLocalStep, _collectedSequence;
        private long _next, _processed, _jumpRequest;
        internal SnapshotClock Clock { get; private set; }
        private bool _hasMotion;
        internal SandboxRemoteSession(IMessageClient client, int resendIntervalSteps = ButtonInputSender.DefaultResendIntervalSteps,
            Func<Command?>? readHeldInput = null, int inputSlackSteps = InputTargetClock.DefaultSlackSteps) : base(client, "physics-sandbox", SandboxWire.MatchVersion)
        {
            _prediction = new((world, command) => world.ApplyInput(command), world =>
            {
                world.Step();
                PredictionStepped?.Invoke(world);
            }, SandboxInputFrame.MaximumLead, useTargetSteps: true, maximumStepsPerFrame: SandboxInputFrame.MaximumLead,
                frameNumber: () => UnityEngine.Time.frameCount);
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
        internal bool CanJump => ArenaInputTarget is long target && ArenaRules.JumpReady(target, NextJumpTick);
        internal int JumpCooldownSeconds => (int)Math.Ceiling(Math.Max(0L, NextJumpTick - (ArenaInputTarget ?? Tick ?? 0)) /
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
#if UNITY_EDITOR || AINATIVE_ACCEPTANCE
        internal ArenaPredictionBenchmark? Benchmark { get; set; }
#endif

        internal void SetPredictionEnabled(bool enabled)
        {
            if (PredictionEnabled == enabled) { return; }
            PredictionEnabled = enabled;
            _prediction.SetEnabled(enabled && !ArenaStopped);
        }

        internal void UpdateNetwork()
        {
            SimulatedLatency.ProcessDueFrames();
            FlushButtons(pollHeld: true);
            PollUplinkLatency();
        }

        protected override void OnDisconnected()
        {
            _inputSender.Resynchronize();
#if UNITY_EDITOR || DEVELOPMENT_BUILD || AINATIVE_ACCEPTANCE
            _submitted.Clear();
#endif
        }

        internal IReadOnlyList<ObservedBody>? PredictThrough(long tick)
        {
#if UNITY_EDITOR || AINATIVE_ACCEPTANCE
            using var timing = Benchmark?.Measure();
#endif
            if (!CanSteer || !_hasMotion || !PredictionEnabled) { return null; }
#if UNITY_EDITOR || AINATIVE_ACCEPTANCE
            if (Benchmark != null)
            {
                long replayEnd = Math.Min(tick, _prediction.FurthestSimulatedTick);
                if (_prediction.Tick < replayEnd)
                {
                    using var replayTime = Benchmark.MeasureSteps(replay: true);
                    _prediction.AdvanceTo(replayEnd);
                }
                if (_prediction.Tick < tick)
                {
                    using var forwardTime = Benchmark.MeasureSteps(replay: false);
                    _prediction.AdvanceTo(tick);
                }
            }
            else
#endif
            { _prediction.AdvanceTo(tick); }
            return _prediction.World?.CurrentBodies;
        }

        internal long DisplayTarget(double now) => _inputClock.HasSnapshot ? _inputClock.Target(now) : Clock.Tick;
        private long LocalStep => _inputClock.Target(UnityEngine.Time.unscaledTimeAsDouble);
        private long LastReservedStep => PredictionEnabled ? Math.Max(_prediction.Tick, _lastTarget) : _lastTarget;
        private long NextInputTarget => Math.Max(LastReservedStep + 1, _inputClock.Target(UnityEngine.Time.unscaledTimeAsDouble));
        internal long? ArenaInputTarget => CanSendInput ? _collected?.TargetTick ?? NextInputTarget : (long?)null;

        private Command NewFrame() => new Command { Buttons = 0, Generation = Generation, TargetTick = NextInputTarget };

        // 将本次跳跃按下沿和摇杆现态合并成同一条目标步输入。
        internal void PressButton(SandboxAction key)
        {
            if (!CanSendInput) { return; }
            long local = LocalStep;
            if (_collected != null && (_collectedLocalStep != local || SandboxInputFrame.Has(_collected, key)))
            {
                FlushButtons();
                if (!CanSendInput) { return; }
            }
            // FlushButtons 可能刚刚占用一个目标步，以实际待发送的帧为准。
            var frame = _collected ?? NewFrame();
            if (key == SandboxAction.Jump && !ArenaRules.JumpReady(frame.TargetTick, NextJumpTick)) { return; }
            if (_collected == null)
            {
                _collected = frame;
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
#if UNITY_EDITOR || AINATIVE_ACCEPTANCE
                using var timing = Benchmark?.Measure();
#endif
                _prediction.Predict(sequence, frame.Clone(), frame.TargetTick);
            }
            _next = sequence;
            if ((buttons & SandboxInputFrame.JumpMask) != 0) { _jumpRequest = sequence; }
            _lastTarget = frame.TargetTick;
#if UNITY_EDITOR || DEVELOPMENT_BUILD || AINATIVE_ACCEPTANCE
            var history = History?.Invoke();
            if (history != null) { _submitted[sequence] = (history.Session, history.Request); }
            history?.Add(new AiNative.Input.InputRecord { Stage = AiNative.Input.InputStage.Command,
                Detail = "NetworkInput", Tick = frame.TargetTick, Sequence = sequence,
                X = frame.StickX, Y = frame.StickZ, Flag = (buttons & SandboxInputFrame.JumpMask) != 0 });
#endif
            return SendPipelinedCommandAsync(sequence, frame.ToByteString(), scheduledInput: true);
        }

        private void ResetUnavailablePrediction()
        {
            if (!ControlAvailable) { _inputSender.Resynchronize(); }
            if (!Welcomed || !HasBaseline || Status != "Running" || Paused) { ClearPrediction(); }
        }

        protected override void OnPipelinedCommandError(long sequence)
        {
            _inputSender.Confirm(sequence, false);
#if UNITY_EDITOR || DEVELOPMENT_BUILD || AINATIVE_ACCEPTANCE
            _submitted.Remove(sequence);
#endif
        }

        protected override void OnCommandResult(Receipt result)
        {
            _inputSender.Confirm(result.RequestSequence, result.Accepted && result.Consumed);
            LastAppliedTick = result.TickNull ? null : (long?)result.Tick;
#if UNITY_EDITOR || DEVELOPMENT_BUILD || AINATIVE_ACCEPTANCE
            _submitted.Remove(result.RequestSequence, out var source);
            History?.Invoke()?.Add(new AiNative.Input.InputRecord { Stage = AiNative.Input.InputStage.Settled,
                Request = source.Request, Session = source.Session,
                Detail = "Receipt", Tick = LastAppliedTick ?? -1, Sequence = result.RequestSequence,
                Flag = result.Accepted && result.Consumed });
#endif
            // 成功回执引用修订后的最新步，其位姿可能稍后送达。
            if (!result.Accepted) { _prediction.Confirm(result.RequestSequence, false, null); }
            if (!result.Consumed) { ClearPrediction(); }
        }

        private void ClearPrediction()
        {
            _prediction.Reset();
            MatchedSnapshots = RebasedSnapshots = 0;
            _hasMotion = false;
            _inputClock.Reset();
            _lastTarget = 0;
            _collected = null;
            _next = _processed = _jumpRequest = 0;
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
            // 权威端冻结决胜步期间，保留待处理输入及其回执。
            if (ArenaStopped) { _prediction.SetEnabled(false); }
            Paused = world.Paused;
            var previousBodies = Bodies;
            Bodies = bodies;
            Clock = new SnapshotClock(snapshot.Tick, UnityEngine.Time.unscaledTimeAsDouble, ArenaRules.TicksPerSecond);
            if (Paused || snapshot.Status != "Running") { return; }
            double roundTrip = (RoundTripMilliseconds ?? (SimulatedLatency.UplinkMilliseconds + SimulatedLatency.LastDownlinkSeconds * 1000)) / 1000d;
            _inputClock.Observe(snapshot.Tick, Clock.ReceivedAt, roundTrip, paced: true);
            if (world.PredictionMotion.Count == 0 || !JoltWorldFactory.SupportsPrediction)
            {
                _hasMotion = false;
                _prediction.Reset();
                return;
            }
            _hasMotion = true;
            // 重连时会收到最新回执，即使已发布的物理帧仍停在较早的步。
            var receipt = snapshot.LastCommandResult;
            if (receipt == null || (!receipt.TickNull && receipt.Tick <= snapshot.Tick))
            { _processed = Math.Max(_processed, snapshot.LastRequestSequence); }

#if UNITY_EDITOR || AINATIVE_ACCEPTANCE
            using var timing = Benchmark?.Measure();
#endif
            long tick = snapshot.Tick;
            var players = world.Players;
            int seat = snapshot.Seat;
            bool keep = CanSteer && PredictionEnabled && _prediction.World?.Matches(tick, bodies, players) == true;
            // 快照可能早于服务端对本机迟到跳跃的补算。沿用已起跳的预测，等待修订后的快照。
            // 物体增减时照常校正，画面按相同下标配对预测与快照。
            if (!keep && CanSteer && _jumpRequest > _processed && SameBodies(previousBodies, bodies) &&
                _prediction.HoldUnrevisedFrame(tick, _jumpRequest)) { return; }
            if (keep) { MatchedSnapshots++; }
            else if (CanSteer && PredictionEnabled) { RebasedSnapshots++; }
            _prediction.Reconcile(tick, _processed, () => new SandboxPredictedBodies(_factory, bodies, players, seat, tick),
                cmd => cmd.TargetTick, predictFromBaseline: CanSteer, matchesAtTick: keep);
            _prediction.SetEnabled(PredictionEnabled && !ArenaStopped);
        }

        private static bool SameBodies(IReadOnlyList<ObservedBody> previous, IReadOnlyList<ObservedBody> current)
        {
            if (previous.Count != current.Count) { return false; }
            for (int i = 0; i < current.Count; i++) { if (previous[i].Id != current[i].Id) { return false; } }
            return true;
        }

        protected override void AfterSnapshot() => Frame?.Invoke();
        protected override void ReadUpdate(StateUpdate update) =>
            throw new ProtocolException("InvalidMessage", "Sandbox requires complete world frames.");
    }
}
