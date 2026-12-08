using System;
using System.Collections.Generic;
using System.Linq;
using AiNative.Core;
using AiNative.Physics;
using AiNative.PhysicsSandbox.Multiplayer.Protocol;
using AiNative.PhysicsSandbox.Multiplayer.Protocol.Wire;

namespace AiNative.PhysicsSandbox.Server;

// The audience sees revised poses for the moving contact island. Static scenery must never
// connect independent objects into an island merely because they rest on the same floor.
internal sealed class SandboxObserverHistory(int rewindSteps, int checkpointInterval)
{
    internal readonly record struct Push(int Seat, ulong Body, long Applied, long Settled);
    private sealed class Frame(long tick, IReadOnlyList<ObservedBody> bodies)
    {
        public readonly long Tick = tick;
        public readonly Dictionary<ulong, ObservedBody> Bodies = bodies.Where(b => b.Dynamic).ToDictionary(b => b.Id);
        public readonly HashSet<(ulong, ulong)> Contacts = [];
        public readonly Dictionary<(ulong Body, int Seat), Push> Marks = [];
    }

    private readonly List<Frame> _frames = [];
    // Replay needs the contacts and marks at the checkpoint preceding the earliest allowed push.
    private readonly int _historyLength = Math.Max(SandboxWire.TrailSteps + 1, rewindSteps + checkpointInterval + 1);
    private readonly int _markLifetime = Math.Max(SandboxWire.TrailSteps, rewindSteps) * 6;

    public void Reset(bool sameWorld)
    {
        if (sameWorld && _frames.Count > 0)
        {
            _frames.RemoveRange(0, _frames.Count - 1);
            _frames[0].Marks.Clear();
        }
        else
        { _frames.Clear(); }
    }

    public SandboxObserverHistory CopyThrough(long tick)
    {
        var copy = new SandboxObserverHistory(rewindSteps, checkpointInterval);
        copy._frames.AddRange(_frames.Where(frame => frame.Tick <= tick));
        return copy;
    }

    public void Seed(long tick, IReadOnlyList<ObservedBody> bodies)
    {
        if (_frames.Count == 0)
        { _frames.Add(new Frame(tick, bodies)); }
    }

    public bool NeedsSeed => _frames.Count == 0;

    public void Record(TickResult<IReadOnlyList<ObservedBody>> step, IReadOnlyList<Push> pushes)
    {
        var current = new Frame(step.Tick, step.Observation.State);
        bool displayTrails = step.Observation.State.Count <= SandboxWire.PredictionBodyLimit;
        if (_frames.Count > 0)
        {
            var previous = _frames[^1];
            foreach (var pair in previous.Contacts)
            {
                if (current.Bodies.ContainsKey(pair.Item1) && current.Bodies.ContainsKey(pair.Item2))
                { current.Contacts.Add(pair); }
            }
            foreach (var (key, push) in previous.Marks)
            {
                if (displayTrails && step.Tick - push.Settled <= _markLifetime && current.Bodies.ContainsKey(key.Body))
                { current.Marks.Add(key, push); }
            }
        }
        foreach (var item in step.Events)
        {
            if (item is not ContactChanged change)
            { continue; }
            var c = change.Contact;
            if (!current.Bodies.ContainsKey(c.First) || !current.Bodies.ContainsKey(c.Second))
            { continue; }
            if (c.Started)
            { current.Contacts.Add((c.First, c.Second)); }
            else
            { current.Contacts.Remove((c.First, c.Second)); }
        }
        foreach (var push in pushes)
        {
            if (displayTrails && current.Bodies.ContainsKey(push.Body))
            { Mark(current, push.Body, push); }
        }
        if (current.Marks.Count != 0 && current.Contacts.Count != 0)
        { SpreadThroughContacts(current); }
        _frames.Add(current);
        if (_frames.Count > _historyLength)
        { _frames.RemoveAt(0); }
    }

    private static void Mark(Frame frame, ulong body, Push push)
    {
        var key = (body, push.Seat);
        if (!frame.Marks.TryGetValue(key, out var older) || older.Settled < push.Settled)
        { frame.Marks[key] = push; }
    }

    private static void SpreadThroughContacts(Frame frame)
    {
        var neighbors = new Dictionary<ulong, List<ulong>>();
        void Link(ulong first, ulong second)
        {
            if (!neighbors.TryGetValue(first, out var connected))
            { neighbors[first] = connected = []; }
            connected.Add(second);
        }
        foreach (var (first, second) in frame.Contacts)
        { Link(first, second); Link(second, first); }
        var visited = new HashSet<ulong>();
        foreach (ulong root in neighbors.Keys)
        {
            if (!visited.Add(root))
            { continue; }
            var island = new List<ulong> { root };
            var latest = new Push[2];
            for (int i = 0; i < island.Count; ++i)
            {
                ulong body = island[i];
                for (int seat = 0; seat < 2; ++seat)
                {
                    if (frame.Marks.TryGetValue((body, seat), out var push) && push.Settled > latest[seat].Settled)
                    { latest[seat] = push; }
                }
                foreach (ulong next in neighbors[body])
                { if (visited.Add(next)) { island.Add(next); } }
            }
            foreach (ulong body in island)
            {
                foreach (var push in latest)
                { if (push.Settled != 0) { Mark(frame, body, push); } }
            }
        }
    }

    public void Write(World world)
    {
        if (_frames.Count == 0 || world.PredictionMotion.Count == 0)
        { return; }
        var current = _frames[^1];
        if (current.Marks.Count == 0)
        { return; }
        int start = Math.Max(0, _frames.Count - (SandboxWire.TrailSteps + 1));
        world.TrailFirstTick = _frames[start].Tick;
        foreach (ulong id in world.Ids)
        {
            current.Marks.TryGetValue((id, 0), out var a);
            current.Marks.TryGetValue((id, 1), out var b);
            if (a.Settled == 0 && b.Settled == 0)
            { continue; }
            var trail = new BodyTrail
            {
                Id = id,
                PushedA = a.Applied,
                SettledA = a.Settled,
                PushedB = b.Applied,
                SettledB = b.Settled
            };
            int first = start;
            while (!_frames[first].Bodies.ContainsKey(id))
            { first++; }
            for (int i = start; i < _frames.Count; ++i)
            {
                var body = _frames[Math.Max(i, first)].Bodies[id];
                var p = body.Position;
                var q = body.Rotation;
                trail.Poses.Add(p.X);
                trail.Poses.Add(p.Y);
                trail.Poses.Add(p.Z);
                trail.Poses.Add(q.X);
                trail.Poses.Add(q.Y);
                trail.Poses.Add(q.Z);
                trail.Poses.Add(q.W);
            }
            world.Trails.Add(trail);
        }
    }
}
