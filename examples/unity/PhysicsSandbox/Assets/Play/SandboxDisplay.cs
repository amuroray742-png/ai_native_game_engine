using System;
using System.Collections.Generic;
using AiNative.Core;
using AiNative.Physics;
using UnityEngine;
using Object = UnityEngine.Object;
using NVector = System.Numerics.Vector3;
using NRotation = System.Numerics.Quaternion;

namespace AiNative.Examples.PhysicsPlay
{
    internal sealed class SandboxDisplay : IDisposable
    {
        internal readonly GameObject Root;
        private readonly GameObject _box, _sphere;
        private readonly Dictionary<ulong, GameObject> _objects = new Dictionary<ulong, GameObject>();
        private readonly List<ulong> _removed = new List<ulong>();
        private readonly HashSet<ulong> _visible = new HashSet<ulong>();
        private IReadOnlyList<ObservedBody> _drawn = Array.Empty<ObservedBody>();
        internal GameObject Body(ulong id) => _objects[id];
        internal int Count => _objects.Count;
        internal long FromTick { get; private set; }
        internal long ToTick { get; private set; }
        internal float Fraction { get; private set; }

        internal SandboxDisplay(Transform parent, GameObject box, GameObject sphere)
        {
            _box = box;
            _sphere = sphere;
            Root = new GameObject("Physics bodies");
            Root.SetActive(false);
            Root.transform.SetParent(parent, false);
        }

        internal void Draw(Observation<IReadOnlyList<ObservedBody>> fromFrame, Observation<IReadOnlyList<ObservedBody>> toFrame, float fraction)
        {
            Draw(fromFrame.Tick, fromFrame.State, toFrame.Tick, toFrame.State, fraction);
        }

        internal void Draw(long fromTick, IReadOnlyList<ObservedBody> previous,
            long toTick, IReadOnlyList<ObservedBody> current, float fraction, float correctionBlend = 1f,
            SandboxObserverPlayback playback = null)
        {
            _visible.Clear();
            // Both observations are sorted by stable ID. Skip bodies removed between the two ticks.
            Bounds? arena = ArenaCutaway(current);
            int prior = 0;
            for (int index = 0; index < current.Count; ++index)
            {
                var body = current[index];
                _visible.Add(body.Id);
                bool created = !_objects.TryGetValue(body.Id, out var item);
                if (created)
                {
                    item = Object.Instantiate(body.Shape == ShapeKind.Box ? _box : _sphere, Root.transform, false);
                    item.name = "Body " + body.Id;
                    var size = Vector(body.Size);
                    item.transform.localScale = body.Shape == ShapeKind.Box ? 2 * size : Vector3.one * (2 * size.x);
                    var tint = new MaterialPropertyBlock();
                    tint.SetColor("_BaseColor", !body.Dynamic ? new Color(.20f,.29f,.36f) :
                        body.Shape == ShapeKind.Sphere ? new Color(.23f,.82f,.74f) : new Color(.98f,.57f,.32f));
                    item.GetComponent<Renderer>().SetPropertyBlock(tint);
                    _objects.Add(body.Id, item);
                }
                while (prior < previous.Count && previous[prior].Id < body.Id) { prior++; }
                var from = prior < previous.Count && previous[prior].Id == body.Id ? previous[prior] : body;
                var position = Vector3.Lerp(Vector(from.Position), Vector(body.Position), fraction);
                var rotation = Quaternion.Slerp(Rotation(from.Rotation), Rotation(body.Rotation), fraction);
                if (arena.HasValue && !body.Dynamic && body.Id <= 7)
                {
                    var solid = new Bounds(Vector(body.Position), 2 * Vector(body.Size));
                    if (body.Id == 7)
                    {
                        if (created) { item.GetComponent<Renderer>().enabled = false; }
                    }
                    else
                    {
                        var visible = new Bounds();
                        visible.SetMinMax(Vector3.Max(solid.min, arena.Value.min), Vector3.Min(solid.max, arena.Value.max));
                        position = visible.center;
                        if (created) { item.transform.localScale = visible.size; }
                    }
                }
                if (!created && playback != null)
                {
                    var pose = playback.Present(index, body, new Pose(position, rotation),
                        new Pose(item.transform.position, item.transform.rotation), correctionBlend);
                    position = pose.position;
                    rotation = pose.rotation;
                }
                item.transform.SetPositionAndRotation(position, rotation);
            }
            _removed.Clear();
            foreach (ulong id in _objects.Keys)
            {
                if (!_visible.Contains(id)) { _removed.Add(id); }
            }
            foreach (ulong id in _removed)
            {
                _objects[id].SetActive(false);
                Object.Destroy(_objects[id]);
                _objects.Remove(id);
                playback?.Remove(id);
            }
            _drawn = current;
            FromTick = fromTick;
            ToTick = toTick;
            Fraction = fraction;
        }

