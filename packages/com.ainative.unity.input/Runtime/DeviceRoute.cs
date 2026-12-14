#nullable enable
using System;
using AiNative.Input;
using InputBinding = AiNative.Input.InputBinding;
using UnityEngine;
using UnityEngine.InputSystem;
using Vec = System.Numerics.Vector2;

namespace AiNative.Unity.Input
{
    internal sealed class DeviceRoute
    {
        private readonly DeviceInput _session;
        private readonly InputBinding _binding;
        private readonly DeviceParameters _tuning;
        private readonly bool _composite, _keyboard;
        private InputDevice? _device;

        internal DeviceRoute(DeviceInput session, InputActionMap map, BindingDefinition row,
            InputBinding binding, DeviceParameters tuning, BindingDefinition[] rows)
        {
            _session = session;
            _binding = binding;
            _keyboard = row.Device == "Keyboard";
            _composite = !string.IsNullOrEmpty(row.Group);
            _tuning = tuning;
            InputAction action = map.AddAction(binding.Id, InputActionType.PassThrough);
            if (_composite)
            {
                var composite = action.AddCompositeBinding("2DVector");
                foreach (BindingDefinition part in rows)
                {
                    if (part.Group == row.Group) { composite.With(part.Part, Path(part)); }
                }
            }
            else { action.AddBinding(Path(row)); }
            action.performed += Read;
        }

        internal static string Path(BindingDefinition row)
        {
            if (row.Control.StartsWith("<", StringComparison.Ordinal)) { return row.Control; }
            string name = row.Control;
            if (row.Device == "Keyboard" && name.StartsWith("Digit", StringComparison.Ordinal)) { name = name.Substring(5); }
            return "<" + row.Device + ">/" + char.ToLowerInvariant(name[0]) + name.Substring(1);
        }

        internal void SuspendKeyboard()
        {
            if (_keyboard) { _binding.Cancel("TextFocus", false); }
        }

        internal void Disconnect(InputDevice device)
        {
            if (device == _device) { _binding.Cancel("Disconnect", requireNeutral: false); }
        }

        private void Read(InputAction.CallbackContext context)
        {
            _device = context.control.device;
            double time = _session.Now;
            if (_device is Keyboard && _session.TextFocused()) { return; }
            if (_session.Player.History is InputHistory history)
            {
                InputControl control = context.control;
                Vector2 value = control is InputControl<Vector2> vector ? vector.ReadUnprocessedValue() :
                    new Vector2(control is InputControl<float> scalar ? scalar.ReadUnprocessedValue() : 0, 0);
                history.Add(new InputRecord { Stage = InputStage.Device, Time = time,
                    Action = _device is Keyboard ? "Keyboard" : _device is Gamepad ? "Gamepad" : _device.layout,
                    Binding = control.name, X = value.x, Y = value.y });
            }
            if (_binding.Action is ButtonAction)
            {
                bool pressed = context.ReadValueAsButton();
                _binding.Set(pressed, time);
                if (pressed && _binding.Action.Id != "confirm" && _session.IsUiSubmit?.Invoke(context.control) == true)
                { _binding.Cancel("UISubmit"); }
            }
            else if (_binding.Action is AxisAction)
            {
                float value = context.ReadValue<float>();
                _binding.Set(Mathf.Abs(value) <= _tuning.DeadZone ? 0 : value * _tuning.Sensitivity, time);
            }
            else
            {
                // 摇杆使用未处理值，避免在 Unity 和输入表中重复施加死区。
                Vector2 value = !_composite && context.control is InputControl<Vector2> control
                    ? control.ReadUnprocessedValue() : context.ReadValue<Vector2>();
                _binding.Set(value.magnitude <= _tuning.DeadZone ? Vec.Zero :
                    new Vec(value.x, value.y) * _tuning.Sensitivity, time);
            }
            if (!_session.Focused) { _binding.Cancel("FocusLost"); }
        }
    }
}
