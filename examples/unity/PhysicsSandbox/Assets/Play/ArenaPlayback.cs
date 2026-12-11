#nullable enable
using System;
using System.Collections.Generic;
using AiNative.Hosting;
using AiNative.Physics;
using AiNative.PhysicsSandbox;
using UnityEngine;

namespace AiNative.Examples.PhysicsPlay
{
    // Network poses and predicted poses are drawn on different clocks. Neither is written back to Jolt.
    internal sealed class ArenaPlayback
    {
        private const float ApproachSeconds = .55f;
        private const float CatchUpSeconds = .16f;
        private const float NearSurface = .08f;
        private const int ReleaseSteps = 8;
        private sealed class Transition
        {
            internal bool Following;
            internal long MovingAwaySince = -1;
            internal double ApproachStart, ApproachLag;
            internal float CatchUpDuration;
            internal bool WasCatchingUp;
            internal double LastSampleTick = -1;
            internal Pose LastRaw;
            internal PlaybackHandoff Handoff;
            internal double Anchored = double.NegativeInfinity;
            internal Vector3 Offset;
            internal float PositionWeight;
            internal double PositionUpdatedAt;
            internal Quaternion RotationOffset = Quaternion.identity;

            internal bool KeepFollowing(bool separating, long tick)
            {
                if (!separating) { MovingAwaySince = -1; }
                else if (MovingAwaySince < 0 || MovingAwaySince > tick) { MovingAwaySince = tick; }
                return MovingAwaySince < 0 || tick - MovingAwaySince < ReleaseSteps;
            }
        }

        private readonly SnapshotPlayback<IReadOnlyList<ObservedBody>> _playback =
            new(ArenaRules.TicksPerSecond, historySteps: ArenaRules.TicksPerSecond);
        private SnapshotInterpolation<IReadOnlyList<ObservedBody>>? _networkSample;
        private readonly Dictionary<ulong, Transition> _transitions = new();
        private IReadOnlyList<ObservedBody>? _predicted;
        private SandboxPredictedBodies? _world;
        private ObservedBody? _local;
        private double _now;
        private float _minimumSpeed;
        private bool _worldChanged;
        private long _previousDrawTick, _drawTick = -1;
        private double _previousNetworkTick;
        internal double Tick => _playback.Tick;

        internal void Reset()
        {
            _playback.Reset();
            _networkSample = null;
            _transitions.Clear();
            _world = null;
            _drawTick = -1;
        }

        internal void Observe(long tick, IReadOnlyList<ObservedBody> bodies, double now) =>
            _playback.Observe(tick, bodies, now);

        internal void Begin(double now, float delay, float minimumSpeed,
            SandboxPredictedBodies? world, IReadOnlyList<ObservedBody>? predicted)
        {
            _worldChanged = !ReferenceEquals(world, _world);
            _previousDrawTick = _drawTick;
            _drawTick = world?.Tick ?? -1;
            _world = world;
            _predicted = predicted;
            _local = world == null || predicted == null ? null : Find(predicted, world.LocalBodyId);
            _minimumSpeed = Mathf.Clamp(minimumSpeed, .1f, .95f);
            if (world == null) { _transitions.Clear(); }
            _now = now;
            _previousNetworkTick = _playback.Tick;
            _playback.Advance(now, delay);
            _networkSample = _playback.TrySample(Tick, out var sample) ? sample : null;
        }

        internal double PresentedTick(ulong id) => _transitions.TryGetValue(id, out var state) ? state.LastSampleTick : Tick;
        internal bool FollowsPrediction(ulong id) => _transitions.TryGetValue(id, out var state) && state.Following;

        internal void Remove(ulong id) => _transitions.Remove(id);

        // Look along the relative trajectory of the two spheres. Nearby parallel traffic and
        // a fast pass to the side do not qualify. Measured in the predicted 3D world, including jumps.
        private bool Approaching(ObservedBody other, out bool separating, out float duration)
        {
            var separation = other.Position - _local!.Position;
            var velocity = other.Velocity - _local.Velocity;
            float radius = other.Size.X + _local.Size.X;
            float distance = separation.Length();
            float dot = System.Numerics.Vector3.Dot(separation, velocity);
            float radialSpeed = dot / Math.Max(.001f, distance);
            duration = CatchUpSeconds;
            // An abandoned approach can leave both balls parked apart. A clear gap
            // that stays open for the grace period also hands back to network playback.
            separating = distance > radius + NearSurface && radialSpeed >= -.03f;
            if (radialSpeed >= -.03f) { return false; }
            // When a turn reveals the approach late, use the time left before the
            // surfaces meet. Keep at least one physical step for the visual handoff.
            duration = Math.Clamp((distance - radius) / -radialSpeed, 1f / ArenaRules.TicksPerSecond, CatchUpSeconds);
            float closestTime = Math.Clamp(-dot / velocity.LengthSquared(), 0f, ApproachSeconds);
            float margin = radius + NearSurface;
            return (separation + velocity * closestTime).LengthSquared() <= margin * margin;
        }

