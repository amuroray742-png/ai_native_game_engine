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
        private readonly JoltWorldFactory _factory = new JoltWorldFactory();
        private readonly RealtimePrediction<IPhysicsWorld, Command> _prediction =
            new RealtimePrediction<IPhysicsWorld, Command>(SandboxWire.PredictPush, world => world.Step(1f / 60));
        private long _next, _processed;
        private double _firstLocalPush;
        private bool _hasMotion;
        internal SandboxRemoteSession(IMessageClient client) : base(client, "physics-sandbox", "2")
        { Changed += ServiceQueue; }
        protected override string PayloadError => "InvalidSandboxPayload";
        protected override bool UsesContinuousSnapshots => true;
        internal bool CanAct => CanSendCommand && Generation != 0;
        internal bool CanPush => CanAct || (_pushes.Count > 0 && _pushes.Count < 16 && Welcomed &&
            HasBaseline && Status == "Running" && !Paused);
        internal ulong Generation { get; private set; }
        internal bool Paused { get; private set; }
        internal IReadOnlyList<ObservedBody> Bodies { get; private set; } = Array.Empty<ObservedBody>();
        internal event System.Action? Frame;
        internal long? LastAppliedTick { get; private set; }

        internal IReadOnlyList<ObservedBody>? PredictThrough(long tick)
        {
            if (_prediction.HasPending && Tick.HasValue)
            {
                long unconfirmedSteps = (long)Math.Min(24,
                    (UnityEngine.Time.unscaledTimeAsDouble - _firstLocalPush) * 60);
                tick = Math.Max(tick, Tick.Value + unconfirmedSteps);
            }
            _prediction.AdvanceTo(tick);
            return _prediction.World?.GetBodies();
        }

        internal UniTask SubmitAsync(SandboxAction action, ulong? target = null)
        {
            var command = new Command { Action = action, Generation = Generation };
            if (target.HasValue) { command.Target = target.Value; }
            if ((!_hasMotion && _pushes.Count == 0) || (action != SandboxAction.PushX && action != SandboxAction.PushY))
            { return SendCommandAsync(command.ToByteString()); }
            if (!CanPush) { throw new InvalidOperationException("Cannot queue a push in this room."); }

            long sequence = checked(Math.Max(_next, LastRequestSequence) + 1);
            if (_hasMotion)
            {
                if (!_prediction.HasPending) { _firstLocalPush = UnityEngine.Time.unscaledTimeAsDouble; }
                _prediction.Predict(sequence, command);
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
            _prediction.Confirm(result.RequestSequence, result.Accepted, LastAppliedTick);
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
            Paused = false;
            Bodies = Array.Empty<ObservedBody>();
        }

        protected override void ReadSnapshot(RoomSnapshot snapshot)
        {
            if (snapshot.TickNull) { ResetView(); return; }
            var world = SandboxWire.ReadWorld(snapshot.Observation, out var bodies);
            if (world.Generation < Generation || (world.Generation == Generation && snapshot.Tick < Tick))
            { throw new ProtocolException("InvalidMessage", "Sandbox snapshot moved backwards."); }
            if (world.Generation != Generation || world.Paused || snapshot.Status != "Running") { ClearPrediction(); }
            Generation = world.Generation;
            Paused = world.Paused;
            Bodies = bodies;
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
            if (receipt == null || (!receipt.TickNull && receipt.Tick <= snapshot.Tick))
            { _processed = Math.Max(_processed, snapshot.LastRequestSequence); }
            _prediction.Correct(snapshot.Tick, _processed, () => _factory.CreatePredictionWorld(bodies));
        }

        protected override void AfterSnapshot() => Frame?.Invoke();
        protected override void ReadUpdate(StateUpdate update) =>
            throw new ProtocolException("InvalidMessage", "Sandbox requires complete world frames.");
    }
}
