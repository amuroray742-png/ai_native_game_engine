using System;

namespace AiNative.Input
{
    public enum ResumeMode { WaitForNeutral, OnNextValue }
    public enum MergeMode { Strongest, Priority, Delta }
    public enum BufferMode { UntilStep, Seconds, Steps }
    public enum FullBuffer { KeepLatest, KeepOldest }
    public enum InputSource { Human, Assistant, Replay, Test, Observer }
    public enum ControlMode { Human, Assist, Exclusive }

    public abstract class InputActionKey
    {
        public string Id { get; }

        internal InputActionKey(string id)
        {
            if (string.IsNullOrWhiteSpace(id))
            { throw new ArgumentException(nameof(id)); }
            Id = id;
        }
    }

    public sealed class ButtonAction : InputActionKey
    {
        public ButtonAction(string id) : base(id) { }
    }

    public sealed class AxisAction : InputActionKey
    {
        public AxisAction(string id) : base(id) { }
    }

    public sealed class VectorAction : InputActionKey
    {
        public VectorAction(string id) : base(id) { }
    }

    /// <summary>Seconds 使用输入时间。Steps 的起点是首次向游戏交付的当前步。</summary>
    public sealed class PressPolicy
    {
        public BufferMode Mode { get; }
        public double Duration { get; }
        public int Capacity { get; }
        public FullBuffer WhenFull { get; }

        public PressPolicy(BufferMode mode = BufferMode.UntilStep, double duration = 0,
            int capacity = 8, FullBuffer whenFull = FullBuffer.KeepLatest)
        {
            if (capacity < 1)
            { throw new ArgumentOutOfRangeException(nameof(capacity)); }
            if (mode < BufferMode.UntilStep || mode > BufferMode.Steps || whenFull < FullBuffer.KeepLatest ||
                whenFull > FullBuffer.KeepOldest || !double.IsFinite(duration) ||
                (mode == BufferMode.UntilStep ? duration != 0 : duration <= 0) ||
                (mode == BufferMode.Steps && duration != Math.Floor(duration)))
            {
                throw new ArgumentException("Invalid press policy.");
            }
            Mode = mode;
            Duration = duration;
            Capacity = capacity;
            WhenFull = whenFull;
        }
    }
}
