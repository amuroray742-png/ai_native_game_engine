using System;
using System.Collections.Generic;
using System.Numerics;

namespace AiNative.Input
{
    /// <summary>每个本地玩家独占一个实例。装配后在同一线程依次写入、采样和消费。</summary>
    public sealed class PlayerInputState : IDisposable
    {
        private readonly Dictionary<InputActionKey, ActionState> _actions = new Dictionary<InputActionKey, ActionState>();
        private readonly HashSet<string> _ids = new HashSet<string>();
        private readonly Dictionary<InputActionKey, int> _indices = new Dictionary<InputActionKey, int>();
        private readonly Dictionary<string, InputBinding> _bindings = new Dictionary<string, InputBinding>();
        private readonly List<InputContext> _contexts = new List<InputContext>();
        private readonly PendingInput[] _pending;
        private readonly List<InputBinding> _canceled = new List<InputBinding>();
        private int _accepted;
        private int _omitted;
        private FrameData? _frame;
        private int _count;
        private int _lost;
        private long _sequence;
        private double _time;
        private bool _disposed;
        public InputBuffer Buffer { get; }
        public InputHistory? History { get => Buffer.History; set => Buffer.History = value; }
        internal InputBinding Binding(string id) => _bindings[id];
        internal InputActionKey Key(string id)
        {
            foreach (InputActionKey key in _actions.Keys)
            {
                if (key.Id == id)
                { return key; }
            }
            throw new ArgumentException(nameof(id));
        }

        private struct PendingInput
        {
            internal InputBinding Binding;
            internal Vector2 Value;
            internal double Time;
            internal PointerSample? Pointer;
            internal GestureSample? Gesture;
            internal string? Denial;
        }

        public PlayerInputState(int capacity = 512)
        {
            if (capacity < 1)
            { throw new ArgumentOutOfRangeException(nameof(capacity)); }
            _pending = new PendingInput[checked(2 * capacity)];
            Buffer = new InputBuffer(_actions);
        }

        /// <summary>新录制从已采样且无待消费输入的边界开始。重建权限、事件序号和逻辑步，不改变游戏状态。</summary>
        public void BeginRecording(InputHistory history)
        {
            CheckAlive();
            if (history.Count != 0 || _count != 0 || _canceled.Count != 0)
            { throw new InvalidOperationException("Wait for a completed sample and use an empty history."); }
            foreach (InputBinding binding in _bindings.Values)
            {
                if (binding.Active || binding.PendingDelta != Vector2.Zero || binding.State.Presses?.Count > 0)
                { throw new InvalidOperationException("Release held inputs and consume pending presses first."); }
            }
            history.Add(new InputRecord { Stage = InputStage.Origin, Time = _time, Sequence = _sequence, Tick = Buffer.Step });
            foreach (InputBinding binding in _bindings.Values)
            {
                if (binding.Action is PointerAction or GestureAction && binding.Value != Vector2.Zero)
                {
                    history.Add(new InputRecord
                    {
                        Stage = InputStage.InitialValue,
                        Binding = binding.Id,
                        Action = binding.Action.Id,
                        X = binding.Value.X,
                        Y = binding.Value.Y
                    });
                }
            }
            foreach (var pair in _actions)
            {
                ActionState state = pair.Value;
                if (state.Mode != ControlMode.Human)
                { history.Add(new InputRecord { Stage = InputStage.Control, Action = pair.Key.Id, Source = state.Owner, Contact = (int)state.Mode }); }
                if (state.Blocker != null)
                { history.Add(new InputRecord { Stage = InputStage.Blocker, Action = pair.Key.Id, Detail = state.Blocker }); }
            }
            History = history;
        }

        internal void RestoreOrigin(InputRecord origin)
        {
            CheckSetup();
            if (origin.Tick < 0 || origin.Sequence < 0 || origin.Sequence == long.MaxValue)
            { throw new ArgumentOutOfRangeException(nameof(origin)); }
            _sequence = origin.Sequence;
            if (origin.Tick > 0)
            { Buffer.EndSteps(origin.Tick); }
        }

        public void Define(InputActionKey key, string context, MergeMode merge = MergeMode.Strongest, PressPolicy? presses = null,
            ResumeMode resume = ResumeMode.WaitForNeutral)
        {
            CheckSetup();
            if (string.IsNullOrWhiteSpace(context) || merge < MergeMode.Strongest || merge > MergeMode.Delta ||
                resume < ResumeMode.WaitForNeutral || resume > ResumeMode.OnNextValue ||
                (key is ButtonAction ? merge != MergeMode.Strongest || resume == ResumeMode.OnNextValue : presses != null))
            {
                throw new ArgumentException("Invalid action options.");
            }
            if (!_ids.Add(key.Id))
            { throw new ArgumentException("Duplicate action " + key.Id); }
            if (key is ButtonAction)
            { presses ??= new PressPolicy(); }
            _indices.Add(key, _actions.Count);
            _actions.Add(key, new ActionState(_actions.Count, context, merge, presses, resume));
            if (_contexts.Count != 0)
            { RefreshContexts(); }
        }

