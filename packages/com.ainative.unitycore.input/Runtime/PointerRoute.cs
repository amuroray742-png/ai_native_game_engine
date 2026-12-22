#nullable enable
using System.Collections.Generic;
using AiNative.Input;
using InputBinding = AiNative.Input.InputBinding;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.Controls;
using Vec = System.Numerics.Vector2;

namespace AiNative.Unity.Input
{
    internal sealed class PointerRoute
    {
        private readonly DeviceInput _session;
        private readonly InputBinding _binding;
        private readonly Dictionary<int, InputDevice> _active = new();
        private readonly List<int> _removed = new();

        internal PointerRoute(DeviceInput session, InputActionMap map, InputBinding binding, string device)
        {
            _session = session;
            _binding = binding;
            bool mouse = device == "Mouse";
            string prefix = mouse ? "<Mouse>/" : "<Touchscreen>/touch*/";
            map.AddAction(binding.Id + ".press", InputActionType.PassThrough,
                prefix + (mouse ? "leftButton" : "press")).performed += Press;
            map.AddAction(binding.Id + ".position", InputActionType.PassThrough, prefix + "position").performed += Position;
        }

        private void Press(InputAction.CallbackContext context) => Read(context, context.ReadValueAsButton() ? ContactPhase.Down : ContactPhase.Up);
        private void Position(InputAction.CallbackContext context) => Read(context, ContactPhase.Move);

        private void Read(InputAction.CallbackContext context, ContactPhase phase)
        {
            var touch = context.control.parent as TouchControl;
            int id = touch == null ? -1 : touch.touchId.ReadValue();
            Vector2 position = touch == null ? ((Mouse)context.control.device).position.ReadValue() : touch.position.ReadValue();
            if (touch != null && touch.phase.ReadValue() == UnityEngine.InputSystem.TouchPhase.Canceled)
            {
                phase = ContactPhase.Cancel;
            }
            double time = _session.SampleTime();
            var point = new Vec(position.x, position.y);
            PointerTracker tracker = _session.Pointers;
            string? owner = tracker.Owner(id);
            if (phase == ContactPhase.Down)
            {
                if (!_session.AcceptsInput(context.control.device)) { return; }
                owner = _session.ResolveOwner?.Invoke(id, position) ?? "Scene";
                GestureKind enabled = _session.EnabledGestures?.Invoke(owner) ?? (owner == "Scene" ? GestureKind.All : GestureKind.None);
                if (!tracker.Down(id, owner, point, time, enabled)) { return; }
                _active[id] = context.control.device;
            }
            else
            {
                if (!_active.TryGetValue(id, out InputDevice origin) || origin != context.control.device || owner == null) { return; }
                if (phase == ContactPhase.Move) { tracker.Move(id, point, time); }
                else
                {
                    _active.Remove(id);
                    if (phase == ContactPhase.Up) { tracker.Up(id, point, time); }
                    else { tracker.Cancel(id, time); }
                }
            }
            if (_session.Player.History is InputHistory history)
            {
                if (owner == "Sensitive")
                { history.Add(new InputRecord { Stage = InputStage.Redacted, Time = time }); }
                else
                {
                    history.Add(new InputRecord { Stage = InputStage.Device, Time = time, Action = touch == null ? "Mouse" : "Touchscreen",
                        Phase = phase, Contact = id, X = point.X, Y = point.Y });
                    if (phase == ContactPhase.Down)
                    { history.Add(new InputRecord { Stage = InputStage.Hit, Time = time, Contact = id, Detail = owner }); }
                }
            }
            if (owner == "Scene")
            {
                // 触点通知可能同步提交其他输入，保留触点原始时间，按最新设备时间入队。
                _binding.Set(new PointerSample(id, owner, phase, point, time), _session.Now);
            }
        }

        internal void Reset() => _active.Clear();

        internal void Disconnect(InputDevice device)
        {
            _removed.Clear();
            foreach (var pair in _active)
            {
                if (pair.Value == device) { _removed.Add(pair.Key); }
            }
            foreach (int id in _removed)
            {
                _session.Pointers.Cancel(id, _session.SampleTime());
                _active.Remove(id);
            }
            if (_removed.Count != 0) { _binding.Cancel("Disconnect", false); }
        }
    }
}
