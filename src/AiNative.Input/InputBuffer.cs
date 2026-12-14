using System;
using System.Collections.Generic;
using System.Numerics;

namespace AiNative.Input
{
    public readonly struct Press
    {
        public long Sequence { get; }
        public double Time { get; }
        public long Step { get; }
        public string BindingId { get; }

        internal Press(long sequence, double time, long step, string bindingId)
        {
            Sequence = sequence;
            Time = time;
            Step = step;
            BindingId = bindingId;
        }
    }

    internal sealed class PressQueue
    {
        private readonly PressPolicy _policy;
        private readonly Press[] _items;
        internal int Count { get; private set; }
        internal int Expired { get; private set; }

        internal PressQueue(PressPolicy policy)
        {
            _policy = policy;
            _items = new Press[policy.Capacity];
        }

        internal PressResult Enqueue(Press press)
        {
            bool full = Count == _items.Length;
            if (full)
            {
                if (_policy.WhenFull == FullBuffer.KeepOldest)
                { return PressResult.DroppedNewest; }
                Take(out _);
            }
            _items[Count++] = press;
            return full ? PressResult.ReplacedOldest : PressResult.Queued;
        }

        internal void Expire(double now, long step)
        {
            while (Count != 0)
            {
                Press first = _items[0];
                bool expired = _policy.Mode switch
                {
                    BufferMode.Seconds => now >= first.Time + _policy.Duration,
                    BufferMode.Steps => step - first.Step >= _policy.Duration,
                    _ => step > first.Step
                };
                if (!expired)
                { break; }
                Take(out _);
                Expired++;
            }
        }

        internal bool Take(out Press press)
        {
            if (Count == 0)
            {
                press = default;
                return false;
            }
            press = _items[0];
            Count--;
            Array.Copy(_items, 1, _items, 0, Count);
            return true;
        }

        internal void Cancel(string binding)
        {
            int kept = 0;
            for (int i = 0; i < Count; i++)
            {
                if (_items[i].BindingId != binding)
                { _items[kept++] = _items[i]; }
            }
            Count = kept;
        }
    }

    /// <summary>采样与模拟步分离。每个实际完成的逻辑步由宿主调用一次 EndStep。</summary>
    public sealed class InputBuffer
    {
        private readonly Dictionary<InputActionKey, ActionState> _actions;
        internal InputHistory? History { get; set; }
        internal long Step { get; private set; }
        internal InputBuffer(Dictionary<InputActionKey, ActionState> actions) => _actions = actions;

        public bool TryConsume(ButtonAction key) => TryConsume(key, out _);
        public bool TryConsume(ButtonAction key, out Press press)
        {
            bool taken = _actions[key].Presses!.Take(out press);
            History?.Add(new InputRecord
            {
                Stage = InputStage.Consume,
                Action = key.Id,
                Flag = taken,
                Sequence = press.Sequence,
                Binding = press.BindingId,
                Tick = Step
            });
            return taken;
        }
        public int Pending(ButtonAction key) => _actions[key].Presses!.Count;
        public int Expired(ButtonAction key) => _actions[key].Presses!.Expired;

        public Vector2 ConsumeDelta(VectorAction key) => TakeDelta(_actions[key]);
        public float ConsumeDelta(AxisAction key) => TakeDelta(_actions[key]).X;

        private static Vector2 TakeDelta(ActionState action)
        {
            if (action.Merge != MergeMode.Delta)
            { throw new InvalidOperationException("Expected a delta action."); }
            Vector2 value = Vector2.Zero;
            foreach (InputBinding binding in action.Bindings)
            {
                value += binding.PendingDelta;
                binding.PendingDelta = Vector2.Zero;
            }
            return value;
        }

        internal void Expire(double time)
        {
            foreach (ActionState action in _actions.Values)
            { action.Presses?.Expire(time, Step); }
        }

        public void EndStep() => EndSteps(1);

        // 多步快照只需检查一次过期，不按远端步差循环。
        public void EndSteps(long count)
        {
            if (count < 1)
            { throw new ArgumentOutOfRangeException(nameof(count)); }
            Step = checked(Step + count);
            History?.Add(new InputRecord { Stage = InputStage.Steps, Tick = count });
            Expire(double.NegativeInfinity);
        }
    }
}
