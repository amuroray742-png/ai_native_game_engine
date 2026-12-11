#nullable enable
using System;
using System.Collections.Generic;
using AiNative.Hosting;
using AiNative.Physics;
using AiNative.PhysicsSandbox;
using UnityEngine;
using V = System.Numerics.Vector3;

namespace AiNative.Examples.PhysicsPlay
{
    // 网络位姿和预测位姿使用各自的显示时钟。两者都只用于绘制。
    internal sealed class ArenaPlayback
    {
        private const float ShortApproachSeconds = .55f;
        private const double MaximumApproachSpeed = 1.5;
        // 输入时钟追赶时最大以正常速度的 1.1 倍推进；估算相遇和追帧须使用同一时间单位。
        private const double FastPredictionRate = 1.1;
        private const int VelocityHistorySteps = 4;
        private const int SpeedBlendSteps = 6;
        private const float NearSurface = .08f;
        private const int ReleaseSteps = 8;
        private sealed class Transition
        {
            internal bool Following;
            internal long MovingAwaySince = -1;
            internal ApproachPlayback Approach;
            internal double LastSpeed = 1;
            internal bool WasCatchingUp;
            internal bool HadContact, CancelledReturn;
            internal double ReturnStart, ReturnBlend, ReturnStartSpeed, ReturnStartTick;
            internal bool WaitingForPose;
            internal double LastSampleTick = -1;
            internal Pose LastRaw;
            internal PlaybackHandoff Handoff;
            internal double Anchored = double.NegativeInfinity;
            internal Vector3 Offset;
            internal float PositionWeight;
            internal double PositionUpdatedAt;
            internal Quaternion RotationOffset = Quaternion.identity;

            internal void BeginReturn(double network, double shown, double minimumSpeed, bool cancelled, double networkSpeed)
            {
                CancelledReturn = cancelled;
                ReturnStart = network;
                ReturnStartTick = Math.Max(network, shown);
                // 拐开时还可能正在加速。先用最多 6 个网络步从当前速度接回一倍，再走通用减速曲线。
                ReturnBlend = cancelled ? Math.Min(SpeedBlendSteps, ReturnStartTick - network) : 0;
                ReturnStartSpeed = networkSpeed > 0 ? Math.Clamp(LastSpeed / networkSpeed, 0, MaximumApproachSpeed) : 1;
                double end = network + ReturnBlend;
                double travel = ReturnBlend * (1 + ReturnStartSpeed) / 2;
                Handoff = new PlaybackHandoff(end, Math.Max(end, ReturnStartTick + travel), minimumSpeed);
            }

            internal double ReturnTick(double network)
            {
                double elapsed = network - ReturnStart;
                if (network >= ReturnStart + ReturnBlend) { return Handoff.Sample(network); }
                double t = elapsed / ReturnBlend;
                double integrated = t * t * t * (1 - .5 * t);
                return ReturnStartTick + elapsed * ReturnStartSpeed + ReturnBlend * (1 - ReturnStartSpeed) * integrated;
            }

            internal bool KeepFollowing(bool separating, long tick, bool changedPath)
            {
                if (!separating) { MovingAwaySince = -1; }
                else if (MovingAwaySince < 0 || MovingAwaySince > tick) { MovingAwaySince = tick; }
                // 路线已错开但仍在径向靠近时，只确认三个预测步。真正接触后的分离仍沿用八步保护。
                int grace = changedPath ? 3 : ReleaseSteps;
                return MovingAwaySince < 0 || tick - MovingAwaySince < grace;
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
                _phaseSteps = PhaseSteps(predictedTick - shownTick, _startSpeed);
            }

            internal double DurationSeconds => 3 * _phaseSteps / ArenaRules.TicksPerSecond;

            internal static double PhaseSteps(double gap, double speed)
            {
                double gain = (Math.Clamp(speed, 0, MaximumApproachSpeed) + MaximumApproachSpeed) / 2 + MaximumApproachSpeed
                    + (MaximumApproachSpeed + 1) / 2 - 3;
                return Math.Max(0, gap) / gain;
            }

            internal double Sample(double now, long prediction, double previous, double previousSpeed, double elapsedSteps)
            {
                double elapsed = Math.Max(0, now - _startTime) * ArenaRules.TicksPerSecond;
                // 调速期间，计划结束时预测头仍可能多出几步；从现有速度补足，
                // 避免曲线刚恢复一倍就突然以最高速度追赶剩下的两三步。
                double rateLimit = MaximumApproachSpeed;
                double tick = prediction;
                if (elapsed < 3 * _phaseSteps)
                {
                    tick = _startTick + _startSpeed * elapsed
                        + (MaximumApproachSpeed - _startSpeed) * RampDistance(elapsed, _phaseSteps)
                        + (1 - MaximumApproachSpeed) * RampDistance(elapsed - 2 * _phaseSteps, _phaseSteps);
                }
                else
                {
                    rateLimit = IncreasingSpeedLimit(previousSpeed, elapsedSteps);
                }
                // 一张画面可能推进两个物理步，快照修订也可能使预测步暂时小于已显示步。
                return Math.Max(previous, Math.Min(Math.Min(tick, prediction), previous + rateLimit * elapsedSteps));
            }

