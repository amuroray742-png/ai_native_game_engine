#nullable enable
using System;
using System.Collections.Generic;
using AiNative.Physics;
using AiNative.Physics.Jolt;
using AiNative.PhysicsSandbox;
using AiNative.PhysicsSandbox.Multiplayer.Protocol;
using AiNative.PhysicsSandbox.Multiplayer.Protocol.Wire;
using V = System.Numerics.Vector3;
using Q = System.Numerics.Quaternion;

namespace AiNative.Examples.PhysicsPlay
{
    internal sealed class SandboxPredictedBodies : IDisposable
    {
        private readonly HashSet<ulong> _dynamic = new HashSet<ulong>();
        private readonly HashSet<(ulong, ulong)> _contacts = new HashSet<(ulong, ulong)>();
        private readonly Dictionary<ulong, long> _lastContactStep = new();
        internal readonly HashSet<ulong> Affected = new HashSet<ulong>();
        internal readonly IPhysicsWorld World;
        private readonly IReadOnlyList<ArenaSeat> _players;
        private readonly ulong _localBody;
        internal bool PredictsLocalBall => _localBody != 0;
        internal bool IsLocalBall(ulong id) => id == _localBody;
        internal ulong LocalBodyId => _localBody;
        internal bool IsPlayerBall(ulong id)
        {
            foreach (var player in _players) { if (player.BodyId == id) { return true; } }
            return false;
        }
        internal bool Touching(ulong a, ulong b) => _contacts.Contains((a, b)) || _contacts.Contains((b, a));
        internal long Tick => _tick;
        internal long? LastPredictedJump { get; private set; }
        internal long LastContactStep(ulong id) => _lastContactStep.TryGetValue(id, out long step) ? step : -1;
        private long _nextJumpTick;
        private int _stickX, _stickZ;
        // The restore snapshot owns immutable seat metadata. Only our controls can change
        // between snapshots. Keep the per-step observations until their authority arrives.
        private readonly struct Sample
        {
            internal readonly long Tick, NextJump;
            internal readonly int X, Z;
            internal readonly IReadOnlyList<ObservedBody> Bodies;
            internal Sample(long tick, IReadOnlyList<ObservedBody> bodies, int x, int z, long nextJump)
            { Tick = tick; Bodies = bodies; X = x; Z = z; NextJump = nextJump; }
        }
        private readonly Sample[] _history = new Sample[SandboxInputFrame.MaximumLead + 1];
        private long _tick;
        internal IReadOnlyList<ObservedBody> CurrentBodies => _history[_tick % _history.Length].Bodies;

        public SandboxPredictedBodies(JoltWorldFactory factory, IReadOnlyList<ObservedBody> bodies,
            IReadOnlyList<ArenaSeat> players, int seat, long tick = 0)
        {
            foreach (var body in bodies) { if (body.Dynamic) { _dynamic.Add(body.Id); } }
            World = factory.CreatePredictionWorld(bodies);
            _players = players;
            _tick = tick;
            foreach (var player in players)
            {
                if (player.Seat != seat || player.BodyId == 0) { continue; }
                _localBody = player.BodyId;
                _stickX = player.StickX;
                _stickZ = player.StickZ;
                _nextJumpTick = player.NextJumpTick;
                Affected.Add(_localBody);
                break;
            }
            Save(bodies);
        }

        private void Save(IReadOnlyList<ObservedBody> bodies) =>
            _history[_tick % _history.Length] = new Sample(_tick, bodies, _stickX, _stickZ, _nextJumpTick);

        internal ObservedBody? BodyAt(long tick, int index, ulong id)
        {
            if (tick < 0) { return null; }
            var sample = _history[tick % _history.Length];
            return sample.Tick == tick && sample.Bodies != null && index < sample.Bodies.Count &&
                sample.Bodies[index].Id == id ? sample.Bodies[index] : null;
        }

        internal bool Matches(long tick, IReadOnlyList<ObservedBody> bodies, IReadOnlyList<ArenaSeat> seats)
        {
            if (seats.Count != _players.Count) { return false; }
            var sample = _history[tick % _history.Length];
            if (sample.Bodies == null || sample.Tick != tick || sample.Bodies.Count != bodies.Count) { return false; }
            for (int i = 0; i < seats.Count; i++)
            {
                var p = _players[i];
                var s = seats[i];
                bool local = p.BodyId == _localBody;
                if (p.Seat != s.Seat || p.BodyId != s.BodyId || p.Lives != s.Lives ||
                    (local ? sample.X : p.StickX) != s.StickX || (local ? sample.Z : p.StickZ) != s.StickZ ||
                    (local ? sample.NextJump : p.NextJumpTick) != s.NextJumpTick) { return false; }
            }
            for (int i = 0; i < bodies.Count; i++)
            {
                var a = sample.Bodies[i];
                var b = bodies[i];
                if (a.Id != b.Id || a.Dynamic != b.Dynamic || a.Active != b.Active || a.Shape != b.Shape ||
                    a.Size != b.Size || a.Mass != b.Mass || a.Friction != b.Friction || a.Restitution != b.Restitution ||
                    V.DistanceSquared(a.Position, b.Position) > .000001f || V.DistanceSquared(a.Velocity, b.Velocity) > .000001f ||
                    V.DistanceSquared(a.AngularVelocity, b.AngularVelocity) > .000001f ||
                    Math.Abs(Q.Dot(a.Rotation, b.Rotation)) < .9999998f) { return false; }
            }
            return true;
        }

        internal void ApplyInput(Command command)
        {
            if (_localBody == 0) { return; }
            _stickX = command.StickX;
            _stickZ = command.StickZ;
            if ((command.Buttons & SandboxInputFrame.JumpMask) != 0 && command.TargetTick >= _nextJumpTick)
            {
                World.ApplyImpulse(_localBody, ArenaRules.JumpImpulse);
                LastPredictedJump = _tick + 1;
                _nextJumpTick = command.TargetTick + ArenaRules.JumpCooldownSteps;
            }
        }

        private IReadOnlyCollection<(ulong, ulong)> StepContacts()
        {
            foreach (var contact in World.Step(1f / ArenaRules.TicksPerSecond))
            {
                if (!_dynamic.Contains(contact.First) || !_dynamic.Contains(contact.Second)) { continue; }
                var pair = (contact.First, contact.Second);
                if (contact.Started) { _contacts.Add(pair); } else { _contacts.Remove(pair); }
            }
            return _contacts;
        }

        private static void IncludeContacts(HashSet<ulong> members, IReadOnlyCollection<(ulong, ulong)> contacts)
        {
            int count;
            do
            {
                count = members.Count;
                foreach (var (a, b) in contacts)
                {
                    if (members.Contains(a)) { members.Add(b); }
                    else if (members.Contains(b)) { members.Add(a); }
                }
            } while (count != members.Count);
        }

        internal void Step()
        {
            foreach (var player in _players)
            {
                if (player.BodyId == 0) { continue; }
                bool local = player.BodyId == _localBody;
                int x = local ? _stickX : player.StickX, z = local ? _stickZ : player.StickZ;
                if (x != 0 || z != 0) { World.ApplyImpulse(player.BodyId, ArenaRules.StickImpulse(x, z)); }
            }
            Affected.Clear();
            if (_localBody != 0) { Affected.Add(_localBody); }
            IncludeContacts(Affected, StepContacts());
            _tick++;
            foreach (ulong id in Affected) { _lastContactStep[id] = _tick; }
            Save(World.GetBodies());
        }

        public void Dispose() => World.Dispose();
    }
}