        public InputBinding Bind(InputActionKey key, string id, InputSource source = InputSource.Human, int priority = 0)
        {
            CheckSetup();
            if (string.IsNullOrWhiteSpace(id) || source < InputSource.Human || source >= InputSource.Observer)
            {
                throw new ArgumentException("Invalid input binding.");
            }
            ActionState state = _actions[key];
            var binding = new InputBinding(this, state, key, id, source, priority);
            _bindings.Add(id, binding);
            state.Bindings.Add(binding);
            return binding;
        }

        private void CheckSetup()
        {
            CheckAlive();
            if (_frame != null || _count != 0)
            { throw new InvalidOperationException("Input setup is complete."); }
        }

        private void CheckAlive()
        {
            if (_disposed)
            { throw new ObjectDisposedException(nameof(PlayerInputState)); }
        }

        public InputContext SetContext(string owner, string target, int priority, bool allow, InputActionKey? action = null)
        {
            CheckAlive();
            if (string.IsNullOrWhiteSpace(owner) || string.IsNullOrWhiteSpace(target) ||
                (action != null && _actions[action].Context != target))
            {
                throw new ArgumentException("Invalid input context.");
            }
            var context = new InputContext(this, owner, target, priority, allow, action);
            _contexts.Add(context);
            RefreshContexts();
            return context;
        }

        internal void Remove(InputContext context)
        {
            if (_contexts.Remove(context))
            { RefreshContexts(); }
        }

        private void RefreshContexts()
        {
            foreach (var pair in _actions)
            {
                ActionState state = pair.Value;
                InputContext? best = null;
                foreach (InputContext rule in _contexts)
                {
                    if (rule.Target == state.Context && (rule.Action == null || rule.Action == pair.Key) &&
                        (best == null || rule.Priority >= best.Priority))
                    { best = rule; }
                }
                string? blocker = best != null && !best.Allow ? best.Owner : null;
                if (blocker != null && state.Blocker == null)
                {
                    foreach (InputBinding binding in state.Bindings)
                    { Cancel(binding, blocker, state.Resume == ResumeMode.WaitForNeutral); }
                }
                if (state.Blocker != blocker)
                { History?.Add(new InputRecord { Stage = InputStage.Blocker, Action = pair.Key.Id, Detail = blocker }); }
                state.Blocker = blocker;
            }
        }

        public Vector2 Value(InputActionKey key) => _actions[key].Value;
        public string Context(InputActionKey key) => _actions[key].Context;
        public string? Blocker(InputActionKey key) => _actions[key].Blocker;
        public InputSource Owner(InputActionKey key) => _actions[key].Owner;
        public ControlMode Control(InputActionKey key) => _actions[key].Mode;

        /// <summary>省略 action 时切换整个玩家。人工收回不经过动作权限。</summary>
        public void SetControl(InputSource owner, ControlMode mode, InputActionKey? action = null)
        {
            CheckAlive();
            if (owner < InputSource.Human || owner >= InputSource.Observer ||
                mode < ControlMode.Human || mode > ControlMode.Exclusive ||
                (mode == ControlMode.Human) != (owner == InputSource.Human))
            {
                throw new ArgumentException("Invalid control mode.");
            }
            History?.Add(new InputRecord { Stage = InputStage.Control, Action = action?.Id, Source = owner, Contact = (int)mode });
            if (action != null)
            { SetControl(_actions[action], owner, mode); }
            else
            {
                foreach (ActionState state in _actions.Values)
                { SetControl(state, owner, mode); }
            }
        }

        private void SetControl(ActionState state, InputSource owner, ControlMode mode)
        {
            state.Owner = owner;
            state.Mode = mode;
            foreach (InputBinding binding in state.Bindings)
            {
                if (state.Denial(binding.Source) != null)
                { Cancel(binding, "Control", binding.Source == InputSource.Human && state.Resume == ResumeMode.WaitForNeutral); }
            }
        }

        public void Reclaim() => SetControl(InputSource.Human, ControlMode.Human);

        public void Interrupt(string reason, ResumeMode? resume = null)
        {
            CheckAlive();
            foreach (InputBinding binding in _bindings.Values)
            {
                bool wait = binding.Action is ButtonAction || (resume ?? binding.State.Resume) == ResumeMode.WaitForNeutral;
                Cancel(binding, reason, wait);
            }
        }

        internal void Cancel(InputBinding binding, string reason, bool requireNeutral)
        {
            CheckAlive();
            if (string.IsNullOrWhiteSpace(reason))
            { throw new ArgumentException(nameof(reason)); }
            History?.Add(new InputRecord
            {
                Stage = InputStage.Cancel,
                Action = binding.Action.Id,
                Binding = binding.Id,
                Source = binding.Source,
                Detail = reason,
                Flag = requireNeutral
            });
            // 保留撤销在采样批次中的位置。先接手的另一来源不能因此多触发一次按下。
            if (binding.CancelReason == null)
            {
                binding.CancelAt = _count;
                binding.CancelTime = _time;
                _canceled.Add(binding);
            }
            binding.CancelReason = reason;
            binding.PendingDelta = Vector2.Zero;
            binding.State.Presses?.Cancel(binding.Id);
            for (int i = 0; i < _count; i++)
            {
                if (_pending[i].Binding == binding)
                { _pending[i].Denial ??= reason; }
            }
            binding.AwaitNeutral = requireNeutral && binding.Active;
            if (!requireNeutral)
            { binding.Active = false; }
        }