        // Test the displayed geometry so prediction, interpolation and the visible wall cutaway
        // agree with the pixel the player clicks. The presentation has no Unity physics colliders.
        internal bool TryPick(Ray ray, out ulong target)
        {
            float nearest = float.PositiveInfinity;
            target = 0;
            foreach (var body in _drawn)
            {
                var item = _objects[body.Id];
                if (!item.GetComponent<Renderer>().enabled) { continue; }
                var transform = item.transform;
                var local = new Ray(transform.InverseTransformPoint(ray.origin),
                    transform.InverseTransformVector(ray.direction));
                float distance;
                if (body.Shape == ShapeKind.Box)
                {
                    if (!new Bounds(Vector3.zero, Vector3.one).IntersectRay(local, out distance)) { continue; }
                }
                else
                {
                    float projection = -Vector3.Dot(local.origin, local.direction);
                    float discriminant = .25f - Vector3.Cross(local.origin, local.direction).sqrMagnitude;
                    if (discriminant < 0) { continue; }
                    float halfChord = Mathf.Sqrt(discriminant);
                    if (projection + halfChord < 0) { continue; }
                    distance = Mathf.Max(0, projection - halfChord);
                }
                float worldDistance = (transform.TransformPoint(local.GetPoint(distance)) - ray.origin).sqrMagnitude;
                if (worldDistance >= nearest) { continue; }
                nearest = worldDistance;
                target = body.Dynamic ? body.Id : 0;
            }
            return target != 0;
        }

        // The shipped scenario reserves 1 for the floor, 3..6 for its sides and 7 for the lid.
        // Custom scenes without this surround keep their original geometry.
        private static Bounds? ArenaCutaway(IReadOnlyList<ObservedBody> bodies)
        {
            if (bodies.Count < 6 || bodies[0].Id != 1 || bodies[0].Dynamic) { return null; }
            int first = bodies[1].Id == 2 ? 2 : 1;
            if (bodies.Count < first + 5) { return null; }
            for (int i = 0; i < 5; i++)
            {
                var boundary = bodies[first + i];
                if (boundary.Id != (ulong)(3 + i) || boundary.Dynamic || boundary.Shape != ShapeKind.Box ||
                    boundary.Rotation != NRotation.Identity) { return null; }
            }
            var left = bodies[first];
            var right = bodies[first + 1];
            var front = bodies[first + 2];
            var back = bodies[first + 3];
            float surface = bodies[0].Position.Y + bodies[0].Size.Y;
            const float rim = .5f;
            var min = new Vector3(left.Position.X + left.Size.X - rim, surface - 1, front.Position.Z + front.Size.Z - rim);
            var max = new Vector3(right.Position.X - right.Size.X + rim, surface + 1.25f, back.Position.Z - back.Size.Z + rim);
            if (min.x >= max.x || min.z >= max.z || bodies[first + 4].Position.Y <= surface) { return null; }
            var view = new Bounds();
            view.SetMinMax(min, max);
            return view;
        }
        internal static Vector3 Vector(NVector value) => new Vector3(value.X, value.Y, value.Z);
        internal static Quaternion Rotation(NRotation value) => new Quaternion(value.X, value.Y, value.Z, value.W);
        public void Dispose()
        {
            Root.SetActive(false);
            Object.Destroy(Root);
        }
    }
}
