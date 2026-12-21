#nullable enable
using System;
using System.Collections.Generic;
using AiNative.Input;
using InputBinding = AiNative.Input.InputBinding;
using UnityEngine;
using UnityEngine.InputSystem;
using Vec = System.Numerics.Vector2;

namespace AiNative.Unity.Input
{
    /// <summary>每个本地玩家独占映射和事件订阅。采样由游戏显式安排在 UI 处理之后。</summary>
    public sealed class DeviceInput : IDisposable
    {
        private readonly InputActionMap _map = new InputActionMap("Player");
        private readonly Dictionary<string, (InputBinding Binding, DeviceParameters Tuning)> _virtual = new();
        private readonly Dictionary<string, InputBinding> _gestures = new();
        private readonly List<DeviceRoute> _routes = new();
        private readonly List<PointerRoute> _points = new();
        private readonly Dictionary<(InputActionKey, InputSource), InputBinding> _sources = new();
        internal BindingPaths Paths { get; } = new();
        private bool _disposed;
        public PlayerInputState Player { get; } = new();
        public PointerTracker Pointers { get; } = new();
        public Func<int, Vector2, string>? ResolveOwner { get; set; }
        public Func<string, GestureKind>? EnabledGestures { get; set; }
        public Func<bool>? Sensitive { get; set; }
        public Func<InputControl, bool>? IsUiSubmit { get; set; }
        internal bool Focused { get; private set; } = true;
        private double _time;
        /// <summary>最近一次采样的设备时间（秒），首次采样前为零。读取不会访问引擎时钟。</summary>
        public double Now => _time;

        /// <summary>显式采样。退出 Play 时引擎时钟可能先重置，迟到的取消操作仍沿用本会话的单调时间。</summary>
        public double SampleTime()
        {
            _time = Math.Max(_time, Time.realtimeSinceStartupAsDouble);
            return _time;
        }

        public static string ControlPath(BindingDefinition binding) => DeviceRoute.Path(binding);
        public string ExportActions() => _map.ToJson();