            private static double RampDistance(double elapsed, double duration)
            {
                if (elapsed <= 0) { return 0; }
                if (elapsed >= duration) { return elapsed - duration / 2; }
                double t = elapsed / duration;
                return duration * t * t * t * (1 - .5 * t); // SmoothStep 速度的积分
            }
        }

        private static double IncreasingSpeedLimit(double previousSpeed, double elapsedSteps) =>
            Math.Clamp(previousSpeed + elapsedSteps * (MaximumApproachSpeed - 1) / SpeedBlendSteps, 0, MaximumApproachSpeed);

        private readonly SnapshotPlayback<IReadOnlyList<ObservedBody>> _playback =
            new(ArenaRules.TicksPerSecond, historySteps: ArenaRules.TicksPerSecond);
        private SnapshotInterpolation<IReadOnlyList<ObservedBody>>? _networkSample;
        private readonly Dictionary<ulong, Transition> _transitions = new();
        private IReadOnlyList<ObservedBody>? _predicted;
        private SandboxPredictedBodies? _world;
        private ObservedBody? _local;
        private int _localIndex;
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
            _localIndex = world == null || predicted == null ? -1 : FindIndex(predicted, world.LocalBodyId);
            _local = _localIndex >= 0 ? predicted![_localIndex] : null;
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

        private bool Approaching(int index, ObservedBody other, Transition? state, out bool clear, out bool movingAway)
        {
            V separation = other.Position - _local!.Position;
            V velocity = other.Velocity - _local.Velocity;
            float margin = other.Size.X + _local.Size.X + NearSurface;
            float distance = separation.Length();
            clear = distance > margin;
            movingAway = V.Dot(separation, velocity) >= -.03f * Math.Max(.001f, distance);
            if (movingAway) { return false; }

            double last = state?.LastSampleTick ?? _previousNetworkTick;
            double speed = state?.LastSpeed ?? _networkSpeed;
            double gap = last < 0 ? 0 : Math.Max(0, _drawTick - last);
            double seconds = 3 * ApproachPlayback.PhaseSteps(gap, speed) / ArenaRules.TicksPerSecond;
            if (state != null && state.Following) { seconds = Math.Max(seconds, state.Approach.DurationSeconds); }
            // 正常曲线先追回原来的帧差。期间预测头还可能额外前进，余差以两时钟的相对速度追回。
            double pacedSeconds = seconds * FastPredictionRate * (MaximumApproachSpeed - 1) / (MaximumApproachSpeed - FastPredictionRate);
            float horizon = (float)Math.Max(ShortApproachSeconds, pacedSeconds);
            // 刚开始转向时，修订快照可能暂时抹去几步加速度历史。
            // 若当前速度仍会相撞，已进入的预测保持到惯性轨迹也能错开，避免来回切换。
            if (state != null && state.Following && SegmentEntersRange(separation, velocity * horizon, margin))
            { return true; }
            V acceleration = RelativeAcceleration(index, other.Id);
            return PathEntersRange(separation, velocity, acceleration, horizon, margin);
        }

        private V RelativeAcceleration(int index, ulong otherId)
        {
            long end = _drawTick;
            long start = end - VelocityHistorySteps;
            var otherBefore = _world!.BodyAt(start, index, otherId);
            var localBefore = _world.BodyAt(start, _localIndex, _local!.Id);
            if (otherBefore == null || localBefore == null) { return V.Zero; }
            var otherNow = _world.CurrentBodies[index];
            var localNow = _world.CurrentBodies[_localIndex];
            V change = (otherNow.Velocity - otherBefore.Velocity) - (localNow.Velocity - localBefore.Velocity);
            V acceleration = change * (ArenaRules.TicksPerSecond / (float)VelocityHistorySteps);
            // 碰撞和跳跃的瞬时冲量不能当成持续的摇杆加速。
            return acceleration.LengthSquared() <= 32 * 32 ? acceleration : V.Zero;
        }