        internal Pose Present(int index, ObservedBody body, Pose shown, bool created)
        {
            if (_world == null || _predicted == null || index >= _predicted.Count || _predicted[index].Id != body.Id)
            { return NetworkPose(body, _networkSample); }

            bool contact = _world.Affected.Contains(body.Id);
            bool touchedSinceDraw = _world.LastContactStep(body.Id) > _previousDrawTick;
            bool otherPlayer = _local != null && !_world.IsLocalBall(body.Id) && _world.IsPlayerBall(body.Id);
            bool separating = false;
            float duration = CatchUpSeconds;
            bool approaching = otherPlayer && Approaching(_predicted[index], out separating, out duration);
            if (!_transitions.TryGetValue(body.Id, out var state))
            {
                // A short impact can happen entirely between two draws.
                if (!approaching && !contact && !touchedSinceDraw)
                { return NetworkPose(body, _networkSample); }
                _transitions.Add(body.Id, state = new Transition());
            }

            bool first = state.LastSampleTick < 0;
            bool follow = contact || approaching || (otherPlayer && touchedSinceDraw);
            if (otherPlayer && state.Following && !follow)
            {
                follow = state.KeepFollowing(separating, _drawTick);
            }
            else { state.MovingAwaySince = -1; }
            double sampleTick = _drawTick;
            Pose pose;
            if (follow)
            {
                if (!state.Following)
                {
                    state.ApproachStart = _now;
                    state.CatchUpDuration = duration;
                    // The image still shows the preceding render, even if several network
                    // ticks elapsed before this call. That travel belongs to playback time.
                    double shownTick = first ? _previousNetworkTick : state.LastSampleTick;
                    state.ApproachLag = approaching && !contact ? Math.Max(0, _drawTick - shownTick) : 0;
                }
                // Catch up along the recorded trajectory before impact so fast-moving balls
                // keep their own motion; a position offset here would persist into the collision.
                float progress = Mathf.Clamp01((float)((_now - state.ApproachStart) / state.CatchUpDuration));
                if (otherPlayer)
                {
                    sampleTick = Math.Max(state.LastSampleTick, _drawTick - state.ApproachLag * (1 - Mathf.SmoothStep(0, 1, progress)));
                    if (sampleTick > _drawTick) { return shown; }
                }
                pose = PoseOf(_predicted[index]);
                if (sampleTick < _drawTick && !TrySample(sampleTick, index, body, out pose)) { return shown; }
                if (!created && !state.Following && !_world.IsLocalBall(body.Id))
                { Anchor(state, shown, pose, holdFirstFrame: true); }
                else if (!first && otherPlayer && (_worldChanged || state.WasCatchingUp) &&
                    TrySample(state.LastSampleTick, index, body, out Pose previousPose))
                {
                    // A fractional point can migrate from predicted history to authoritative
                    // history while catching up. Compare the exact same instant on both paths.
                    if (Revised(previousPose, state.LastRaw)) { Anchor(state, shown, previousPose); }
                }
                else if (!first && _worldChanged)
                {
                    var previous = state.LastSampleTick == Math.Floor(state.LastSampleTick) ?
                        _world.BodyAt((long)state.LastSampleTick, index, body.Id) : null;
                    // A new baseline can already be newer than our last draw. Keep the
                    // local ball's jump visible even when that earlier step is unavailable.
                    Pose reference = previous == null ? pose : PoseOf(previous);
                    if (Revised(reference, state.LastRaw))
                    {
                        Pose origin = previous == null && _world.IsLocalBall(body.Id) ? pose : shown;
                        Anchor(state, origin, reference);
                    }
                }
            }
            else
            {
                if (first || state.Following)
                {
                    double startTick = otherPlayer && !first ? state.LastSampleTick : Math.Max(_drawTick, state.LastSampleTick);
                    state.Handoff = new PlaybackHandoff(Tick, Math.Max(Tick, startTick), _minimumSpeed);
                }
                sampleTick = state.Handoff.Sample(Tick);
                // A newer snapshot or rebuilt world may revise the previously displayed step.
                // Measure the correction there so ordinary forward movement is preserved.
                if (!first && TrySample(state.LastSampleTick, index, body, out Pose before) &&
                    Revised(before, state.LastRaw))
                { Anchor(state, shown, before); }
                if (!TrySample(sampleTick, index, body, out pose)) { return shown; }
                if (first && !created) { Anchor(state, shown, pose, holdFirstFrame: true); }
            }

            state.Following = follow;
            state.WasCatchingUp = follow && sampleTick < _drawTick;
            state.LastRaw = pose;
            state.LastSampleTick = sampleTick;
            float remaining = 1 - Mathf.Clamp01((float)((_now - state.Anchored) / .1));
            // Preserve real motion. Only the remaining presentation error is rate-limited:
            // recontact at a wall can leave half a metre between the two timelines.
            float positionWeight = remaining;
            if (!_world.IsLocalBall(body.Id))
            {
                float length = state.Offset.magnitude;
                float speed = Mathf.Min(.6f, length / .1f);
                float travel = Mathf.Min(.01f, speed * (float)Math.Max(0, _now - state.PositionUpdatedAt));
                if (follow && length > 0 && state.PositionWeight > 0)
                {
                    Vector3 direction = state.Offset / length;
                    // While the ball rebounds, correcting against its velocity can cancel real
                    // travel, but must never reverse it (even if two draws use the same tick).
                    Vector3 velocity = SandboxDisplay.Vector(_predicted[index].Velocity);
                    float opposing = Vector3.Dot(velocity, direction);
                    if (velocity.sqrMagnitude > 1e-6f && opposing > 0)
                    {
                        Vector3 uncorrected = pose.position + state.Offset * state.PositionWeight;
                        float alongVelocity = Vector3.Dot(uncorrected - shown.position, velocity);
                        travel = Mathf.Min(travel, Mathf.Max(0, alongVelocity) / opposing);
                    }
                }
                positionWeight = length > 0 ? Mathf.MoveTowards(state.PositionWeight, 0, travel / length) : 0;
            }
            state.PositionWeight = positionWeight;
            state.PositionUpdatedAt = _now;
            if (!follow && sampleTick <= Tick && positionWeight == 0 && remaining == 0) { _transitions.Remove(body.Id); }
            pose.position += state.Offset * positionWeight;
            pose.rotation = Quaternion.Slerp(Quaternion.identity, state.RotationOffset, remaining) * pose.rotation;
            return pose;
        }

