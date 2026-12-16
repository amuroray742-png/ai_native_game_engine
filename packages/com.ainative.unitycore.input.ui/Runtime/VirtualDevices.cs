#if UNITY_EDITOR || AINATIVE_ACCEPTANCE
#nullable enable
using System;
using AiNative.Input;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.Controls;
using UnityEngine.InputSystem.LowLevel;
using TouchPhase = UnityEngine.InputSystem.TouchPhase;

namespace AiNative.UnityCore.Input.UI
{
    // 只操作本会话拥有的设备。使用正常的 Input System 更新，不直接调用 UI 回调。
    public sealed class VirtualDevices : IDisposable
    {
        private Mouse? _mouse;
        private Keyboard? _keyboard;
        private Touchscreen? _screen;
        internal Action<int>? ReleasePointer { get; set; }
        private Gamepad? _pad;
        private KeyboardState _keys;
        private GamepadState _buttons;
        private bool _pressed;
        private bool _closed;

        public void Queue(InputRecord e)
        {
            if (_closed) { throw new ObjectDisposedException(nameof(VirtualDevices)); }
            if (e.Stage != InputStage.Device || !float.IsFinite(e.X) || !float.IsFinite(e.Y))
            { throw new ArgumentException("InvalidDeviceEvent"); }
            var position = new Vector2(e.X, e.Y);
            switch (e.Action)
            {
                case "Mouse":
                    _mouse ??= InputSystem.AddDevice<Mouse>();
                    if (e.Phase != ContactPhase.Move) { _pressed = e.Phase == ContactPhase.Down; }
                    InputSystem.QueueStateEvent(_mouse, new MouseState { position = position }.WithButton(MouseButton.Left, _pressed));
                    break;
                case "Touchscreen":
                    _screen ??= InputSystem.AddDevice<Touchscreen>();
                    InputSystem.QueueStateEvent(_screen, new TouchState { touchId = e.Contact, position = position,
                        phase = e.Phase switch { ContactPhase.Down => TouchPhase.Began, ContactPhase.Move => TouchPhase.Moved,
                            ContactPhase.Up => TouchPhase.Ended, _ => TouchPhase.Canceled } });
                    break;
                case "Keyboard":
                    _keyboard ??= InputSystem.AddDevice<Keyboard>();
                    if (_keyboard.TryGetChildControl(e.Binding) is not KeyControl key || key.keyCode == Key.F12)
                    { throw new ArgumentException("InvalidKey"); }
                    _keys.Set(key.keyCode, e.X > .5f);
                    InputSystem.QueueStateEvent(_keyboard, _keys);
                    break;
                case "Gamepad":
                    _pad ??= InputSystem.AddDevice<Gamepad>();
                    if (e.Binding == "dpad")
                    {
                        _buttons = _buttons.WithButton(GamepadButton.DpadUp, e.Y > .5f)
                            .WithButton(GamepadButton.DpadDown, e.Y < -.5f)
                            .WithButton(GamepadButton.DpadLeft, e.X < -.5f)
                            .WithButton(GamepadButton.DpadRight, e.X > .5f);
                    }
                    else if (e.Binding == "leftStick") { _buttons.leftStick = position; }
                    else if (e.Binding == "rightStick") { _buttons.rightStick = position; }
                    else if (e.Binding == "leftTrigger") { _buttons.leftTrigger = e.X; }
                    else if (e.Binding == "rightTrigger") { _buttons.rightTrigger = e.X; }
                    else if (Enum.TryParse(e.Binding, true, out GamepadButton button) && Enum.IsDefined(typeof(GamepadButton), button))
                    { _buttons = _buttons.WithButton(button, e.X > .5f); }
                    else { throw new ArgumentException("InvalidGamepadControl"); }
                    InputSystem.QueueStateEvent(_pad, _buttons);
                    break;
                default: throw new ArgumentException("UnsupportedDeviceLayout");
            }
        }

        public void Dispose()
        {
            if (_closed) { return; }
            _closed = true;
            try
            {
                if (_screen != null) { ReleasePointer?.Invoke(_screen.deviceId); }
                if (_mouse != null) { ReleasePointer?.Invoke(_mouse.deviceId); }
            }
            finally
            {
                foreach (InputDevice? device in new InputDevice?[] { _mouse, _screen, _keyboard, _pad })
                {
                    if (device != null && device.added) { InputSystem.RemoveDevice(device); }
                }
            }
        }
    }

    public sealed class DevicePlayback : IDisposable
    {
        private readonly InputRecording _tape;
        private readonly VirtualDevices _devices = new();
        private int _cursor;
        private double _start;
        private bool _begun;
        public InputComparison Result { get; private set; }
        public bool Finished => !Result.Matched || _cursor >= _tape.Records.Length;

        public DevicePlayback(InputRecording tape, string configuration, string layout, bool experiment = false, Action<int>? releasePointer = null)
        {
            _devices.ReleasePointer = releasePointer;
            _tape = tape;
            Result = InputReplay.CheckStart(tape, configuration, "L3", layout, Screen.width, Screen.height, experiment);
        }

        // 每帧调用一次。同批事件保持顺序，等待真实单调时间，暂停不会将多帧合并成同一按下。
        public void Advance(double now)
        {
            if (Finished) { return; }
            if (!_begun) { _start = now - _tape.Records[0].Time; _begun = true; }
            long frame = _tape.Records[_cursor].Frame;
            if (_tape.Records[_cursor].Time > now - _start + .000001) { return; }
            while (_cursor < _tape.Records.Length && _tape.Records[_cursor].Frame == frame)
            {
                InputRecord record = _tape.Records[_cursor++];
                if (record.Stage != InputStage.Device) { continue; }
                try { _devices.Queue(record); }
                catch (ArgumentException)
                {
                    Result.Index = _cursor - 1;
                    Result.Reason = "UnsupportedDeviceEvent";
                    Dispose();
                    return;
                }
            }
        }

        public void Dispose() => _devices.Dispose();
    }
}
#endif
