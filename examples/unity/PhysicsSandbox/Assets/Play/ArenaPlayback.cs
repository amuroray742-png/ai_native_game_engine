#nullable enable
using System;
using System.Collections.Generic;
using AiNative.Hosting;
using AiNative.Physics;
using AiNative.PhysicsSandbox;
using UnityEngine;

namespace AiNative.Examples.PhysicsPlay
{
    // 网络位姿和预测位姿使用各自的显示时钟。两者都只用于绘制。
    internal sealed class ArenaPlayback
    {
        private const float ApproachSeconds = .55f;
        private const double MaximumApproachSpeed = 1.5;
        private const float NearSurface = .08f;
        private const int ReleaseSteps = 8;
        private sealed class Transition
        {
            internal bool Following;
            internal long MovingAwaySince = -1;
            internal ApproachPlayback Approach;
            internal double LastSpeed = 1;
            internal bool WasCatchingUp;
            internal bool WaitingForPose;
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

        // 三段等时的速度曲线：从画面现有速度提到上限，保持上限，再回到正常速度。
        // 按速度曲线的面积消掉实际帧差，接触事件不截断这条轨迹。
        private readonly struct ApproachPlayback
        {
            private readonly double _startTick, _startTime, _startSpeed, _phaseSteps;

            internal ApproachPlayback(double shownTick, double predictedTick, double startSpeed, double now)
            {
                _startTick = shownTick;
                _startTime = now;
                _startSpeed = Math.Clamp(startSpeed, 0, MaximumApproachSpeed);
                double gain = (_startSpeed + MaximumApproachSpeed) / 2 + MaximumApproachSpeed
                    + (MaximumApproachSpeed + 1) / 2 - 3;
                _phaseSteps = Math.Max(0, predictedTick - shownTick) / gain;
            }

            internal double Sample(double now, long prediction, double previous, double elapsedSteps)
            {
                double elapsed = Math.Max(0, now - _startTime) * ArenaRules.TicksPerSecond;
                double tick = prediction;
                if (elapsed < 3 * _phaseSteps)
                {
                    tick = _startTick + _startSpeed * elapsed
                        + (MaximumApproachSpeed - _startSpeed) * RampDistance(elapsed, _phaseSteps)
                        + (1 - MaximumApproachSpeed) * RampDistance(elapsed - 2 * _phaseSteps, _phaseSteps);
                }
                // 一张画面可能推进两个物理步，快照修订也可能使预测步暂时小于已显示步。
                return Math.Max(previous, Math.Min(Math.Min(tick, prediction), previous + MaximumApproachSpeed * elapsedSteps));
            }

            private static double RampDistance(double elapsed, double duration)
            {
                if (elapsed <= 0) { return 0; }
                if (elapsed >= duration) { return elapsed - duration / 2; }
                double t = elapsed / duration;
                return duration * t * t * t * (1 - .5 * t); // SmoothStep 速度的积分
            }
        }

