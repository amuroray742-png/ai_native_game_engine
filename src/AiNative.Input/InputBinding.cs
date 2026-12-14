using System;
using System.Collections.Generic;
using System.Numerics;

namespace AiNative.Input
{
    internal sealed class ActionState
    {
        internal readonly int Index;
        internal readonly string Context;
        internal readonly MergeMode Merge;
        internal readonly ResumeMode Resume;
        internal readonly List<InputBinding> Bindings = new List<InputBinding>();
        internal readonly PressQueue? Presses;
        internal Vector2 Value;
        internal InputSource Owner = InputSource.Human;
        internal ControlMode Mode;
        internal string? Blocker;

        internal ActionState(int index, string context, MergeMode merge, PressPolicy? presses, ResumeMode resume)
        {
            Index = index;
            Context = context;
            Merge = merge;
            Resume = resume;
            if (presses != null)
            { Presses = new PressQueue(presses); }
        }

        internal string? Denial(InputSource source)
        {
            if (Blocker != null)
            { return Blocker; }
            if (source == Owner || (Mode == ControlMode.Assist && source == InputSource.Human))
            { return null; }
            return "Control";
        }

        internal Vector2 Combined()
        {
            InputBinding? best = null;
            foreach (InputBinding binding in Bindings)
            {
                if (binding.Value == Vector2.Zero)
                { continue; }
                if (best == null || (Merge == MergeMode.Priority
                    ? binding.Priority > best.Priority
                    : binding.Value.LengthSquared() > best.Value.LengthSquared()))
                {
                    best = binding;
                }
            }
            return best?.Value ?? Vector2.Zero;
        }
    }

    public sealed class InputBinding
    {
        private readonly PlayerInputState _player;
        internal readonly ActionState State;
        public InputActionKey Action { get; }
        public string Id { get; }
        public InputSource Source { get; }
        public int Priority { get; }
        public ResumeMode Resume => State.Resume;
        internal Vector2 Value;
        internal Vector2 PendingDelta;
        internal bool Active, Queued;
        internal bool AwaitNeutral;
        internal int CancelAt;
        internal double CancelTime;
        internal string? CancelReason;
        internal bool Overflow;

        internal InputBinding(PlayerInputState player, ActionState state, InputActionKey action, string id,
            InputSource source, int priority)
        {
            _player = player;
            State = state;
            Action = action;
            Id = id;
            Source = source;
            Priority = priority;
        }

        public bool Set(PointerSample point, double time)
        {
            if (!(Action is PointerAction))
            { throw new InvalidOperationException("Expected a pointer binding."); }
            return _player.Queue(this, point.Position, time, pointer: point);
        }

        public bool Set(GestureSample gesture, double time)
        {
            if (!(Action is GestureAction))
            { throw new InvalidOperationException("Expected a gesture binding."); }
            return _player.Queue(this, gesture.Center, time, gesture: gesture);
        }

        public bool Set(bool held, double time)
        {
            if (!(Action is ButtonAction))
            { throw new InvalidOperationException("Expected a button binding."); }
            return _player.Queue(this, held ? Vector2.UnitX : Vector2.Zero, time);
        }

        public bool Set(float value, double time)
        {
            if (!(Action is AxisAction))
            { throw new InvalidOperationException("Expected an axis binding."); }
            return _player.Queue(this, new Vector2(value, 0), time);
        }

        /// <summary>每帧轮询的摇杆只上报变化。仍需送达中断后的回中值，同一帧中的多次改变不得省略。</summary>
        public bool Poll(Vector2 value, double time)
        {
            _player.MoveClock(time);
            if (Action is VectorAction && State.Merge != MergeMode.Delta && !Queued && CancelReason == null &&
                !AwaitNeutral && Active == (value != Vector2.Zero) && Value == value && State.Denial(Source) == null)
            { return true; }
            return Set(value, time);
        }

        public bool Set(Vector2 value, double time)
        {
            if (!(Action is VectorAction))
            { throw new InvalidOperationException("Expected a vector binding."); }
            return _player.Queue(this, value, time);
        }

        /// <summary>断开或重绑时撤销此来源，保留其他来源和已提交命令。</summary>
        public void Cancel(string reason, bool requireNeutral = true) => _player.Cancel(this, reason, requireNeutral);
    }
}
