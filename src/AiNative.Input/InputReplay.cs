using System;
using System.Collections.Generic;
using System.Numerics;

namespace AiNative.Input
{
    [Serializable]
    public sealed class InputComparison
    {
        public string Layer = "";
        public int Index = -1;
        public string Reason = "";
        public bool Experiment;
        public InputRecord Expected, Actual;
        public bool Matched => Reason.Length == 0;
    }

    public static class InputReplay
    {
        public static InputComparison CheckStart(InputRecording tape, string configuration, string layer,
            string layout = "", int width = 0, int height = 0, bool experiment = false)
        {
            var result = new InputComparison { Layer = layer, Experiment = experiment };
            if (tape.Version != 1 || tape.Records == null || tape.Records.Length == 0)
            { result.Reason = "InvalidRecording"; }
            else if (tape.Truncated || tape.Start != "Neutral")
            { result.Reason = "MissingStart"; }
            else if (string.IsNullOrEmpty(configuration) || (configuration != tape.Configuration && !experiment))
            { result.Reason = "Configuration"; }
            else if (layer == "L3" && (tape.Layout != layout || tape.Width != width || tape.Height != height))
            { result.Reason = "DeviceLayout"; }
            else
            {
                bool hasSample = false, hasDevice = false;
                for (int i = 0; i < tape.Records.Length; i++)
                {
                    InputStage stage = tape.Records[i].Stage;
                    if (stage == InputStage.Overflow || stage == InputStage.Redacted)
                    { result.Index = i; result.Reason = "Incomplete"; return result; }
                    hasSample |= stage == InputStage.Sample;
                    hasDevice |= stage == InputStage.Device;
                }
                if (!hasSample)
                { result.Reason = "NoSamples"; }
                else if (layer == "L3" && !hasDevice)
                { result.Reason = "NoDevices"; }
            }
            return result;
        }

        // 从空白但已装配相同绑定的玩家开始。将每次权限变化和消费请求在原采样边界重做。
        public static InputComparison Actions(InputRecording tape, PlayerInputState fresh, string configuration,
            Func<InputFrame, bool, InputRecord>? translate = null)
        {
            InputComparison result = CheckStart(tape, configuration, "L2");
            if (!result.Matched)
            { return result; }
            var contexts = new Dictionary<string, InputContext>();
            InputFrame frame = default;
            int cursor = 0, count = 0;
            bool mapped = false, pending = false, decision = false;
            var consumed = new HashSet<string>();
            for (int i = 0; i < tape.Records.Length; i++)
            {
                InputRecord e = tape.Records[i];
                result.Index = i;
                result.Expected = e;
                if (pending && e.Stage != InputStage.Command)
                { result.Reason = "MissingCommand"; return result; }
                try
                {
                    switch (e.Stage)
                    {
                        case InputStage.Mapped:
                            mapped = true;
                            InputBinding binding = fresh.Binding(e.Binding!);
                            if (binding.Action.Id != e.Action || binding.Source != e.Source)
                            { result.Reason = "Binding"; break; }
                            var vector = new Vector2(e.X, e.Y);
                            var point = new PointerSample(e.Contact, e.Detail ?? "", e.Phase, vector, e.Time);
                            GestureSample? gesture = binding.Action is GestureAction ?
                                new GestureSample(e.Gesture, point, vector, new Vector2(e.DeltaX, e.DeltaY),
                                    e.Flag ? e.Other : null, e.Scale, e.Radians) : null;
                            fresh.Queue(binding, vector, e.Time, binding.Action is PointerAction ? point : null, gesture);
                            break;
                        case InputStage.Blocker:
                            InputActionKey key = fresh.Key(e.Action!);
                            if (contexts.TryGetValue(key.Id, out InputContext? old))
                            { old.Dispose(); }
                            if (!string.IsNullOrEmpty(e.Detail))
                            { contexts[key.Id] = fresh.SetContext(e.Detail!, fresh.Context(key), 0, false, key); }
                            break;
                        case InputStage.Cancel:
                            fresh.Binding(e.Binding!).Cancel(e.Detail!, e.Flag);
                            break;
                        case InputStage.Control:
                            fresh.SetControl(e.Source, (ControlMode)e.Contact, string.IsNullOrEmpty(e.Action) ? null : fresh.Key(e.Action!));
                            break;
                        case InputStage.Sample:
                            if (count != cursor)
                            { result.Reason = "MissingAction"; break; }
                            decision = false;
                            mapped = false;
                            consumed.Clear();
                            frame = fresh.Sample(e.Time);
                            count = frame.EventCount;
                            cursor = 0;
                            if (e.Contact != count)
                            { result.Reason = "EventCount"; }
                            break;
                        case InputStage.Action:
                            if (cursor >= count)
                            { result.Reason = "ExtraAction"; break; }
                            InputEvent actual = frame.EventAt(cursor++);
                            result.Actual = new InputRecord
                            {
                                Stage = InputStage.Action,
                                Sequence = actual.Sequence,
                                Action = actual.ActionId,
                                Binding = actual.BindingId,
                                Source = actual.Source,
                                Change = actual.Change,
                                Buffer = actual.BufferResult,
                                X = actual.Value.X,
                                Y = actual.Value.Y,
                                DeltaX = actual.Input.X,
                                DeltaY = actual.Input.Y,
                                Detail = actual.Reason
                            };
                            if (!Equivalent(e, result.Actual) || actual.Sequence != e.Sequence)
                            { result.Reason = "Action"; }
                            break;
                        case InputStage.Consume:
                            bool took = fresh.Buffer.TryConsume((ButtonAction)fresh.Key(e.Action!), out Press press);
                            if (took)
                            { consumed.Add(e.Action!); }
                            if (took != e.Flag || press.Sequence != e.Sequence || e.Tick != fresh.Buffer.Step)
                            { result.Reason = "Consumption"; }
                            break;
                        case InputStage.Steps:
                            fresh.Buffer.EndSteps(e.Tick);
                            break;
                        case InputStage.Decision:
                            decision = true;
                            if (translate == null)
                            { result.Reason = "MissingCommandAdapter"; break; }
                            result.Actual = translate(frame, e.Other == 0);
                            result.Actual.Tick = e.Tick;
                            result.Actual.Sequence = e.Sequence;
                            if (result.Actual.Flag && e.Action != null && !consumed.Contains(e.Action))
                            { result.Reason = "MissingConsumption"; break; }
                            pending = e.Flag && (result.Actual.X != e.X || result.Actual.Y != e.Y || result.Actual.Flag);
                            break;
                        case InputStage.Command:
                            if (!pending)
                            { result.Reason = decision ? "UnexpectedCommand" : "MissingHostState"; break; }
                            pending = false;
                            if (e.Tick != result.Actual.Tick || e.Sequence != result.Actual.Sequence ||
                                e.X != result.Actual.X || e.Y != result.Actual.Y || e.Flag != result.Actual.Flag ||
                                e.Detail != result.Actual.Detail)
                            { result.Reason = "Command"; }
                            break;
                        case InputStage.Overflow:
                        case InputStage.Redacted:
                            result.Reason = "Incomplete";
                            break;
                    }
                }
                catch (Exception ex) when (ex is ArgumentException || ex is KeyNotFoundException ||
                    ex is InvalidOperationException || ex is InvalidCastException || ex is OverflowException)
                { result.Reason = "InvalidEvent"; }
                if (!result.Matched)
                { return result; }
            }
            if (pending)
            { result.Reason = "MissingCommand"; }
            else if (mapped)
            { result.Reason = "UnprocessedInput"; }
            else if (cursor != count)
            { result.Reason = "MissingAction"; }
            else
            { result.Index = -1; }
            return result;
        }

