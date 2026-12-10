#nullable enable
using System;
using System.Collections.Generic;
using AiNative.Physics;
using AiNative.Physics.Jolt;
using AiNative.PhysicsSandbox;
using AiNative.PhysicsSandbox.Multiplayer.Protocol;
using AiNative.PhysicsSandbox.Multiplayer.Protocol.Wire;

namespace AiNative.Examples.PhysicsPlay
{
    internal sealed class SandboxPredictedBodies : IDisposable
    {
        private readonly HashSet<ulong> _dynamic = new HashSet<ulong>();
        private readonly HashSet<(ulong, ulong)> _contacts = new HashSet<(ulong, ulong)>();
        internal readonly HashSet<ulong> Affected = new HashSet<ulong>();
        internal readonly Dictionary<ulong, ObservedBody> BeforeImpact = new Dictionary<ulong, ObservedBody>();
        internal readonly IPhysicsWorld World;
        private readonly IReadOnlyList<ArenaSeat>? _players;
        private readonly ulong _localBody;
        internal bool PredictsLocalBall => BeforeImpact.ContainsKey(_localBody);
        private long _nextJumpTick;
        private int _stickX, _stickZ;

        public SandboxPredictedBodies(JoltWorldFactory factory, IReadOnlyList<ObservedBody> bodies,
            IReadOnlyList<ArenaSeat>? players = null, int? seat = null)
        {
            foreach (var body in bodies) { if (body.Dynamic) { _dynamic.Add(body.Id); } }
            World = factory.CreatePredictionWorld(bodies);
            _players = players;
            if (players == null) { return; }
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
        }

        internal void Push(Command command)
        {
            if (_players != null)
            {
                if (_localBody != 0)
                {
                    _stickX = command.StickX;
                    _stickZ = command.StickZ;
                    MarkAffected(_localBody);
                    if ((command.Buttons & SandboxInputFrame.JumpMask) != 0 && command.TargetTick >= _nextJumpTick)
                    {
                        World.ApplyImpulse(_localBody, ArenaRules.JumpImpulse);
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
            }
            // Free-play observers anchor a takeover to the pre-impact pose. In a match the
            // local ball is already predicted; read the world only when a new contact joins it.
            var before = _players == null && Affected.Count < _dynamic.Count ? World.GetBodies() : null;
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