        private static bool Revised(Pose sample, Pose previous) =>
            (sample.position - previous.position).sqrMagnitude > 1e-8f ||
            Mathf.Abs(Quaternion.Dot(sample.rotation, previous.rotation)) < .999999f;

        private void Anchor(Transition state, Pose shown, Pose reference, bool holdFirstFrame = false)
        {
            state.Anchored = _now;
            if (holdFirstFrame) { state.PositionUpdatedAt = _now; }
            state.PositionWeight = 1;
            state.Offset = shown.position - reference.position;
            state.RotationOffset = shown.rotation * Quaternion.Inverse(reference.rotation);
        }

        private bool TrySample(double tick, int index, ObservedBody body, out Pose pose)
        {
            pose = default;
            if (!_networkSample.HasValue || tick > _drawTick) { return false; }
            if (_playback.TrySample(tick, out var sample))
            {
                pose = NetworkPose(body, sample);
                return true;
            }
            if (tick < Tick) { return false; }

            long lower = (long)Math.Floor(tick);
            var a = _world!.BodyAt(lower, index, body.Id);
            var b = _world.BodyAt((long)Math.Ceiling(tick), index, body.Id);
            if (a == null || b == null) { return false; }
            pose = Mix(PoseOf(a), PoseOf(b), (float)(tick - lower));
            return true;
        }

        private static Pose NetworkPose(ObservedBody body, SnapshotInterpolation<IReadOnlyList<ObservedBody>>? sample)
        {
            if (!sample.HasValue) { return PoseOf(body); }
            var pair = sample.Value;
            var end = Find(pair.To, body.Id);
            if (end == null || end.Shape != body.Shape || end.Size != body.Size) { return PoseOf(body); }
            if (pair.Fraction == 0) { return PoseOf(end); }
            var start = Find(pair.From, body.Id);
            if (start == null || start.Shape != end.Shape || start.Size != end.Size) { return PoseOf(end); }
            return Mix(PoseOf(start), PoseOf(end), (float)pair.Fraction);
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
