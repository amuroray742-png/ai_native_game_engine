#nullable enable
using System;
using System.Collections.Generic;
using AiNative.Physics;
using AiNative.PhysicsSandbox;
using UnityEngine;

namespace AiNative.Examples.PhysicsPlay
{
    // Network poses and predicted poses are drawn on different clocks. Neither is written back to Jolt.
    internal sealed class ArenaPlayback
    {
        private sealed class Transition
        {
            internal bool InContact;
            internal double LastSampleTick = -1;
            internal Pose LastRaw;
            internal double ReleaseStart, Gap, Anchored = double.NegativeInfinity;
            internal Vector3 Offset;
            internal Quaternion RotationOffset = Quaternion.identity;
        }

        private readonly List<(long Tick, IReadOnlyList<ObservedBody> Bodies)> _frames = new();
        private readonly Dictionary<ulong, Transition> _transitions = new();
        private IReadOnlyList<ObservedBody>? _predicted;
        private SandboxPredictedBodies? _world;
        private double _received, _now;
        private int _upper;
        private float _minimumSpeed;
        private bool _started, _worldChanged;
        private long _previousDrawTick, _drawTick = -1;
        internal double Tick { get; private set; }

        internal void Reset()
        {
            _frames.Clear();
            _transitions.Clear();
            _world = null;
            _drawTick = -1;
            _started = false;
        }

        internal void Observe(long tick, IReadOnlyList<ObservedBody> bodies, double now)
        {
            if (_frames.Count > 0 && _frames[^1].Tick == tick) { _frames[^1] = (tick, bodies); return; }
            if (_frames.Count == 0) { Tick = tick; _now = now; }
            _frames.Add((tick, bodies));
            _received = now;
            // Up to half a second of interpolation delay, with room for the two bracketing snapshots.
            while (_frames.Count > 2 && _frames[1].Tick < tick - ArenaRules.TicksPerSecond) { _frames.RemoveAt(0); }
        }

        internal void Begin(double now, float delay, float minimumSpeed,
            SandboxPredictedBodies? world, IReadOnlyList<ObservedBody>? predicted)
        {
            _worldChanged = !ReferenceEquals(world, _world);
            _previousDrawTick = _drawTick;
            _drawTick = world?.Tick ?? -1;
            _world = world;
            _predicted = predicted;
            _minimumSpeed = Mathf.Clamp(minimumSpeed, .1f, .95f);
            if (world == null) { _transitions.Clear(); }
            if (_frames.Count == 0) { return; }
            double elapsed = Math.Max(0, now - _now);
            _now = now;
            long head = _frames[^1].Tick;
            const int rate = ArenaRules.TicksPerSecond;
            double desired = head + (now - _received - delay) * rate;
            if (!_started && desired > Tick) { Tick = Math.Min(head, desired); _started = true; }
            else if (_started)
            {
                double steps = elapsed * rate;
                Tick = Math.Min(head, Tick + steps + Math.Clamp(desired - Tick - steps, -steps * .1, steps * .1));
            }
            Tick = Math.Max(_frames[0].Tick, Tick);
            _upper = 0;
            while (_upper + 1 < _frames.Count && _frames[_upper].Tick < Tick) { _upper++; }
        }

        internal double PresentedTick(ulong id) => _transitions.TryGetValue(id, out var state) ? state.LastSampleTick : Tick;

        internal void Remove(ulong id) => _transitions.Remove(id);

