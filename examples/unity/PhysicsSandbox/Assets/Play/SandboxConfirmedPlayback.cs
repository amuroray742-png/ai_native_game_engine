#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using AiNative.Physics;
using AiNative.Physics.Jolt;
using UnityEngine;

namespace AiNative.Examples.PhysicsPlay
{
    // Every recent local collision group can have a different visible time. They share one
    // short forward simulation from the latest server snapshot; no impulse is applied here.
    internal sealed class SandboxConfirmedPlayback
    {
        private const double PlaybackRate = .8;
        private const int MaxSteps = SandboxRemoteSession.MaxSimulatedDelayMs * 60 / 1000 + 1;

        private sealed class Group
        {
            internal readonly HashSet<ulong> Members;
            internal readonly double StartTick, StartTime;
            internal int StepsChecked;
            internal IReadOnlyList<ObservedBody> Lower = Array.Empty<ObservedBody>(), Upper = Array.Empty<ObservedBody>();
            internal float Fraction;
            internal double LeadSeconds;

            internal Group(IEnumerable<ulong> members, double tick, double now)
            { Members = new HashSet<ulong>(members); StartTick = tick; StartTime = now; }
        }

        private readonly List<Group> _groups = new();
        private readonly List<IReadOnlyList<ObservedBody>> _poses = new();
        private readonly List<(ulong, ulong)[]> _contacts = new();
        private SandboxPredictedBodies? _simulation;

        internal void Reset()
        {
            _groups.Clear();
            Frame();
        }

        internal void Start(IEnumerable<ulong> affected, double visibleTick, double now)
        {
            var next = new Group(affected, visibleTick, now);
            foreach (var group in _groups) { group.Members.ExceptWith(next.Members); }
            _groups.RemoveAll(group => group.Members.Count == 0);
            if (next.Members.Count > 0) { _groups.Add(next); }
        }

        internal void Frame()
        {
            _simulation?.Dispose();
            _simulation = null;
            _poses.Clear();
            _contacts.Clear();
            foreach (var group in _groups) { group.StepsChecked = 0; }
        }

        internal void Sample(JoltWorldFactory factory, long from, IReadOnlyList<ObservedBody> previous,
            long head, IReadOnlyList<ObservedBody> current, double ordinaryTick, double now)
        {
            for (int i = _groups.Count - 1; i >= 0; i--)
            {
                var group = _groups[i];
                double play = group.StartTick + Math.Max(0, now - group.StartTime) * 60 * PlaybackRate;
                if (play <= ordinaryTick)
                {
                    _groups.RemoveAt(i);
                    continue;
                }
                group.LeadSeconds = (play - ordinaryTick) / 60;
                if (play <= head)
                {
                    group.Lower = previous;
                    group.Upper = current;
                    group.Fraction = head == from ? 1 : Mathf.Clamp01((float)((play - from) / (head - from)));
                    continue;
                }
                double ahead = Math.Min(play - head, MaxSteps);
                int upper = (int)Math.Ceiling(ahead);
                if (_simulation == null)
                {
                    _simulation = new SandboxPredictedBodies(factory, current);
                    _poses.Add(current);
                }
                while (_poses.Count <= upper)
                {
                    _contacts.Add(_simulation.StepContacts().ToArray());
                    _poses.Add(_simulation.World.GetBodies());
                }
                while (group.StepsChecked < upper)
                {
                    SandboxPredictedBodies.IncludeContacts(group.Members, _contacts[group.StepsChecked++]);
                }
                group.Lower = _poses[upper - 1];
                group.Upper = _poses[upper];
                group.Fraction = (float)(ahead - (upper - 1));
            }
            if (_groups.Count == 0 && _simulation != null) { Frame(); }
        }

        internal bool TryPose(int index, ulong id, out Pose pose, out double leadSeconds)
        {
            for (int i = _groups.Count - 1; i >= 0; i--)
            {
                var group = _groups[i];
                if (!group.Members.Contains(id)) { continue; }
                leadSeconds = group.LeadSeconds;
                var b = group.Upper[index];
                // A spawn or removal can move this ID in the previous snapshot's sorted array.
                var a = b;
                if (index < group.Lower.Count && group.Lower[index].Id == id) { a = group.Lower[index]; }
                else
                {
                    foreach (var prior in group.Lower)
                    { if (prior.Id == id) { a = prior; break; } }
                }
                pose = new Pose(Vector3.Lerp(SandboxDisplay.Vector(a.Position), SandboxDisplay.Vector(b.Position), group.Fraction),
                    Quaternion.Slerp(SandboxDisplay.Rotation(a.Rotation), SandboxDisplay.Rotation(b.Rotation), group.Fraction));
                return true;
            }
            leadSeconds = 0;
            pose = default;
            return false;
        }
    }
}
