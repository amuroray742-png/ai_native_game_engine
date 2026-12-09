#nullable enable
using System;
using System.Collections.Generic;
using AiNative.Physics;
using AiNative.Physics.Jolt;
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

        public SandboxPredictedBodies(JoltWorldFactory factory, IReadOnlyList<ObservedBody> bodies)
        {
            foreach (var body in bodies) { if (body.Dynamic) { _dynamic.Add(body.Id); } }
            World = factory.CreatePredictionWorld(bodies);
        }

        internal void Push(Command command)
        {
            foreach (var action in SandboxInputFrame.Actions(command))
            {
                if (SandboxWire.IsPush(action.Action)) { PushBody(action); }
            }
        }

        private void PushBody(Command command)
        {
            if (!_dynamic.Contains(command.Target)) { return; }
            if (Affected.Add(command.Target))
            {
                foreach (var body in World.GetBodies())
                { if (body.Id == command.Target) { BeforeImpact.Add(body.Id, body); break; } }
            }
            World.ApplyImpulse(command.Target, SandboxWire.PushImpulse(command));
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
            var before = Affected.Count < _dynamic.Count ? World.GetBodies() : null;
            IncludeContacts(Affected, StepContacts());
            if (before != null && BeforeImpact.Count != Affected.Count)
            {
                foreach (var body in before)
                { if (Affected.Contains(body.Id) && !BeforeImpact.ContainsKey(body.Id)) { BeforeImpact.Add(body.Id, body); } }
            }
        }

        public void Dispose() => World.Dispose();
    }
}
