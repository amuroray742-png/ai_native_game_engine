using System;

namespace AiNative.Input
{
    public enum InputStage
    {
        Device, Hit, Gesture, Mapped, Cancel, Blocker, Control, Sample, Action, Consume,
        Steps, Command, Settled, Request, Overflow, Redacted, Decision, Origin, InitialValue
    }

    // 仅保存可移植的值和稳定标识。禁止在详情中放入表单内容或任意请求正文。
    [Serializable]
    public struct InputRecord
    {
        public InputStage Stage;
        public double Time;
        public long Frame, Sequence, Session, Request, Tick;
        public string? Action, Binding, Detail;
        public InputSource Source;
        public InputChange Change;
        public PressResult Buffer;
        public float X, Y, DeltaX, DeltaY, Scale, Radians;
        public int Contact, Other;
        public ContactPhase Phase;
        public GestureKind Gesture;
        public bool Flag;
    }

    [Serializable]
    public sealed class InputRecording
    {
        public int Version = 1;
        public string Configuration = "";
        public string Layout = "";
        public string Start = "";
        public string? Replay;
        public int Width, Height;
        public bool Truncated;
        public InputRecord[] Records = Array.Empty<InputRecord>();
    }

    /// <summary>每个玩家独立。常态只写预分配的数组，显式导出时复制。</summary>
    public sealed class InputHistory
    {
        private readonly InputRecord[] _items;
        private int _first;
        private double _now;
        private readonly double _seconds;
        public long Session { get; set; }
        public long Request { get; set; }
        public long Frame { get; private set; }
        public int Count { get; private set; }
        public int Capacity => _items.Length;
        public long Dropped { get; private set; }
        public long Overflows { get; private set; }
        public bool Incomplete { get; private set; }
        public double Now => _now;
        public InputRecord this[int index] => index >= 0 && index < Count ?
            _items[(_first + index) % Capacity] : throw new ArgumentOutOfRangeException(nameof(index));

        public InputHistory(int capacity = 32768, double seconds = 30)
        {
            if (capacity <= 0 || !double.IsFinite(seconds) || seconds <= 0)
            { throw new ArgumentOutOfRangeException(); }
            _items = new InputRecord[capacity];
            _seconds = seconds;
        }

        private void Drop()
        {
            _items[_first] = default;
            _first = (_first + 1) % Capacity;
            Count--;
            Dropped++;
        }

        public void Add(InputRecord item)
        {
            if (!double.IsFinite(item.Time) || item.Time < 0)
            { throw new ArgumentOutOfRangeException(nameof(item)); }
            _now = Math.Max(_now, item.Time);
            if (item.Stage == InputStage.Overflow)
            { Overflows++; }
            if (item.Stage == InputStage.Redacted || item.Stage == InputStage.Overflow)
            { Incomplete = true; }
            if (item.Time == 0)
            { item.Time = _now; }
            item.Frame = Frame;
            if (item.Stage != InputStage.Settled)
            {
                if (item.Request == 0)
                { item.Request = Request; }
                if (item.Session == 0)
                { item.Session = Session; }
            }
            while (Count != 0 && (Count == Capacity || _items[_first].Time < _now - _seconds))
            { Drop(); }
            _items[(_first + Count++) % Capacity] = item;
        }

        internal void Sample(InputFrame frame)
        {
            Add(new InputRecord { Stage = InputStage.Sample, Time = frame.Time, Contact = frame.EventCount });
            if (frame.LostEvents != 0 || frame.OmittedDenials != 0)
            { Add(new InputRecord { Stage = InputStage.Overflow, Contact = frame.LostEvents, Other = frame.OmittedDenials }); }
            for (int i = 0; i < frame.EventCount; i++)
            {
                InputEvent e = frame.EventAt(i);
                Add(new InputRecord
                {
                    Stage = InputStage.Action,
                    Sequence = e.Sequence,
                    Binding = e.BindingId,
                    Source = e.Source,
                    Action = e.ActionId,
                    Change = e.Change,
                    Buffer = e.BufferResult,
                    Detail = e.Reason,
                    X = e.Value.X,
                    Y = e.Value.Y,
                    DeltaX = e.Input.X,
                    DeltaY = e.Input.Y
                });
            }
            Frame++;
        }

        public void Import(InputHistory source)
        {
            if (Count != 0 || source == this)
            { throw new InvalidOperationException("Import requires a new history."); }
            Dropped = source.Dropped;
            Incomplete = source.Incomplete;
            for (int i = 0; i < source.Count; i++)
            {
                InputRecord item = source[i];
                Frame = item.Frame;
                Add(item);
            }
            Frame = source.Frame;
            Session = source.Session;
            Request = source.Request;
        }

        public InputRecord[] Copy(long request = 0, long session = 0)
        {
            int matches = Count;
            if (request != 0 || session != 0)
            {
                matches = 0;
                for (int i = 0; i < Count; i++)
                {
                    InputRecord item = this[i];
                    if ((request == 0 || item.Request == request) && (session == 0 || item.Session == session))
                    { matches++; }
                }
            }
            var result = new InputRecord[matches];
            int count = 0;
            for (int i = 0; i < Count; i++)
            {
                InputRecord item = this[i];
                if ((request == 0 || item.Request == request) && (session == 0 || item.Session == session))
                { result[count++] = item; }
            }
            return result;
        }
    }
}
