#nullable enable
using System;
using System.Collections.Generic;
using AiNative.Hosting;
using AiNative.Multiplayer.Protocol.Wire;
using AiNative.Physics;
using AiNative.PhysicsSandbox.Multiplayer.Protocol;
using AiNative.PhysicsSandbox.Multiplayer.Protocol.Wire;
using AiNative.Unity.Multiplayer;
using AiNative.UnityCore.Network;
using Cysharp.Threading.Tasks;
using Google.Protobuf;
using SandboxAction = AiNative.PhysicsSandbox.Multiplayer.Protocol.Wire.Action;

namespace AiNative.Examples.PhysicsPlay
{
    internal sealed class SandboxRemoteSession : RoomClientSession
    {
        internal SandboxRemoteSession(IMessageClient client) : base(client, "physics-sandbox", "2") { }
        protected override string PayloadError => "InvalidSandboxPayload";
        protected override bool UsesContinuousSnapshots => true;
        internal bool CanAct => CanSendCommand && Generation != 0;
        internal ulong Generation { get; private set; }
        internal bool Paused { get; private set; }
        internal IReadOnlyList<ObservedBody> Bodies { get; private set; } = Array.Empty<ObservedBody>();
        internal event System.Action? Frame;

        internal UniTask SubmitAsync(SandboxAction action, ulong? target = null)
        {
            var command = new Command { Action = action, Generation = Generation };
            if (target.HasValue) { command.Target = target.Value; }
            return SendCommandAsync(command.ToByteString());
        }

        protected override void ResetView()
        {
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
            Generation = world.Generation;
            Paused = world.Paused;
            Bodies = bodies;
        }

        protected override void AfterSnapshot() => Frame?.Invoke();
        protected override void ReadUpdate(StateUpdate update) =>
            throw new ProtocolException("InvalidMessage", "Sandbox requires complete world frames.");
    }
}
