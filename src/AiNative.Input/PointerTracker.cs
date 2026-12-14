using System;
using System.Numerics;

namespace AiNative.Input
{
    [Flags]
    public enum GestureKind
    {
        None = 0, Tap = 1, DoubleTap = 2, LongPress = 4, Drag = 8, Swipe = 16,
        Pinch = 32, Rotate = 64, Pan = 128, Custom = 256,
        TwoFinger = Pinch | Rotate | Pan,
        All = Tap | DoubleTap | LongPress | Drag | Swipe | TwoFinger
    }

    public enum ContactPhase { Down, Move, Up, Cancel }

    public readonly struct PointerSample
    {
        public int Id { get; }
        public string Owner { get; }
        public ContactPhase Phase { get; }
        public Vector2 Position { get; }
        public double Time { get; }

        public PointerSample(int id, string owner, ContactPhase phase, Vector2 position, double time)
        {
            Id = id;
            Owner = owner;
            Phase = phase;
            Position = position;
            Time = time;
        }
    }

    public readonly struct GestureSample
    {
        public GestureKind Kind { get; }
        public PointerSample Pointer { get; }
        public int? OtherId { get; }
        public Vector2 Center { get; }
        public Vector2 Delta { get; }
        public float Scale { get; }
        public float Radians { get; }

        public GestureSample(GestureKind kind, PointerSample pointer, Vector2 center, Vector2 delta,
            int? otherId = null, float scale = 1, float radians = 0)
        {
            Kind = kind;
            Pointer = pointer;
            Center = center;
            Delta = delta;
            OtherId = otherId;
            Scale = scale;
            Radians = radians;
        }
    }

    /// <summary>坐标和距离采用同一屏幕单位。按下时捕获，移交会先取消原有识别。</summary>
    public sealed class PointerTracker
    {
        private struct Contact
        {
            internal bool Active, Dragging, Long, Paired;
            internal PointerSample Last;
            internal GestureKind Enabled;
            internal Vector2 Start;
            internal double Began;
            internal int? Partner;
        }

        private readonly Contact[] _contacts;
        private readonly PointerSample?[] _waiting;
        private double _time;
        private readonly float _slop;
        private readonly double _doubleDelay;
        private readonly double _hold;
        public event Action<PointerSample>? Pointer;
        public event Action<GestureSample>? Gesture;
        public bool IsIdle => Count == 0 && !Array.Exists(_waiting, tap => tap.HasValue);
        public int DroppedTaps { get; private set; }
        public int Count { get; private set; }

        public PointerTracker(int capacity = 10, float slop = 12, double doubleDelay = .3, double hold = .5)
        {
            if (capacity < 1 || !(slop > 0) || !(doubleDelay > 0) || !(hold > 0))
            { throw new ArgumentOutOfRangeException(); }
            _contacts = new Contact[capacity];
            _waiting = new PointerSample?[capacity];
            _emitTap = new bool[capacity];
            _slop = slop;
            _doubleDelay = doubleDelay;
            _hold = hold;
        }

        private int Find(int id)
        {
            for (int i = 0; i < _contacts.Length; i++)
            {
                if (_contacts[i].Active && _contacts[i].Last.Id == id)
                { return i; }
            }
            return -1;
        }

        public string? Owner(int id)
        {
            int index = Find(id);
            return index < 0 ? null : _contacts[index].Last.Owner;
        }

        public bool Down(int id, string owner, Vector2 point, double time, GestureKind enabled = GestureKind.All)
        {
            if (string.IsNullOrWhiteSpace(owner))
            { throw new ArgumentException(nameof(owner)); }
            Advance(time);
            if (Count == _contacts.Length || Find(id) >= 0)
            { return false; }
            int slot = 0;
            while (_contacts[slot].Active)
            { slot++; }
            ref Contact item = ref _contacts[slot];
            item = new Contact
            {
                Active = true,
                Enabled = enabled,
                Began = time,
                Start = point,
                Last = new PointerSample(id, owner, ContactPhase.Down, point, time)
            };
            Count++;
            foreach (ref Contact other in _contacts.AsSpan())
            {
                if (other.Active && !other.Paired && !other.Long && other.Last.Id != id && other.Last.Owner == owner &&
                    (item.Enabled & other.Enabled & GestureKind.TwoFinger) != 0)
                {
                    other.Paired = item.Paired = true;
                    item.Partner = other.Last.Id;
                    other.Partner = id;
                    break;
                }
            }
            Pointer?.Invoke(item.Last);
            return true;
        }

        public bool Move(int id, Vector2 point, double time) => Update(id, point, ContactPhase.Move, time);
        public bool Up(int id, Vector2 point, double time) => Update(id, point, ContactPhase.Up, time);

        public bool Transfer(int id, string owner, double time, GestureKind enabled = GestureKind.All)
        {
            int index = Find(id);
            if (index < 0)
            { return false; }
            Vector2 point = _contacts[index].Last.Position;
            Cancel(id, time);
            return Down(id, owner, point, time, enabled);
        }

        public void Cancel(int id, double time)
        {
            Clock(time);
            int index = Find(id);
            if (index >= 0)
            { Update(id, _contacts[index].Last.Position, ContactPhase.Cancel, time); }
        }

        public void CancelAll(double time, string? owner = null)
        {
            Clock(time);
            for (int i = 0; i < _contacts.Length; i++)
            {
                if (owner == null || _waiting[i]?.Owner == owner)
                { _waiting[i] = null; }
                Contact item = _contacts[i];
                if (item.Active && (owner == null || item.Last.Owner == owner))
                { Cancel(item.Last.Id, time); }
            }
        }

