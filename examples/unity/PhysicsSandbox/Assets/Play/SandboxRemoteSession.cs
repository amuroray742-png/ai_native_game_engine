#nullable enable
using System;
using System.Collections.Generic;
using AiNative.Hosting;
using AiNative.Multiplayer.Protocol.Wire;
using AiNative.Physics;
using AiNative.Physics.Jolt;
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
        private sealed class Submission
        {
            public readonly long Sequence;
            public readonly Command Command;
            public bool Sent;
            public Submission(long sequence, Command command) { Sequence = sequence; Command = command; }
        }

        private readonly Queue<Submission> _pushes = new Queue<Submission>();
        private readonly Queue<(double Due, UniTaskCompletionSource Ready)> _outbound = new();
        internal const int MaxSimulatedUplinkMs = 500;
        internal int SimulatedUplinkMs { get; set; }
        private readonly JoltWorldFactory _factory = new JoltWorldFactory();
        private readonly RealtimePrediction<SandboxPredictedBodies, Command> _prediction =
            new RealtimePrediction<SandboxPredictedBodies, Command>((world, command) => world.Push(command), world => world.Step());
        private long _next, _processed;
        private double _snapshotTime;
        private bool _hasMotion;
        internal SandboxRemoteSession(IMessageClient client) : base(client, "physics-sandbox", "2")
        { Changed += ServiceQueue; }
        protected override string PayloadError => "InvalidSandboxPayload";
        protected override bool UsesContinuousSnapshots => true;
        internal bool CanAct => CanSendCommand && Generation != 0;
        internal bool CanPush => (!_prediction.HasPending || _next - _processed < 16) &&
            (CanAct || (_pushes.Count > 0 && _pushes.Count < 16 && Welcomed &&
            HasBaseline && Status == "Running" && !Paused));
        internal ulong Generation { get; private set; }
        internal bool Paused { get; private set; }
        internal IReadOnlyList<ObservedBody> Bodies { get; private set; } = Array.Empty<ObservedBody>();
        internal event System.Action? Frame;
        internal long? LastAppliedTick { get; private set; }
        internal World? MotionFrame { get; private set; }
        internal SandboxPredictedBodies? LocalPrediction => _prediction.World;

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

        internal void UpdateNetwork()
        {
            double now = UnityEngine.Time.realtimeSinceStartupAsDouble;
            // Lowering the slider cannot let a newer frame overtake an older frame.
            while (_outbound.Count > 0 && _outbound.Peek().Due <= now)
            {
                _outbound.Dequeue().Ready.TrySetResult();
            }
            PollUplinkLatency();
        }

        protected override void OnDisconnected()
        {
            while (_outbound.Count > 0) { _outbound.Dequeue().Ready.TrySetCanceled(); }
        }

        internal IReadOnlyList<ObservedBody>? PredictThrough(long tick)
        {
            _prediction.AdvanceTo(tick);
            return _prediction.World?.World.GetBodies();
        }

        internal UniTask SubmitAsync(SandboxAction action, ulong? target = null)
        {
            var command = new Command { Action = action, Generation = Generation };
            if (target.HasValue) { command.Target = target.Value; }
            if (action != SandboxAction.PushX && action != SandboxAction.PushY)
            { return SendCommandAsync(command.ToByteString()); }
            if (!CanPush) { throw new InvalidOperationException("Cannot queue a push in this room."); }

            long elapsedSteps = (long)Math.Min(SandboxWire.PushHistorySteps - 1,
                (UnityEngine.Time.unscaledTimeAsDouble - _snapshotTime) * 60);
            command.PushTick = checked(Tick!.Value + elapsedSteps + 1);
            if (!_hasMotion && _pushes.Count == 0) { return SendCommandAsync(command.ToByteString()); }
            long sequence = checked(Math.Max(_next, LastRequestSequence) + 1);
            if (_hasMotion)
            {
                _prediction.Predict(sequence, command, command.PushTick);
            }
            _next = sequence;
            _pushes.Enqueue(new Submission(sequence, command));
            ServiceQueue();
            return UniTask.CompletedTask;
        }

        private void ServiceQueue()
        {
            if (!Welcomed || !HasBaseline || Status != "Running" || Paused)
            { ClearPrediction(); return; }
            if (_pushes.Count == 0 || !CanSendCommand) { return; }
            var head = _pushes.Peek();
            if (head.Sent)
            {
                if (LastError != null && LastRequestSequence < head.Sequence) { ClearPrediction(); }
                return;
            }
            if (head.Sequence != LastRequestSequence + 1)
            { ClearPrediction(); return; }
            head.Sent = true;
            SendCommandAsync(head.Command.ToByteString()).Forget();
        }

        protected override void OnCommandResult(Receipt result)
        {
            LastAppliedTick = result.TickNull ? null : (long?)result.Tick;
            // A successful receipt names the revised head, which can precede delivery of its positions.
            if (!result.Accepted) { _prediction.Confirm(result.RequestSequence, false, null); }
            if (_pushes.Count == 0 || _pushes.Peek().Sequence != result.RequestSequence) { return; }
            _pushes.Dequeue();
            if (!result.Consumed) { ClearPrediction(); }
        }

        private void ClearPrediction()
        {
            _prediction.Reset();
            _pushes.Clear();
            _hasMotion = false;
            _next = _processed = 0;
        }

        protected override void ResetView()
        {
            ClearPrediction();
            Generation = 0;
            MotionFrame = null;
            Paused = false;
            Bodies = Array.Empty<ObservedBody>();
        }

        protected override void ReadSnapshot(RoomSnapshot snapshot)
        {
            if (snapshot.TickNull) { ResetView(); return; }
            var world = SandboxWire.ReadWorld(snapshot.Observation, out var bodies);
            if (world.HasTrailFirstTick && world.TrailFirstTick + world.Trails[0].Poses.Count / 7 - 1 != snapshot.Tick)
            { throw new ProtocolException("InvalidMessage", "Physics trail does not end at the current snapshot."); }
            if (world.Generation < Generation || (world.Generation == Generation && snapshot.Tick < Tick))
            { throw new ProtocolException("InvalidMessage", "Sandbox snapshot moved backwards."); }
            if (world.Generation != Generation || world.Paused || snapshot.Status != "Running") { ClearPrediction(); }
            Generation = world.Generation;
            MotionFrame = world;
            Paused = world.Paused;
            bool bodiesChanged = Bodies.Count != bodies.Count;
            for (int i = 0; !bodiesChanged && i < bodies.Count; ++i)
            { bodiesChanged = Bodies[i].Id != bodies[i].Id; }
            Bodies = bodies;
            _snapshotTime = UnityEngine.Time.unscaledTimeAsDouble;
            if (Paused || snapshot.Status != "Running") { return; }
            if (world.PredictionMotion.Count == 0 || !JoltWorldFactory.SupportsPrediction)
            {
                _hasMotion = false;
                _prediction.Reset();
                return;
            }
            _hasMotion = true;
            // A reconnect carries the latest receipt even if the published physics frame is older.
            var receipt = snapshot.LastCommandResult;
            long processed = _processed;
            if (receipt == null || (!receipt.TickNull && receipt.Tick <= snapshot.Tick))
            { processed = Math.Max(processed, snapshot.LastRequestSequence); }
            // An unrevised frame still puts the ball at its old position. Keep advancing the click's timeline.
            if (_prediction.HasPending && processed < _next && !bodiesChanged)
            {
                bool withinOverlap = _prediction.HoldUnrevisedFrame(snapshot.Tick);
                if (processed == _processed || (withinOverlap && _next - _processed < 16)) { return; }
            }
            _processed = processed;
            _prediction.Correct(snapshot.Tick, _processed, () => new SandboxPredictedBodies(_factory, bodies));
        }

        protected override void AfterSnapshot() => Frame?.Invoke();
        protected override void ReadUpdate(StateUpdate update) =>
            throw new ProtocolException("InvalidMessage", "Sandbox requires complete world frames.");
    }
}