        private static bool Equivalent(InputRecord a, InputRecord b) =>
            a.Stage == b.Stage && (a.Action ?? "") == (b.Action ?? "") && (a.Binding ?? "") == (b.Binding ?? "") && a.Source == b.Source &&
            a.Change == b.Change && a.Buffer == b.Buffer && a.X == b.X && a.Y == b.Y &&
            a.DeltaX == b.DeltaX && a.DeltaY == b.DeltaY && a.Phase == b.Phase && a.Contact == b.Contact &&
            a.Gesture == b.Gesture && a.Scale == b.Scale && a.Radians == b.Radians && a.Other == b.Other &&
            (a.Detail ?? "") == (b.Detail ?? "");

        // 设备播放使用真实的适配器和 UI。只对照其可观察输出，忽略宿主空帧数量。
        private static bool DeviceOutput(InputRecord item) => item.Stage == InputStage.Hit ||
            item.Stage == InputStage.Gesture || item.Stage == InputStage.Action || item.Stage == InputStage.Mapped;

        public static InputComparison Devices(InputRecording expected, InputRecording actual, bool experiment = false)
        {
            InputComparison result = CheckStart(expected, actual.Configuration, "L3",
                actual.Layout, actual.Width, actual.Height, experiment);
            if (!result.Matched)
            { return result; }
            InputComparison validation = CheckStart(actual, actual.Configuration, "L3", actual.Layout,
                actual.Width, actual.Height, experiment);
            if (!validation.Matched)
            { return validation; }
            int cursor = 0;
            for (int i = 0; i < expected.Records.Length; i++)
            {
                InputRecord e = expected.Records[i];
                if (!DeviceOutput(e))
                { continue; }
                while (cursor < actual.Records.Length && !DeviceOutput(actual.Records[cursor]))
                { cursor++; }
                if (cursor == actual.Records.Length || !Equivalent(e, actual.Records[cursor]))
                {
                    result.Index = i;
                    result.Expected = e;
                    if (cursor < actual.Records.Length)
                    { result.Actual = actual.Records[cursor]; }
                    result.Reason = e.Stage.ToString();
                    return result;
                }
                cursor++;
            }
            for (; cursor < actual.Records.Length; cursor++)
            {
                if (DeviceOutput(actual.Records[cursor]))
                { result.Index = cursor; result.Actual = actual.Records[cursor]; result.Reason = "UnexpectedOutput"; break; }
            }
            return result;
        }
    }
}
