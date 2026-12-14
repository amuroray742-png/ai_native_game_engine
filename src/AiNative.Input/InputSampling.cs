using System.Numerics;

namespace AiNative.Input
{
    internal static class InputSampling
    {
        internal static void Cancel(FrameData frame, InputBinding binding, double time, ref long sequence)
        {
            ActionState action = binding.State;
            if (binding.Value != Vector2.Zero || binding.Overflow)
            {
                binding.Value = Vector2.Zero;
                Vector2 before = action.Value;
                // 本批失效的增量已在入队处标记。保留其他来源本帧已累加的值。
                if (action.Merge != MergeMode.Delta)
                { action.Value = action.Combined(); }
                ref SampleValue sample = ref frame.Values[action.Index];
                sample.Value = action.Value;
                if (before != Vector2.Zero && action.Value == Vector2.Zero)
                { sample.Cancellations++; }
                InputChange change = binding.Overflow ? InputChange.Overflow : InputChange.Canceled;
                frame.Events[frame.Count++] = new InputEvent(++sequence, time, binding, Vector2.Zero,
                    action.Value, change, binding.CancelReason);
            }
            binding.CancelReason = null;
            binding.Overflow = false;
        }

        internal static void Apply(FrameData frame, InputBinding binding, Vector2 value, double time,
            string? denial, long sequence, long step)
        {
            ActionState action = binding.State;
            if (denial != null)
            {
                frame.Events[frame.Count++] = new InputEvent(sequence, time, binding, value, action.Value,
                    InputChange.Blocked, denial);
                return;
            }

            Vector2 before = action.Value;
            if (action.Merge == MergeMode.Delta)
            {
                binding.PendingDelta += value;
                action.Value += value;
            }
            else
            {
                binding.Value = value;
                action.Value = action.Combined();
            }
            ref SampleValue sample = ref frame.Values[action.Index];
            sample.Value = action.Value;
            InputChange change = before == action.Value ? InputChange.Unchanged : InputChange.Changed;
            PressResult result = PressResult.None;
            if (action.Presses != null && before != action.Value)
            {
                if (action.Value == Vector2.Zero)
                {
                    change = InputChange.Released;
                    sample.Releases++;
                }
                else
                {
                    change = InputChange.Pressed;
                    sample.Presses++;
                    action.Presses.Expire(time, step);
                    result = action.Presses.Enqueue(new Press(sequence, time, step, binding.Id));
                }
            }
            frame.Events[frame.Count++] = new InputEvent(sequence, time, binding, value, action.Value, change, null, result);
        }
    }
}
