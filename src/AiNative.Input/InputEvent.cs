using System.Numerics;

namespace AiNative.Input
{
    public enum InputChange { Pressed, Released, Changed, Unchanged, Blocked, Canceled, Overflow }
    public enum PressResult { None, Queued, ReplacedOldest, DroppedNewest }

    /// <summary>Sequence 在玩家实例内唯一。Input 是该来源值，Value 是处理后的动作值。</summary>
    public readonly struct InputEvent
    {
        public long Sequence { get; }
        public double Time { get; }
        public string ActionId { get; }
        public string BindingId { get; }
        public InputSource Source { get; }
        public Vector2 Input { get; }
        public Vector2 Value { get; }
        public InputChange Change { get; }
        public string? Reason { get; }
        public PressResult BufferResult { get; }

        public PointerSample? Pointer { get; }
        public GestureSample? Gesture { get; }

        internal InputEvent WithDetails(PointerSample? pointer, GestureSample? gesture) =>
            new InputEvent(this, pointer, gesture);

        private InputEvent(InputEvent original, PointerSample? pointer, GestureSample? gesture)
        {
            this = original;
            Pointer = pointer;
            Gesture = gesture;
        }

        internal InputEvent(long sequence, double time, InputBinding binding, Vector2 input, Vector2 value,
            InputChange change, string? reason = null, PressResult bufferResult = PressResult.None)
        {
            Pointer = null;
            Gesture = null;
            Sequence = sequence;
            Time = time;
            ActionId = binding.Action.Id;
            BindingId = binding.Id;
            Source = binding.Source;
            Input = input;
            Value = value;
            Change = change;
            Reason = reason;
            BufferResult = bufferResult;
        }
    }

    public readonly struct ButtonState
    {
        public bool Held { get; }
        public int Presses { get; }
        public int Releases { get; }
        public int Cancellations { get; }

        internal ButtonState(bool held, int presses, int releases, int cancellations)
        {
            Held = held;
            Presses = presses;
            Releases = releases;
            Cancellations = cancellations;
        }
    }
}
