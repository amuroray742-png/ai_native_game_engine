using System;
using System.Collections.Generic;
using System.Numerics;

namespace AiNative.Input
{
    internal struct SampleValue
    {
        internal Vector2 Value;
        internal int Presses;
        internal int Releases;
        internal int Cancellations;
        internal PointerSample? Pointer;
        internal GestureSample? Gesture;
    }

    internal sealed class FrameData
    {
        internal readonly Dictionary<InputActionKey, int> Indices;
        internal readonly InputEvent[] Events;
        internal readonly SampleValue[] Values;
        internal long Version;
        internal double Time;
        internal int Count;
        internal int Lost;
        internal int Omitted;

        internal FrameData(Dictionary<InputActionKey, int> indices, int eventCapacity)
        {
            Indices = indices;
            Events = new InputEvent[eventCapacity];
            Values = new SampleValue[indices.Count];
        }

        internal FrameData Copy()
        {
            // 动作索引在首次采样后固定。仅复制本帧的事件。
            var result = new FrameData(Indices, Count) { Version = Version, Time = Time, Count = Count, Lost = Lost, Omitted = Omitted };
            Array.Copy(Events, result.Events, Count);
            Values.CopyTo(result.Values, 0);
            return result;
        }
    }

    /// <summary>当前玩家下次采样或释放前有效。Capture 返回独立的长期只读副本。</summary>
    public readonly struct InputFrame
    {
        private readonly FrameData _data;
        private readonly long _version;

        internal InputFrame(FrameData data)
        {
            _data = data;
            _version = data.Version;
        }

        private FrameData Data => _data != null && _version == _data.Version ? _data
            : throw new InvalidOperationException("Input frame has expired.");

        public double Time => Data.Time;
        public int EventCount => Data.Count;
        public int LostEvents => Data.Lost;
        public int OmittedDenials => Data.Omitted;
        public InputFrame Capture() => new InputFrame(Data.Copy());

        public InputEvent EventAt(int index)
        {
            FrameData data = Data;
            if ((uint)index >= data.Count)
            { throw new ArgumentOutOfRangeException(nameof(index)); }
            return data.Events[index];
        }

        private SampleValue Get(InputActionKey key)
        {
            FrameData data = Data;
            return data.Values[data.Indices[key]];
        }

        public PointerSample? Read(PointerAction key) => Get(key).Pointer;
        public GestureSample? Read(GestureAction key) => Get(key).Gesture;
        public Vector2 Read(VectorAction key) => Get(key).Value;
        public float Read(AxisAction key) => Get(key).Value.X;
        public bool WasPressed(ButtonAction key) => Get(key).Presses > 0;
        public bool IsHeld(ButtonAction key) => Get(key).Value.X != 0;
        public ButtonState Read(ButtonAction key)
        {
            SampleValue value = Get(key);
            return new ButtonState(value.Value.X != 0, value.Presses, value.Releases, value.Cancellations);
        }
    }
}