        private readonly SnapshotPlayback<IReadOnlyList<ObservedBody>> _playback =
            new(ArenaRules.TicksPerSecond, historySteps: ArenaRules.TicksPerSecond);
        private SnapshotInterpolation<IReadOnlyList<ObservedBody>>? _networkSample;
        private readonly Dictionary<ulong, Transition> _transitions = new();
        private IReadOnlyList<ObservedBody>? _predicted;
        private SandboxPredictedBodies? _world;
        private ObservedBody? _local;
        private double _now, _elapsedSteps, _networkSpeed;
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
            _elapsedSteps = 0;
            _previousNetworkTick = -1;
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
            _networkSpeed = _elapsedSteps > 0 && _previousNetworkTick >= 0
                ? Math.Max(0, (Tick - _previousNetworkTick) / _elapsedSteps) : 1;
            _elapsedSteps = Math.Max(0, now - _now) * ArenaRules.TicksPerSecond;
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
        private bool Approaching(ObservedBody other, out bool separating)
        {
            var separation = other.Position - _local!.Position;
            var velocity = other.Velocity - _local.Velocity;
            float radius = other.Size.X + _local.Size.X;
            float distance = separation.Length();
            float dot = System.Numerics.Vector3.Dot(separation, velocity);
            float radialSpeed = dot / Math.Max(.001f, distance);
            // An abandoned approach can leave both balls parked apart. A clear gap
            // that stays open for the grace period also hands back to network playback.
            separating = distance > radius + NearSurface && radialSpeed >= -.03f;
            if (radialSpeed >= -.03f) { return false; }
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
            bool approaching = otherPlayer && Approaching(_predicted[index], out separating);
            if (!_transitions.TryGetValue(body.Id, out var state))
            {
                // 短暂碰撞可能在相邻两次绘制之间开始并结束。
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
                double shownTick = first ? _previousNetworkTick : state.LastSampleTick;
                if (otherPlayer)
                {
                    if (shownTick < 0 || created) { shownTick = _drawTick; }
                    if (!state.Following)
                    {
                        double speed = first ? _networkSpeed : state.LastSpeed;
                        // 第一次绘制过渡时仍按原速度前进，随后才逐渐加速。
                        double entry = Math.Min(_drawTick, shownTick + Math.Clamp(speed, 0, MaximumApproachSpeed) * _elapsedSteps);
                        state.Approach = new ApproachPlayback(entry, _drawTick, speed, _now);
                    }
                    sampleTick = state.Approach.Sample(_now, _drawTick, shownTick, _elapsedSteps);
                    if (sampleTick > _drawTick) { return shown; }
                }
                pose = PoseOf(_predicted[index]);
                if (sampleTick < _drawTick && !TrySample(sampleTick, index, body, out pose))
                {
                    // 快照修订可能清掉这段预测历史。保持画面，取样时钟继续限速向前找可用记录。
                    state.Following = true;
                    state.LastSampleTick = sampleTick;
                    state.LastSpeed = 0;
                    state.WaitingForPose = true;
                    return shown;
                }
                if (!created && !state.Following && !_world.IsLocalBall(body.Id))
                {
                    Pose previous = pose;
                    if (otherPlayer && TrySample(shownTick, index, body, out Pose sampled)) { previous = sampled; }
                    Anchor(state, shown, previous, holdFirstFrame: true);
                }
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
                    // 新基线可能比上次绘制的步还新。即使找不到上次绘制的步骤，
                    // 也要保留本机球的起跳表现。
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
                // 新快照或重建后的世界可能修订上次绘制的步。
                // 在同一步计算校正量，以保留正常的向前移动。
                if (!first && TrySample(state.LastSampleTick, index, body, out Pose before) &&
                    Revised(before, state.LastRaw))
                { Anchor(state, shown, before); }
                if (!TrySample(sampleTick, index, body, out pose)) { return shown; }
                if (first && !created) { Anchor(state, shown, pose, holdFirstFrame: true); }
            }

            if (state.WaitingForPose)
            {
                Anchor(state, shown, pose, holdFirstFrame: true);
                state.WaitingForPose = false;
            }
            state.Following = follow;
            state.WasCatchingUp = follow && sampleTick < _drawTick;
            state.LastRaw = pose;
            if (!first && _elapsedSteps > 0) { state.LastSpeed = Math.Max(0, sampleTick - state.LastSampleTick) / _elapsedSteps; }
            state.LastSampleTick = sampleTick;
            float remaining = 1 - Mathf.Clamp01((float)((_now - state.Anchored) / .1));
            // 限速只作用于剩余显示偏差，确保真实运动保留。
            // 两条时间线在墙边重新接触时可能相差半米。
            float positionWeight = remaining;
            if (!_world.IsLocalBall(body.Id))
            {
                float length = state.Offset.magnitude;
                float speed = Mathf.Min(.6f, length / .1f);
                float travel = Mathf.Min(.01f, speed * (float)Math.Max(0, _now - state.PositionUpdatedAt));
                if (follow && length > 0 && state.PositionWeight > 0)
                {
                    Vector3 direction = state.Offset / length;
                    // 反弹时，反向校正最多抵消本次真实位移，避免使运动反向。
                    // 连续两次绘制使用同一 Tick 时也遵守此约束。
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