        internal Pose Present(int index, ObservedBody body, Pose shown, bool created)
        {
            if (_world == null || _predicted == null || index >= _predicted.Count || _predicted[index].Id != body.Id)
            { return NetworkPose(body, Tick, _upper); }

            bool contact = _world.Affected.Contains(body.Id);
            if (!_transitions.TryGetValue(body.Id, out var state))
            {
                // A short impact can happen entirely between two draws.
                if (!contact && _world.LastContactStep(body.Id) <= _previousDrawTick)
                { return NetworkPose(body, Tick, _upper); }
                _transitions.Add(body.Id, state = new Transition());
            }

            bool first = state.LastSampleTick < 0;
            double sampleTick = _drawTick;
            Pose pose;
            if (contact)
            {
                pose = PoseOf(_predicted[index]);
                if (!created && !state.InContact && !_world.IsLocalBall(body.Id))
                { Anchor(state, shown, pose); }
                else if (!first && _worldChanged)
                {
                    var previous = _world.BodyAt((long)state.LastSampleTick, index, body.Id);
                    // A new baseline can already be newer than our last draw. Keep the
                    // local ball's jump visible even when that earlier step is unavailable.
                    if (previous != null) { Anchor(state, shown, PoseOf(previous)); }
                    else { Anchor(state, _world.IsLocalBall(body.Id) ? pose : shown, pose); }
                }
            }
            else
            {
                if (first || state.InContact)
                {
                    state.ReleaseStart = Tick;
                    state.Gap = Math.Max(0, Math.Max(_drawTick, state.LastSampleTick) - Tick);
                }
                sampleTick = ReleaseTick(state);
                // A newer snapshot or rebuilt world may revise the previously displayed step.
                // Measure the correction there so ordinary forward movement is preserved.
                if (!first && TrySample(state.LastSampleTick, index, body, out Pose before) &&
                    ((before.position - state.LastRaw.position).sqrMagnitude > 1e-8f ||
                     Mathf.Abs(Quaternion.Dot(before.rotation, state.LastRaw.rotation)) < .999999f))
                { Anchor(state, shown, before); }
                if (!TrySample(sampleTick, index, body, out pose)) { return shown; }
                if (first && !created) { Anchor(state, shown, pose); }
            }

            state.InContact = contact;
            state.LastRaw = pose;
            state.LastSampleTick = sampleTick;
            float remaining = 1 - Mathf.Clamp01((float)((_now - state.Anchored) / .1));
            if (!contact && sampleTick <= Tick && remaining == 0) { _transitions.Remove(body.Id); }
            pose.position += state.Offset * remaining;
            pose.rotation = Quaternion.Slerp(Quaternion.identity, state.RotationOffset, remaining) * pose.rotation;
            return pose;
        }

        // Measured in network playback steps. If the buffer stalls, both clocks wait together.
        // SmoothStep's steepest slope is 1.5, so this duration bounds the slowest playback rate.
        private double ReleaseTick(Transition state)
        {
            if (state.Gap <= 0) { return Tick; }
            double duration = 1.5 * state.Gap / (1 - _minimumSpeed);
            double t = Math.Clamp((Tick - state.ReleaseStart) / duration, 0, 1);
            return Tick + state.Gap * (1 - t * t * (3 - 2 * t));
        }

        private void Anchor(Transition state, Pose shown, Pose reference)
        {
            state.Anchored = _now;
            state.Offset = shown.position - reference.position;
            state.RotationOffset = shown.rotation * Quaternion.Inverse(reference.rotation);
        }

        private bool TrySample(double tick, int index, ObservedBody body, out Pose pose)
        {
            pose = default;
            if (_frames.Count == 0 || tick < _frames[0].Tick || tick > _drawTick) { return false; }
            if (tick <= _frames[^1].Tick)
            {
                int upper = _upper;
                while (upper > 0 && _frames[upper - 1].Tick >= tick) { upper--; }
                while (_frames[upper].Tick < tick) { upper++; }
                pose = NetworkPose(body, tick, upper);
                return true;
            }

            long lower = (long)Math.Floor(tick);
            var a = _world!.BodyAt(lower, index, body.Id);
            var b = _world.BodyAt((long)Math.Ceiling(tick), index, body.Id);
            if (a == null || b == null) { return false; }
            pose = Mix(PoseOf(a), PoseOf(b), (float)(tick - lower));
            return true;
        }

        private Pose NetworkPose(ObservedBody body, double tick, int upperIndex)
        {
            if (_frames.Count == 0) { return PoseOf(body); }
            var upper = _frames[upperIndex];
            var end = Find(upper.Bodies, body.Id);
            if (end == null || end.Shape != body.Shape || end.Size != body.Size) { return PoseOf(body); }
            if (upperIndex == 0 || tick == upper.Tick) { return PoseOf(end); }
            var lower = _frames[upperIndex - 1];
            var start = Find(lower.Bodies, body.Id);
            if (start == null || start.Shape != end.Shape || start.Size != end.Size) { return PoseOf(end); }
            return Mix(PoseOf(start), PoseOf(end), (float)((tick - lower.Tick) / (upper.Tick - lower.Tick)));
        }

        private static ObservedBody? Find(IReadOnlyList<ObservedBody> bodies, ulong id)
        {
            int low = 0, high = bodies.Count - 1;
            while (low <= high)
            {
                int i = (low + high) / 2;
                if (bodies[i].Id == id) { return bodies[i]; }
                if (bodies[i].Id < id) { low = i + 1; } else { high = i - 1; }
            }
            return null;
        }

        private static Pose PoseOf(ObservedBody body) => new(SandboxDisplay.Vector(body.Position), SandboxDisplay.Rotation(body.Rotation));
        private static Pose Mix(Pose a, Pose b, float t) => new(Vector3.Lerp(a.position, b.position, t), Quaternion.Slerp(a.rotation, b.rotation, t));
    }
}
