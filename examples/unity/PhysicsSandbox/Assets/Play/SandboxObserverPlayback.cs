#nullable enable
using System;
using System.Collections.Generic;
using AiNative.Physics;
using AiNative.PhysicsSandbox.Multiplayer.Protocol;
using AiNative.PhysicsSandbox.Multiplayer.Protocol.Wire;
using UnityEngine;

namespace AiNative.Examples.PhysicsPlay
{
    internal sealed class SandboxObserverPlayback
    {
        private sealed class Clock
        {
            internal double Start, Arrival;
            internal double At(double now) => Start + Math.Max(0, now - Arrival) * 60 * SandboxWire.ObserverSpeed;
        }

        private sealed class Body
        {
            internal long Stamp, IgnoreThrough;
            internal Clock? Clock;
            internal BodyTrail? Trail;
            internal bool Anchor, Local, Confirmed;
            internal Vector3 Offset;
            internal Quaternion RotationOffset = Quaternion.identity;
            internal double AnchorTick, CloseTick, LocalStart, LocalUntil, ConfirmedLeadSeconds;
            internal long FirstCorrectedFrame;
        }

        private readonly Dictionary<ulong, Body> _bodies = new Dictionary<ulong, Body>();
        private readonly Dictionary<long, Clock> _clocks = new Dictionary<long, Clock>();
        private long _first, _head, _ignoreThrough;
        private double _now, _tick;
        private IReadOnlyList<ObservedBody>? _predicted;
        private SandboxPredictedBodies? _local;
        private SandboxConfirmedPlayback? _confirmed;

        internal void Reset(long tick)
        {
            _bodies.Clear();
            _clocks.Clear();
            _ignoreThrough = tick;
        }

        internal void Remove(ulong id) => _bodies.Remove(id);

        internal void Frame(World world, int seat, long head, double now)
        {
            _head = head;
            _first = world.TrailFirstTick;
            foreach (var body in _bodies.Values) { body.Trail = null; }
            var clocks = new HashSet<long>();
            // If a second push revises a moving island, inherit its current playback time.
            // Process existing members first so boxes newly touched in this packet get the same clock.
            foreach (var trail in world.Trails)
            {
                long stamp = seat == 0 ? trail.SettledB : trail.SettledA;
                if (stamp <= _ignoreThrough || _clocks.ContainsKey(stamp)) { continue; }
                if (_bodies.TryGetValue(trail.Id, out var body) && body.Clock != null && !body.Local)
                {
                    long pushed = seat == 0 ? trail.PushedB : trail.PushedA;
                    double start = Math.Min(body.Clock.At(now), pushed - 1);
                    _clocks.Add(stamp, new Clock { Start = Math.Max(_first, start), Arrival = now });
                }
            }
            foreach (var trail in world.Trails)
            {
                long stamp = seat == 0 ? trail.SettledB : trail.SettledA;
                if (stamp <= _ignoreThrough) { continue; }
                clocks.Add(stamp);
                if (!_bodies.TryGetValue(trail.Id, out var body)) { _bodies.Add(trail.Id, body = new Body()); }
                body.Trail = trail;
                if (body.Local) { body.IgnoreThrough = Math.Max(body.IgnoreThrough, stamp); }
                if (stamp <= body.IgnoreThrough) { continue; }
                if (!_clocks.TryGetValue(stamp, out var clock))
                {
                    long pushed = seat == 0 ? trail.PushedB : trail.PushedA;
                    clock = new Clock { Start = Math.Max(_first, pushed - 1), Arrival = now };
                    _clocks.Add(stamp, clock);
                }
                if (body.Stamp != stamp || body.Clock == null || body.Clock.At(now) < _first)
                { body.Anchor = true; }
                body.Stamp = stamp;
                body.Clock = clock;
            }
            foreach (var id in new List<ulong>(_bodies.Keys))
            {
                var body = _bodies[id];
                if (body.Trail == null && !body.Local && !body.Confirmed && body.LocalUntil <= now) { _bodies.Remove(id); }
            }
            foreach (long stamp in new List<long>(_clocks.Keys))
            { if (!clocks.Contains(stamp)) { _clocks.Remove(stamp); } }
        }

        internal void BeginDraw(double now, double tick, IReadOnlyList<ObservedBody>? predicted, SandboxPredictedBodies? local, SandboxConfirmedPlayback? confirmed = null)
        {
            _now = now;
            _tick = tick;
            _predicted = predicted;
            _local = local;
            _confirmed = confirmed;
        }

