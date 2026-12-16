#nullable enable
using System;
using System.Linq;
using AiNative.Unity.Input;
using AiNative.UnityCore.Input.UI;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.Utilities;

namespace AiNative.Unity.Localization.Input
{
    /// <summary>只读取当前玩家有效绑定。项目可把控件路径映射到文案键或按键图标。</summary>
    public sealed class InputPrompt : IDisposable
    {
        private readonly GameInput _input;
        private readonly GameLanguage _language;
        private readonly string _action;
        private readonly Func<string, string?> _key;
        private readonly Action<string> _write;
        private readonly IDisposable _buttons;
        private string _device;
        private bool _disposed;

        public InputPrompt(GameInput input, GameLanguage language, string action,
            Func<string, string?> key, Action<string> write, string device = "Keyboard")
        {
            _input = input;
            _language = language;
            _action = action;
            _key = key;
            _write = write;
            _device = device;
            Refresh();
            _buttons = InputSystem.onAnyButtonPress.Call(control =>
            {
                var source = control.device;
                UseDevice(source is Gamepad ? "Gamepad" : source is Keyboard ? "Keyboard" :
                    source is Mouse ? "Mouse" : source is Touchscreen ? "Touchscreen" : source.layout);
            });
            language.Changed += Refresh;
            input.BindingsChanged += Refresh;
        }

        public void UseDevice(string device)
        {
            if (_disposed || _device == device) { return; }
            var bindings = _input.Profiles.Effective.Bindings;
            bool Has(string candidate) => bindings.Any(b => b.ActionId == _action && b.Device == candidate);
            if (device == "Touchscreen" && !Has(device) && Has("Virtual")) { device = "Virtual"; }
            if (!Has(device)) { return; }
            _device = device;
            Refresh();
        }

        private void Refresh()
        {
            if (_disposed) { return; }
            var options = _input.Profiles.Effective.Bindings
                .Where(b => b.ActionId == _action && b.Device == _device)
                .OrderByDescending(b => b.Priority);
            _write(string.Join(" / ", options.Select(b =>
            {
                string path = b.Device == "Virtual" ? b.Control : DeviceInput.ControlPath(b);
                string? key = _key(path);
                if (key != null && _language.Contains(key)) { return _language[key]; }
                return b.Device == "Virtual" ? b.Control : InputControlPath.ToHumanReadableString(path);
            })));
        }

        public void Dispose()
        {
            if (_disposed) { return; }
            _disposed = true;
            _input.BindingsChanged -= Refresh;
            _language.Changed -= Refresh;
            _buttons.Dispose();
        }
    }
}