        private static bool PathEntersRange(V start, V velocity, V acceleration, float horizon, float radius)
        {
            // 在近处按最近几步的加速度扫过四段短弦，更远处只延续末速度。全程在三维空间判断。
            float curved = Math.Min(ShortApproachSeconds, horizon);
            float dt = curved / 4;
            for (int i = 0; i < 4; i++)
            {
                V travel = (velocity + .5f * dt * acceleration) * dt;
                if (SegmentEntersRange(start, travel, radius)) { return true; }
                start += travel;
                velocity += acceleration * dt;
            }
            return SegmentEntersRange(start, velocity * (horizon - curved), radius);
        }

        private static bool SegmentEntersRange(V start, V travel, float radius)
        {
            float lengthSquared = travel.LengthSquared();
            float t = lengthSquared > 0 ? Math.Clamp(-V.Dot(start, travel) / lengthSquared, 0, 1) : 0;
            return (start + t * travel).LengthSquared() <= radius * radius;
        }

        internal Pose Present(int index, ObservedBody body, Pose shown, bool created)
        {
            if (_world == null || _predicted == null || index >= _predicted.Count || _predicted[index].Id != body.Id)
            { return NetworkPose(body, _networkSample); }

            bool contact = _world.Affected.Contains(body.Id);
            bool touchedSinceDraw = _world.LastContactStep(body.Id) > _previousDrawTick;
            bool otherPlayer = _local != null && !_world.IsLocalBall(body.Id) && _world.IsPlayerBall(body.Id);
            _transitions.TryGetValue(body.Id, out var state);
            bool clear = false, movingAway = false;
            bool approaching = otherPlayer && Approaching(index, _predicted[index], state, out clear, out movingAway);
            if (state == null)
            {
                // 短暂碰撞可能在相邻两次绘制之间开始并结束。
                if (!approaching && !contact && !touchedSinceDraw)
                { return NetworkPose(body, _networkSample); }
                _transitions.Add(body.Id, state = new Transition());
            }

            bool first = state.LastSampleTick < 0;
            if (!state.Following) { state.HadContact = false; }
            state.HadContact |= contact || touchedSinceDraw;
            bool follow = contact || approaching || (otherPlayer && touchedSinceDraw);
            if (otherPlayer && state.Following && !follow)
            {
                follow = state.KeepFollowing(clear && (movingAway || !state.HadContact), _drawTick, !state.HadContact && !movingAway);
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
                    sampleTick = state.Approach.Sample(_now, _drawTick, shownTick, first ? _networkSpeed : state.LastSpeed, _elapsedSteps);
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
                    bool cancelled = otherPlayer && state.Following && !state.HadContact;
                    state.BeginReturn(cancelled ? _previousNetworkTick : Tick, startTick, _minimumSpeed,
                        cancelled, _networkSpeed);
                }
                sampleTick = state.ReturnTick(Tick);
                if (otherPlayer && !first)
                {
                    // 预测头可能一帧走一步、下一帧走两步。取未来的步会令本帧停住、下一帧突进。
                    double available = Math.Max(0, _drawTick - state.LastSampleTick);
                    // 拐开时可能刚追到最新物理步。留一小段已知轨迹给同一步内的下一张画面，
                    // 避免渲染间隔忽长忽短时反复停住和追赶。远离预测头后仍按正常交回曲线播放。
                    double rateLimit = MaximumApproachSpeed;
                    if (state.CancelledReturn)
                    {
                        available *= _elapsedSteps / (1 + _elapsedSteps);
                        rateLimit = IncreasingSpeedLimit(state.LastSpeed, _elapsedSteps);
                    }
                    double advance = Math.Min(available, rateLimit * _elapsedSteps);
                    sampleTick = Math.Clamp(sampleTick, state.LastSampleTick, state.LastSampleTick + advance);
                }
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
                if ((follow || state.CancelledReturn) && length > 0 && state.PositionWeight > 0)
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
            if (!follow && Math.Abs(sampleTick - Tick) < 1e-7 && positionWeight == 0 && remaining == 0) { _transitions.Remove(body.Id); }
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
            int index = FindIndex(bodies, id);
            return index < 0 ? null : bodies[index];
        }

        private static int FindIndex(IReadOnlyList<ObservedBody> bodies, ulong id)
        {
            int low = 0, high = bodies.Count - 1;
            while (low <= high)
            {
                int i = (low + high) / 2;
                if (bodies[i].Id == id) { return i; }
                if (bodies[i].Id < id) { low = i + 1; } else { high = i - 1; }
            }
            return -1;
        }

        private static Pose PoseOf(ObservedBody body) => new(SandboxDisplay.Vector(body.Position), SandboxDisplay.Rotation(body.Rotation));
        private static Pose Mix(Pose a, Pose b, float t) => new(Vector3.Lerp(a.position, b.position, t), Quaternion.Slerp(a.rotation, b.rotation, t));
    }
}