        internal Pose Present(int index, ObservedBody current, Pose ordinary, Pose shown, float blend)
        {
            _bodies.TryGetValue(current.Id, out var body);
            if (_predicted != null && _local != null && _local.BeforeImpact.TryGetValue(current.Id, out var before))
            {
                if (body == null) { _bodies.Add(current.Id, body = new Body()); }
                if (!body.Local)
                {
                    bool takeover = body.Confirmed || body.Clock != null || _now < body.LocalUntil;
                    body.Offset = takeover ? shown.position - SandboxDisplay.Vector(before.Position) : Vector3.zero;
                    body.RotationOffset = takeover ? shown.rotation * Quaternion.Inverse(SandboxDisplay.Rotation(before.Rotation)) : Quaternion.identity;
                    body.LocalStart = _now;
                    double lag = body.Clock == null ? 0 : Math.Max(0, _tick - body.Clock.At(_now));
                    double pendingBlend = body.Clock == null ? 0 :
                        (body.CloseTick - Math.Min(_tick, body.Clock.At(_now))) / (60 * SandboxWire.ObserverSpeed);
                    double duration = Math.Max(pendingBlend, lag / (60 * (SandboxWire.ObserverSpeed - 1)));
                    if (body.Confirmed) { duration = Math.Max(duration, body.ConfirmedLeadSeconds); }
                    body.LocalUntil = Math.Max(body.LocalUntil, _now + Math.Max(.12, duration));
                }
                body.Local = true;
                body.Confirmed = false;
                body.IgnoreThrough = Math.Max(body.IgnoreThrough, body.Stamp);
                body.Clock = null;
                var predicted = _predicted[index];
                float residual = Remaining(body);
                return Blend(shown, new Pose(SandboxDisplay.Vector(predicted.Position) + body.Offset * residual,
                    Quaternion.Slerp(Quaternion.identity, body.RotationOffset, residual) * SandboxDisplay.Rotation(predicted.Rotation)), blend);
            }
            // A new remote push still takes ownership of its observer trajectory.
            if (body?.Clock == null && _confirmed != null && _confirmed.TryPose(index, current.Id, out var confirmed, out var bodyLead))
            {
                if (body == null) { _bodies.Add(current.Id, body = new Body()); }
                if (!body.Confirmed)
                {
                    body.Local = false;
                    body.Confirmed = true;
                    body.Offset = shown.position - confirmed.position;
                    body.RotationOffset = shown.rotation * Quaternion.Inverse(confirmed.rotation);
                    body.LocalStart = _now;
                    body.LocalUntil = _now + .12;
                }
                body.ConfirmedLeadSeconds = bodyLead;
                float residual = Remaining(body);
                return new Pose(confirmed.position + body.Offset * residual,
                    Quaternion.Slerp(Quaternion.identity, body.RotationOffset, residual) * confirmed.rotation);
            }
            if (body == null) { return ordinary; }
            body.Confirmed = false;
            if (body.Local)
            {
                body.Local = false;
                body.LocalStart = _now;
                body.LocalUntil = Math.Max(body.LocalUntil, _now + .12);
                body.FirstCorrectedFrame = _head;
                body.Offset = shown.position - SandboxDisplay.Vector(current.Position);
                body.RotationOffset = shown.rotation * Quaternion.Inverse(SandboxDisplay.Rotation(current.Rotation));
            }
            if (body.Clock == null || body.Trail == null)
            {
                if (_now < body.LocalUntil)
                {
                    var target = body.FirstCorrectedFrame == _head ?
                        new Pose(SandboxDisplay.Vector(current.Position), SandboxDisplay.Rotation(current.Rotation)) : ordinary;
                    float residual = Remaining(body);
                    return new Pose(target.position + body.Offset * residual,
                        Quaternion.Slerp(Quaternion.identity, body.RotationOffset, residual) * target.rotation);
                }
                return ordinary;
            }

            double play = Math.Min(_tick, Math.Max(_first, body.Clock.At(_now)));
            var sample = Sample(body.Trail, play - _first);
            if (body.Anchor)
            {
                body.Anchor = false;
                body.AnchorTick = play;
                long pushed = body.Trail.SettledA == body.Stamp ? body.Trail.PushedA : body.Trail.PushedB;
                double gap = Math.Max(1, Math.Max(_tick - play, body.Stamp - pushed));
                body.CloseTick = play + gap * SandboxWire.ObserverSpeed / (SandboxWire.ObserverSpeed - 1);
                body.Offset = shown.position - sample.position;
                body.RotationOffset = shown.rotation * Quaternion.Inverse(sample.rotation);
            }
            float remaining = Mathf.Clamp01((float)((body.CloseTick - play) / (body.CloseTick - body.AnchorTick)));
            if (play >= _tick && remaining <= 0)
            {
                body.Clock = null;
                body.IgnoreThrough = body.Stamp;
                return ordinary;
            }
            return new Pose(sample.position + body.Offset * remaining,
                Quaternion.Slerp(Quaternion.identity, body.RotationOffset, remaining) * sample.rotation);
        }

        private float Remaining(Body body) =>
            Mathf.Clamp01((float)((body.LocalUntil - _now) / (body.LocalUntil - body.LocalStart)));

        private static Pose Sample(BodyTrail trail, double relative)
        {
            int last = trail.Poses.Count / 7 - 1;
            relative = Math.Max(0, Math.Min(last, relative));
            int lower = (int)relative;
            Pose Read(int frame)
            {
                int i = frame * 7;
                var p = trail.Poses;
                return new Pose(new Vector3(p[i], p[i+1], p[i+2]), new Quaternion(p[i+3], p[i+4], p[i+5], p[i+6]));
            }
            return Blend(Read(lower), Read(Math.Min(last, lower + 1)), (float)(relative - lower));
        }

        private static Pose Blend(Pose a, Pose b, float t) =>
            new Pose(Vector3.Lerp(a.position, b.position, t), Quaternion.Slerp(a.rotation, b.rotation, t));
    }
}
