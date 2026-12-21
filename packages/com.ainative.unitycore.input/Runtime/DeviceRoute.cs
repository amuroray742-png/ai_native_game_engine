#nullable enable
using System;
using System.Collections.Generic;
using AiNative.Input;
using InputBinding = AiNative.Input.InputBinding;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.Controls;
using Vec = System.Numerics.Vector2;

namespace AiNative.Unity.Input
{
    internal sealed class DeviceRoute
    {
        private readonly DeviceInput _session;
        private readonly InputBinding _binding;
        private DeviceParameters _tuning;
        private readonly string _layout;
        private readonly bool _composite, _keyboard;
        private InputDevice? _device;
        private readonly InputAction _action;
        private bool _waitForRelease;

        internal DeviceRoute(DeviceInput session, InputActionMap map, BindingDefinition row,
            InputBinding binding, DeviceParameters tuning, BindingDefinition[] rows)
        {
            _session = session;
            _binding = binding;
            _keyboard = row.Device == "Keyboard";
            _composite = !string.IsNullOrEmpty(row.Group);
            _layout = row.Device;
            _tuning = tuning;
            _action = map.AddAction(binding.Id, InputActionType.PassThrough);
            session.Paths.Add(_action, row, rows);
            _action.performed += Read;
        }

        internal void Rebound(HashSet<InputAction> changed, InputDocument effective)
        {
            DeviceParameters next = DeviceInput.ParametersFor(effective, _binding.Action.Id, _layout);
            if (!changed.Contains(_action) && next.Sensitivity == _tuning.Sensitivity && next.DeadZone == _tuning.DeadZone)
            { return; }
            _tuning = next;
            changed.Add(_action);
            _binding.Cancel("Rebind", requireNeutral: false);
            _waitForRelease = (_binding.Action is ButtonAction || _binding.Resume == ResumeMode.WaitForNeutral) && Held();
        }

        private bool Held()
        {
            foreach (InputControl control in _action.controls)
            {
                if (_binding.Action is ButtonAction || _composite)
                {
                    if (control is ButtonControl button && button.isPressed) { return true; }
                    continue;
                }
                // 鼠标绝对坐标没有回中位置。连续轴用与采样相同的数值和新死区。
                if (control.device is Mouse) { continue; }
                if (control is InputControl<Vector2> vector && vector.ReadUnprocessedValue().magnitude > _tuning.DeadZone)
                { return true; }
                if (control is InputControl<float> scalar && Mathf.Abs(scalar.ReadValue()) > _tuning.DeadZone)
                { return true; }
            }
            return false;
        }

        internal static string Path(BindingDefinition row)
        {
            if (row.Control.StartsWith("<Keyboard>/digit", StringComparison.OrdinalIgnoreCase))
            { return "<Keyboard>/" + row.Control.Substring("<Keyboard>/digit".Length); }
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
            if (device == _device)
            {
                _waitForRelease = false;
                _binding.Cancel("Disconnect", requireNeutral: false);
            }
        }

        private void Read(InputAction.CallbackContext context)
        {
            if (_waitForRelease)
            {
                _waitForRelease = Held();
                return;
            }
            _device = context.control.device;
            double time = _session.SampleTime();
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
            if (!_session.AcceptsInput(context.control.device)) { _binding.Cancel("FocusLost"); }
        }
    }
}
