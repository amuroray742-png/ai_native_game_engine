using System;
using System.Collections.Generic;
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
        internal GameObject Body(ulong id) => _objects[id];
        internal Bounds? ArenaFloor { get; private set; }
        internal int Count => _objects.Count;
        internal SandboxDisplay(Transform parent, GameObject box, GameObject sphere)
        {
            _box = box;
            _sphere = sphere;
            Root = new GameObject("Physics bodies");
            Root.SetActive(false);
            Root.transform.SetParent(parent, false);
        }

        internal void Draw(IReadOnlyList<ObservedBody> previous, IReadOnlyList<ObservedBody> current,
            float fraction, IReadOnlyList<ArenaSeat> players, ArenaPlayback arenaPlayback = null)
        {
            _visible.Clear();
            // Both observations are sorted by stable ID. Skip bodies removed between the two ticks.
            ArenaFloor = MatchBounds(current);
            int prior = 0;
            for (int index = 0; index < current.Count; ++index)
            {
                var body = current[index];
                _visible.Add(body.Id);
                int seat = -1;
                if (body.Dynamic)
                {
                    foreach (var player in players)
                    { if (player.BodyId == body.Id) { seat = player.Seat; break; } }
                }
                var appearance = (body.Shape, body.Size, seat);
                // A rollback may reuse an allocated ID for a different spawn.
                if (_appearance.TryGetValue(body.Id, out var shown) && shown != appearance)
                { Remove(body.Id, arenaPlayback); }
                bool created = !_objects.TryGetValue(body.Id, out var item);
                if (created)
                {
                    item = Object.Instantiate(body.Shape == ShapeKind.Box ? _box : _sphere, Root.transform, false);
                    item.name = "Body " + body.Id;
                    var size = Vector(body.Size);
                    item.transform.localScale = body.Shape == ShapeKind.Box ? 2 * size : Vector3.one * (2 * size.x);
                    var tint = new MaterialPropertyBlock();
                    Color color = !body.Dynamic ? new Color(.20f, .29f, .36f) :
                        seat >= 0 ? PlayerColor(seat) : new Color(.65f, .68f, .70f);
                    tint.SetColor("_BaseColor", color);
                    item.GetComponent<Renderer>().SetPropertyBlock(tint);
                    _objects.Add(body.Id, item);
                    _appearance.Add(body.Id, appearance);
                }
                while (prior < previous.Count && previous[prior].Id < body.Id) { prior++; }
                var from = !created && prior < previous.Count && previous[prior].Id == body.Id ? previous[prior] : body;
                var position = Vector3.Lerp(Vector(from.Position), Vector(body.Position), fraction);
                var rotation = Quaternion.Slerp(Rotation(from.Rotation), Rotation(body.Rotation), fraction);
                // Draw the tall collision rails as low curbs so the near wall cannot hide the balls.
                if (!body.Dynamic && body.Size.Y > 1f)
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
                item.transform.SetPositionAndRotation(position, rotation);
            }
            _removed.Clear();
            foreach (ulong id in _objects.Keys)
            {
                if (!_visible.Contains(id)) { _removed.Add(id); }
            }
            foreach (ulong id in _removed)
            { Remove(id, arenaPlayback); }
        }

        private void Remove(ulong id, ArenaPlayback arenaPlayback)
        {
            _objects[id].SetActive(false);
            Object.Destroy(_objects[id]);
            _objects.Remove(id);
            _appearance.Remove(id);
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

        internal static Vector3 Vector(NVector value) => new Vector3(value.X, value.Y, value.Z);
        internal static Quaternion Rotation(NRotation value) => new Quaternion(value.X, value.Y, value.Z, value.W);
        public void Dispose()
        {
            Root.SetActive(false);
            Object.Destroy(Root);
        }
    }
}