        public DeviceInput(InputDocument effective, IReadOnlyList<InputActionKey> keys, bool listen = true)
        {
            try
            {
                effective.Configure(Player, keys);
                var actions = new Dictionary<string, InputActionKey>();
                foreach (InputActionKey key in keys)
                {
                    actions.Add(key.Id, key);
                    foreach (InputSource source in new[] { InputSource.Assistant, InputSource.Test, InputSource.Replay })
                    {
                        _sources.Add((key, source), Player.Bind(key, "$" + source + ":" + key.Id, source));
                    }
                }
                var groups = new HashSet<string>();
                foreach (BindingDefinition row in effective.Bindings)
                {
                    if (!string.IsNullOrEmpty(row.Group) && !groups.Add(row.Group)) { continue; }
                    InputActionKey key = actions[row.ActionId];
                    InputBinding binding = Player.Bind(key, string.IsNullOrEmpty(row.Group) ? row.BindingId : row.Group, priority: row.Priority);
                    var tuning = ParametersFor(effective, key.Id, row.Device);
                    if (row.Device == "Virtual") { _virtual.Add(row.Control, (binding, tuning)); }
                    else if (row.Device == "Gesture") { _gestures.Add(row.Control, binding); }
                    else if (key is PointerAction)
                    {
                        _points.Add(new PointerRoute(this, _map, binding, row.Device));
                    }
                    else
                    {
                        _routes.Add(new DeviceRoute(this, _map, row, binding, tuning, effective.Bindings));
                    }
                }
                if (!listen) { return; }
                Pointers.Gesture += OnGesture;
                _map.Enable();
                InputSystem.onDeviceChange += OnDevice;
                Application.focusChanged += Focus;
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        public InputBinding Source(InputActionKey key, InputSource source) => _sources[(key, source)];
        public bool Button(string control, bool held)
        {
            return !_disposed && _virtual.TryGetValue(control, out var pair) && pair.Binding.Set(held, SampleTime());
        }

        public bool Stick(string control, Vector2 value)
        {
            if (_disposed || !_virtual.TryGetValue(control, out var pair)) { return false; }
            return pair.Binding.Poll(value.magnitude <= pair.Tuning.DeadZone ? Vec.Zero :
                new Vec(value.x, value.y) * pair.Tuning.Sensitivity, SampleTime());
        }

        private void OnGesture(GestureSample gesture)
        {
            Player.History?.Add(new InputRecord { Stage = InputStage.Gesture, Time = Now, Gesture = gesture.Kind,
                Contact = gesture.Pointer.Id, Other = gesture.OtherId ?? 0, Detail = gesture.Pointer.Owner,
                X = gesture.Center.X, Y = gesture.Center.Y, DeltaX = gesture.Delta.X, DeltaY = gesture.Delta.Y,
                Radians = gesture.Radians, Scale = gesture.Scale });
            if (_gestures.Count != 0 && _gestures.TryGetValue(gesture.Kind.ToString(), out InputBinding binding)) { binding.Set(gesture, Now); }
        }

        private bool _typing;
        internal bool TextFocused()
        {
            bool focused = Sensitive?.Invoke() == true;
            if (focused && !_typing)
            {
                // 进入文本框统一撤销所有键盘绑定。焦点期间不按键名生成取消记录。
                foreach (DeviceRoute route in _routes) { route.SuspendKeyboard(); }
                Player.History?.Add(new InputRecord { Stage = InputStage.Redacted, Time = SampleTime() });
            }
            _typing = focused;
            return focused;
        }

        public InputFrame Sample()
        {
            TextFocused();
            Pointers.Advance(SampleTime());
            return Player.Sample(Now);
        }

        internal bool AcceptsInput(InputDevice device)
        {
#if UNITY_EDITOR
            // In isolated tests the editor can route virtual events to an unfocused Game view.
            // Physical devices and all Player builds must still respect application focus.
            if (!Focused && !device.native)
            {
                var settings = InputSystem.settings;
                return settings.backgroundBehavior == InputSettings.BackgroundBehavior.IgnoreFocus &&
                    settings.editorInputBehaviorInPlayMode == InputSettings.EditorInputBehaviorInPlayMode.AllDeviceInputAlwaysGoesToGameView;
            }
#endif
            return Focused;
        }

        private void Focus(bool focused)
        {
            Focused = focused;
            if (!focused) { Interrupt("FocusLost"); }
        }

        public bool IsDisposed => _disposed;

        private void OnDevice(InputDevice device, InputDeviceChange change)
        {
            if (change is not (InputDeviceChange.Disconnected or InputDeviceChange.Removed or InputDeviceChange.Disabled)) { return; }
            foreach (DeviceRoute route in _routes) { route.Disconnect(device); }
            foreach (PointerRoute route in _points) { route.Disconnect(device); }
        }

        internal static DeviceParameters ParametersFor(InputDocument document, string action, string device)
        {
            foreach (DeviceParameters parameter in document.Parameters)
            {
                if (parameter.ActionId == action && parameter.Device == device) { return parameter; }
            }
            return new DeviceParameters { Sensitivity = 1 };
        }

        public void UpdatePaths(InputDocument effective)
        {
            if (_disposed) { throw new ObjectDisposedException(nameof(DeviceInput)); }
            bool enabled = _map.enabled;
            _map.Disable();
            HashSet<InputAction> changed;
            try { changed = Paths.Apply(effective); }
            finally { if (enabled) { _map.Enable(); } }
            foreach (DeviceRoute route in _routes) { route.Rebound(changed, effective); }
            foreach (BindingDefinition row in effective.Bindings)
            {
                if (row.Device != "Virtual" || !_virtual.TryGetValue(row.Control, out var existing)) { continue; }
                DeviceParameters next = ParametersFor(effective, row.ActionId, row.Device);
                if (next.Sensitivity == existing.Tuning.Sensitivity && next.DeadZone == existing.Tuning.DeadZone) { continue; }
                existing.Binding.Cancel("Rebind", requireNeutral: false);
                _virtual[row.Control] = (existing.Binding, next);
            }
            if (changed.Count > 0)
            {
                foreach (PointerRoute route in _points) { route.Reset(); }
                Pointers.CancelAll(SampleTime());
            }
        }

        public void Interrupt(string reason)
        {
            foreach (PointerRoute route in _points) { route.Reset(); }
            Pointers.CancelAll(SampleTime());
            Player.Interrupt(reason);
        }

        public void Dispose()
        {
            if (_disposed) { return; }
            _disposed = true;
            Application.focusChanged -= Focus;
            InputSystem.onDeviceChange -= OnDevice;
            Pointers.Gesture -= OnGesture;
            _map.Disable();
            _map.Dispose();
            Player.Dispose();
        }
    }
}
