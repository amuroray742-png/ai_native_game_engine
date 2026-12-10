using System;
using System.Collections.Generic;
using AiNative.Core;
using AiNative.Physics;
using AiNative.PhysicsSandbox.Multiplayer.Protocol.Wire;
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
        private readonly Dictionary<ulong, (ShapeKind Shape, NVector Size, int Seat)> _appearance = new();
        private IReadOnlyList<ObservedBody> _drawn = Array.Empty<ObservedBody>();
        internal GameObject Body(ulong id) => _objects[id];
        internal Bounds? ArenaFloor { get; private set; }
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
            SandboxObserverPlayback playback = null, IReadOnlyList<ArenaSeat> players = null, ArenaPlayback arenaPlayback = null)
        {
            _visible.Clear();
            // Both observations are sorted by stable ID. Skip bodies removed between the two ticks.
            ArenaFloor = players == null ? MeasureArenaFloor(current) : MatchBounds(current);
            int prior = 0;
            for (int index = 0; index < current.Count; ++index)
            {
                var body = current[index];
                _visible.Add(body.Id);
                int seat = -1;
                if (players != null && body.Dynamic)
                {
                    foreach (var player in players)
                    { if (player.BodyId == body.Id) { seat = player.Seat; break; } }
                }
                var appearance = (body.Shape, body.Size, seat);
                // A rollback may reuse an allocated ID for a different spawn.
                if (_appearance.TryGetValue(body.Id, out var shown) && shown != appearance)
                { Remove(body.Id, playback, arenaPlayback); }
                bool created = !_objects.TryGetValue(body.Id, out var item);
                if (created)
                {
                    item = Object.Instantiate(body.Shape == ShapeKind.Box ? _box : _sphere, Root.transform, false);
                    item.name = "Body " + body.Id;
                    var size = Vector(body.Size);
                    item.transform.localScale = body.Shape == ShapeKind.Box ? 2 * size : Vector3.one * (2 * size.x);
                    var tint = new MaterialPropertyBlock();
                    bool edge = players == null && ArenaFloor.HasValue && IsArenaWall(body.Id);
                    Color color = edge ? new Color(.55f, .72f, .80f) : !body.Dynamic ? new Color(.20f,.29f,.36f) :
                        players != null ? (seat >= 0 ? PlayerColor(seat) : new Color(.65f,.68f,.70f)) :
                        body.Shape == ShapeKind.Sphere ? new Color(.23f,.82f,.74f) : new Color(.98f,.57f,.32f);
                    tint.SetColor("_BaseColor", color);
                    item.GetComponent<Renderer>().SetPropertyBlock(tint);
                    _objects.Add(body.Id, item);
                    _appearance.Add(body.Id, appearance);
                }
                while (prior < previous.Count && previous[prior].Id < body.Id) { prior++; }
                var from = (!created || players == null) && prior < previous.Count && previous[prior].Id == body.Id ? previous[prior] : body;
                var position = Vector3.Lerp(Vector(from.Position), Vector(body.Position), fraction);
                var rotation = Quaternion.Slerp(Rotation(from.Rotation), Rotation(body.Rotation), fraction);
                if (players == null && ArenaFloor is Bounds floor && (body.Id == 1 || IsArenaWall(body.Id) || body.Id == 7))
                {
                    if (body.Id == 7) { item.GetComponent<Renderer>().enabled = false; }
                    else
                    {
                        // Sides are drawn only as narrow markings flush with the playable floor.
                        Bounds visible = body.Id == 1 ? floor : FloorMarking(body.Id, floor);
                        position = visible.center;
                        if (created) { item.transform.localScale = visible.size; }
                    }
                }
                // Draw the tall collision rails as low curbs so the near wall cannot hide the balls.
                if (players != null && !body.Dynamic && body.Size.Y > 1f)
                {
                    position.y = .10f;
                    if (created) { item.transform.localScale = new Vector3(body.Size.X * 2, .20f, body.Size.Z * 2); }
                }
                if (body.Dynamic && arenaPlayback != null)
                {
                    var pose = arenaPlayback.Present(index, body, new Pose(item.transform.position, item.transform.rotation), created);
                    position = pose.position;
                    rotation = pose.rotation;
                }
                else if (!created && body.Dynamic && playback != null)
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
            { Remove(id, playback, arenaPlayback); }
            _drawn = current;
            FromTick = fromTick;
            ToTick = toTick;
            Fraction = fraction;
        }

        private void Remove(ulong id, SandboxObserverPlayback playback, ArenaPlayback arenaPlayback)
        {
            _objects[id].SetActive(false);
            Object.Destroy(_objects[id]);
            _objects.Remove(id);
            _appearance.Remove(id);
            playback?.Remove(id);
            arenaPlayback?.Remove(id);
        }

        internal static Color PlayerColor(int seat) => seat switch
        {
            0 => new Color(1f, .42f, .29f),
            1 => new Color(.30f, .76f, 1f),
            2 => new Color(1f, .83f, .25f),
            3 => new Color(.72f, .54f, 1f),
            _ => throw new ArgumentOutOfRangeException(nameof(seat))
        };

        private static Bounds? MatchBounds(IReadOnlyList<ObservedBody> bodies)
        {
            Bounds? result = null;
            foreach (var body in bodies)
            {
                if (body.Dynamic || body.Size.Y > 1f) { continue; }
                var block = new Bounds(Vector(body.Position), Vector(body.Size) * 2);
                if (result is Bounds bounds) { bounds.Encapsulate(block); result = bounds; }
                else { result = block; }
            }
            return result;
        }

        // Pick the rendered pose, including prediction and interpolation. Floor markings are scenery.
        internal bool TryPick(Ray ray, out ulong target)
        {
            float nearest = float.PositiveInfinity;
            target = 0;
            foreach (var body in _drawn)
            {
                if (ArenaFloor.HasValue && IsArenaWall(body.Id)) { continue; }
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

        private static bool IsArenaWall(ulong id) => id >= 3 && id <= 6;

        private static Bounds FloorMarking(ulong wall, Bounds floor)
        {
            float width = Mathf.Min(.18f, Mathf.Min(floor.extents.x, floor.extents.z));
            const float height = .012f;
            var center = floor.center;
            center.y = floor.max.y + height / 2;
            if (wall == 3 || wall == 4)
            {
                center.x = wall == 3 ? floor.min.x + width / 2 : floor.max.x - width / 2;
                return new Bounds(center, new Vector3(width, height, floor.size.z));
            }
            center.z = wall == 5 ? floor.min.z + width / 2 : floor.max.z - width / 2;
            return new Bounds(center, new Vector3(floor.size.x - 2 * width, height, width));
        }

        // The shipped scenario reserves 1 for the floor, 3..6 for its sides and 7 for the lid.
        // Custom scenes without this surround keep their original geometry.
        private static Bounds? MeasureArenaFloor(IReadOnlyList<ObservedBody> bodies)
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
            var min = new Vector3(left.Position.X + left.Size.X, surface - 1, front.Position.Z + front.Size.Z);
            var max = new Vector3(right.Position.X - right.Size.X, surface, back.Position.Z - back.Size.Z);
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
