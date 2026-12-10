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
        internal readonly Dictionary<ulong, ObservedBody> BeforeImpact = new Dictionary<ulong, ObservedBody>();
        internal readonly IPhysicsWorld World;
        private readonly IReadOnlyList<ArenaSeat>? _players;
        private readonly ulong _localBody;
        internal bool PredictsLocalBall => BeforeImpact.ContainsKey(_localBody);
        internal bool IsLocalBall(ulong id) => id == _localBody;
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
        private readonly Sample[]? _history;
        private long _tick;
        internal IReadOnlyList<ObservedBody> CurrentBodies => _history == null ? World.GetBodies() :
            _history[_tick % _history.Length].Bodies;

        public SandboxPredictedBodies(JoltWorldFactory factory, IReadOnlyList<ObservedBody> bodies,
            IReadOnlyList<ArenaSeat>? players = null, int? seat = null, long tick = 0)
        {
            foreach (var body in bodies) { if (body.Dynamic) { _dynamic.Add(body.Id); } }
            World = factory.CreatePredictionWorld(bodies);
            _players = players;
            if (players == null) { return; }
            _tick = tick;
            _history = new Sample[SandboxInputFrame.MaximumLead + 1];
            foreach (var player in players)
            {
                if (player.Seat != seat || player.BodyId == 0) { continue; }
                _localBody = player.BodyId;
                _stickX = player.StickX;
                _stickZ = player.StickZ;
                _nextJumpTick = player.NextJumpTick;
                Affected.Add(_localBody);
                foreach (var body in bodies)
                { if (body.Id == _localBody) { BeforeImpact.Add(body.Id, body); break; } }
                break;
            }
            Save(bodies);
        }

        private void Save(IReadOnlyList<ObservedBody> bodies) =>
            _history![_tick % _history.Length] = new Sample(_tick, bodies, _stickX, _stickZ, _nextJumpTick);

        internal ObservedBody? BodyAt(long tick, int index, ulong id)
        {
            if (_history == null || tick < 0) { return null; }
            var sample = _history[tick % _history.Length];
            return sample.Tick == tick && sample.Bodies != null && index < sample.Bodies.Count &&
                sample.Bodies[index].Id == id ? sample.Bodies[index] : null;
        }

        internal bool Matches(long tick, IReadOnlyList<ObservedBody> bodies, IReadOnlyList<ArenaSeat> seats)
        {
            if (_history == null || _players == null || seats.Count != _players.Count) { return false; }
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

        internal void Push(Command command)
        {
            if (_players != null)
            {
                if (_localBody != 0)
                {
                    _stickX = command.StickX;
                    _stickZ = command.StickZ;
                    if ((command.Buttons & SandboxInputFrame.JumpMask) != 0 && command.TargetTick >= _nextJumpTick)
                    {
                        World.ApplyImpulse(_localBody, ArenaRules.JumpImpulse);
                        LastPredictedJump = _tick + 1;
                        _nextJumpTick = command.TargetTick + ArenaRules.JumpCooldownSteps;
                    }
                }
                return;
            }
            foreach (var action in SandboxInputFrame.Actions(command))
            {
                if (SandboxWire.IsPush(action.Action)) { PushBody(action); }
            }
        }

        private void PushBody(Command command)
        {
            if (!_dynamic.Contains(command.Target)) { return; }
            MarkAffected(command.Target);
            World.ApplyImpulse(command.Target, SandboxWire.PushImpulse(command));
        }

        private void MarkAffected(ulong id)
        {
            if (Affected.Add(id))
            {
                foreach (var body in World.GetBodies())
                { if (body.Id == id) { BeforeImpact.Add(id, body); break; } }
            }
        }

        internal IReadOnlyCollection<(ulong, ulong)> StepContacts()
        {
            foreach (var contact in World.Step(1f / 60))
            {
                if (!_dynamic.Contains(contact.First) || !_dynamic.Contains(contact.Second)) { continue; }
                var pair = (contact.First, contact.Second);
                if (contact.Started) { _contacts.Add(pair); } else { _contacts.Remove(pair); }
            }
            return _contacts;
        }

        internal static void IncludeContacts(HashSet<ulong> members, IReadOnlyCollection<(ulong, ulong)> contacts)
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
            if (_players != null)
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
                return;
            }
            var before = Affected.Count < _dynamic.Count ? World.GetBodies() : null;
            IncludeContacts(Affected, StepContacts());
            if (BeforeImpact.Count != Affected.Count)
            {
                foreach (var body in before ?? World.GetBodies())
                { if (Affected.Contains(body.Id) && !BeforeImpact.ContainsKey(body.Id)) { BeforeImpact.Add(body.Id, body); } }
            }
        }

        public void Dispose() => World.Dispose();
    }
}