        internal bool Queue(InputBinding binding, Vector2 value, double time,
            PointerSample? pointer = null, GestureSample? gesture = null)
        {
            if (!float.IsFinite(value.X) || !float.IsFinite(value.Y))
            { throw new ArgumentOutOfRangeException(nameof(value)); }
            MoveClock(time);
            if (History != null)
            {
                PointerSample? contact = pointer ?? gesture?.Pointer;
                History.Add(new InputRecord
                {
                    Stage = InputStage.Mapped,
                    Time = time,
                    Binding = binding.Id,
                    Action = binding.Action.Id,
                    Source = binding.Source,
                    X = value.X,
                    Y = value.Y,
                    Contact = contact?.Id ?? 0,
                    Phase = contact?.Phase ?? default,
                    Detail = contact?.Owner,
                    Gesture = gesture?.Kind ?? default,
                    Other = gesture?.OtherId ?? 0,
                    Flag = gesture?.OtherId != null,
                    DeltaX = gesture?.Delta.X ?? 0,
                    DeltaY = gesture?.Delta.Y ?? 0,
                    Scale = gesture?.Scale ?? 0,
                    Radians = gesture?.Radians ?? 0
                });
            }
            string? denial = binding.State.Denial(binding.Source);
            if (binding.State.Merge != MergeMode.Delta && pointer == null && gesture == null)
            {
                if (binding.AwaitNeutral)
                { denial ??= "AwaitNeutral"; }
                binding.Active = value != Vector2.Zero;
                binding.AwaitNeutral = binding.Active && (binding.AwaitNeutral ||
                    (denial != null && binding.State.Resume == ResumeMode.WaitForNeutral));
            }
            // 拒绝记录有独立配额，即使容量耗尽也为有效操作保留位置。
            int limit = _pending.Length / 2;
            if (denial != null && _count - _accepted == limit)
            {
                _omitted++;
                return false;
            }
            if (denial == null)
            {
                if (_accepted == limit)
                {
                    _lost++;
                    if (!binding.Overflow)
                    {
                        binding.Overflow = true;
                        Cancel(binding, "Overflow", true);
                    }
                    return false;
                }
                _accepted++;
            }
            binding.Queued = true;
            _pending[_count++] = new PendingInput { Binding = binding, Value = value, Time = time, Denial = denial, Pointer = pointer, Gesture = gesture };
            return denial == null;
        }

        internal void MoveClock(double time)
        {
            CheckAlive();
            if (!double.IsFinite(time) || time < _time)
            { throw new ArgumentOutOfRangeException(nameof(time)); }
            _time = time;
        }

        public InputFrame Sample(double time)
        {
            MoveClock(time);
            FrameData data = _frame ??= new FrameData(_indices, _pending.Length + _bindings.Count);
            data.Version++;
            data.Time = time;
            data.Lost = _lost;
            data.Omitted = _omitted;
            data.Count = 0;
            foreach (ActionState action in _actions.Values)
            {
                if (action.Merge == MergeMode.Delta)
                { action.Value = Vector2.Zero; }
                data.Values[action.Index] = new SampleValue { Value = action.Value };
            }
            int cancel = 0;
            for (int i = 0; i <= _count; i++)
            {
                while (cancel < _canceled.Count && _canceled[cancel].CancelAt == i)
                {
                    InputBinding binding = _canceled[cancel++];
                    InputSampling.Cancel(data, binding, binding.CancelTime, ref _sequence);
                }
                if (i == _count)
                { break; }
                ref PendingInput next = ref _pending[i];
                next.Binding.Queued = false;
                InputSampling.Apply(data, next.Binding, next.Value, next.Time, next.Denial, ++_sequence, Buffer.Step);
                if (next.Denial == null)
                {
                    ref SampleValue sample = ref data.Values[next.Binding.State.Index];
                    sample.Pointer = next.Pointer;
                    sample.Gesture = next.Gesture;
                    data.Events[data.Count - 1] = data.Events[data.Count - 1].WithDetails(next.Pointer, next.Gesture);
                }
            }
            Buffer.Expire(time);
            _canceled.Clear();
            _accepted = 0;
            _omitted = 0;
            _count = 0;
            _lost = 0;
            var frame = new InputFrame(data);
            History?.Sample(frame);
            return frame;
        }

        public void Dispose()
        {
            if (_disposed)
            { return; }
            _disposed = true;
            if (_frame != null)
            { _frame.Version++; }
            _contexts.Clear();
            _bindings.Clear();
            _actions.Clear();
        }
    }
}