        private void Clock(double time)
        {
            if (time < _time || !double.IsFinite(time))
            { throw new ArgumentOutOfRangeException(nameof(time)); }
            _time = time;
        }

        public void Advance(double time)
        {
            Clock(time);
            for (int i = 0; i < _contacts.Length; i++)
            {
                if (_waiting[i] is PointerSample tap && time - tap.Time >= _doubleDelay)
                {
                    _waiting[i] = null;
                    if (_emitTap[i])
                    { Emit(GestureKind.Tap, tap, Vector2.Zero); }
                }
                ref Contact item = ref _contacts[i];
                if (item.Active && !item.Dragging && !item.Paired && !item.Long &&
                    (item.Enabled & GestureKind.LongPress) != 0 && time - item.Began >= _hold)
                {
                    item.Long = true;
                    var held = new PointerSample(item.Last.Id, item.Last.Owner, ContactPhase.Move, item.Last.Position, time);
                    Emit(GestureKind.LongPress, held, Vector2.Zero);
                }
            }
        }

        private bool Update(int id, Vector2 point, ContactPhase phase, double time)
        {
            if (phase != ContactPhase.Cancel)
            { Advance(time); }
            int index = Find(id);
            if (index < 0)
            { return false; }
            ref Contact item = ref _contacts[index];
            Vector2 previous = item.Last.Position;
            item.Last = new PointerSample(id, item.Last.Owner, phase, point, time);
            Pointer?.Invoke(item.Last);
            if (phase != ContactPhase.Cancel)
            {
                if (item.Partner is int partner)
                { Pair(item, _contacts[Find(partner)], previous); }
                else if (!item.Paired && !item.Long)
                { Single(ref item, previous); }
            }
            if (phase != ContactPhase.Move)
            {
                if (item.Partner is int other)
                { _contacts[Find(other)].Partner = null; }
                item = default;
                Count--;
            }
            return true;
        }

        private void Single(ref Contact item, Vector2 previous)
        {
            PointerSample p = item.Last;
            Vector2 total = p.Position - item.Start;
            item.Dragging |= total.LengthSquared() >= _slop * _slop;
            if (item.Dragging)
            {
                if (p.Phase == ContactPhase.Up && p.Time - item.Began <= _hold &&
                    total.Length() >= 3 * _slop && (item.Enabled & GestureKind.Swipe) != 0)
                { Emit(GestureKind.Swipe, p, total); }
                else if ((item.Enabled & GestureKind.Drag) != 0)
                { Emit(GestureKind.Drag, p, p.Position - previous); }
                return;
            }
            if (p.Phase != ContactPhase.Up)
            { return; }
            bool tap = (item.Enabled & GestureKind.Tap) != 0;
            if ((item.Enabled & GestureKind.DoubleTap) == 0)
            {
                if (tap)
                { Emit(GestureKind.Tap, p, Vector2.Zero); }
                return;
            }
            int free = -1;
            for (int i = 0; i < _waiting.Length; i++)
            {
                if (!(_waiting[i] is PointerSample last))
                { free = i; }
                else if (last.Owner == p.Owner && Vector2.Distance(last.Position, p.Position) < _slop)
                {
                    _waiting[i] = null;
                    Emit(GestureKind.DoubleTap, p, Vector2.Zero);
                    return;
                }
            }
            if (free < 0)
            {
                free = 0;
                for (int i = 1; i < _waiting.Length; i++)
                {
                    if (_waiting[i].GetValueOrDefault().Time < _waiting[free].GetValueOrDefault().Time)
                    { free = i; }
                }
                DroppedTaps++;
            }
            _waiting[free] = p;
            _emitTap[free] = tap;
        }

        private readonly bool[] _emitTap;

        private void Pair(Contact item, Contact partner, Vector2 previous)
        {
            PointerSample p = item.Last;
            Vector2 origin = partner.Last.Position;
            Vector2 a = previous - origin;
            Vector2 b = p.Position - origin;
            Vector2 center = (p.Position + origin) * .5f;
            Vector2 delta = (p.Position - previous) * .5f;
            GestureKind enabled = item.Enabled & partner.Enabled;
            if (delta == Vector2.Zero)
            { return; }
            float length = a.Length();
            if ((enabled & GestureKind.Pinch) != 0 && length > .001f)
            { Gesture?.Invoke(new GestureSample(GestureKind.Pinch, p, center, delta, partner.Last.Id, b.Length() / length)); }
            if ((enabled & GestureKind.Rotate) != 0 && length > .001f && b.LengthSquared() > .000001f)
            {
                float angle = (float)Math.Atan2(a.X * b.Y - a.Y * b.X, Vector2.Dot(a, b));
                Gesture?.Invoke(new GestureSample(GestureKind.Rotate, p, center, delta, partner.Last.Id, radians: angle));
            }
            if ((enabled & GestureKind.Pan) != 0)
            { Gesture?.Invoke(new GestureSample(GestureKind.Pan, p, center, delta, partner.Last.Id)); }
        }

        private void Emit(GestureKind kind, PointerSample point, Vector2 delta) =>
            Gesture?.Invoke(new GestureSample(kind, point, point.Position, delta));

        public void EmitCustom(GestureSample sample)
        {
            if (sample.Kind != GestureKind.Custom || Owner(sample.Pointer.Id) != sample.Pointer.Owner)
            { throw new ArgumentException("Custom gesture requires a captured pointer."); }
            Gesture?.Invoke(sample);
        }
    }
}
