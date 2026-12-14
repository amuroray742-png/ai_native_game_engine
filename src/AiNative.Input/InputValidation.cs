using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace AiNative.Input
{
    public sealed class BindingError : FormatException
    {
        public string Table { get; }
        public string Key { get; }
        public string? Device { get; }
        public string Field { get; }
        internal BindingError(string key, string message, string field = "control", string table = "Bindings", string? device = null)
            : base(message)
        {
            Table = table;
            Key = key;
            Device = device;
            Field = field;
        }
    }

    public static class InputValidation
    {
        /// <summary>校验完整默认配置。玩家可清除组合的一部分，有效配置直接用 Configure 装配。</summary>
        public static void CheckDefaults(InputDocument document)
        {
            if (document.SchemaVersion != 1 || document.Actions.Length == 0)
            {
                throw new FormatException("Expected input schema 1 and at least one action.");
            }
            var actions = new Dictionary<string, ActionDefinition>();
            var symbols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (ActionDefinition action in document.Actions)
            {
                if (string.IsNullOrWhiteSpace(action.Id) || string.IsNullOrWhiteSpace(action.Context) ||
                    !Regex.IsMatch(action.Symbol, @"^[A-Z][A-Za-z0-9_]*\z") ||
                    action.Symbol is "GameActions" or "All" or "Equals" or "ReferenceEquals" or "GetType" or "GetHashCode" or "ToString" or "MemberwiseClone" or "Finalize" || !symbols.Add(action.Symbol) || !actions.TryAdd(action.Id, action))
                {
                    throw new BindingError(action.Id, "Duplicate or invalid action: " + action.Id, "symbol", "Actions");
                }
            }
            using var player = new PlayerInputState();
            document.Configure(player, document.Actions.Select(a => a.Key()).ToArray());
            foreach (ActionPolicy policy in document.Policies)
            {
                if (!actions.ContainsKey(policy.ActionId))
                { throw new FormatException("Unknown policy action."); }
            }
            var ids = new HashSet<string>();
            var controls = new Dictionary<(string, string, string), string>();
            var parts = new Dictionary<string, (BindingDefinition Row, HashSet<string> Parts)>();
            foreach (BindingDefinition binding in document.Bindings)
            {
                if (string.IsNullOrWhiteSpace(binding.BindingId) || !ids.Add(binding.BindingId) ||
                    !actions.TryGetValue(binding.ActionId, out ActionDefinition action))
                {
                    throw new BindingError(binding.BindingId, "Invalid binding or action.", "bindingId");
                }
                if (!ValidControl(binding, action.Kind))
                { throw new BindingError(binding.BindingId, "Incompatible control: " + binding.Control); }
                var key = (action.Context, binding.Device, ControlId(binding));
                if (!controls.TryAdd(key, binding.BindingId))
                {
                    string other = controls[key];
                    string conflict = document.Bindings.Single(b => b.BindingId == other).ActionId;
                    throw new BindingError(binding.BindingId, $"Control already used by {other} ({conflict} / {binding.ActionId}, {action.Context})");
                }
                if (!string.IsNullOrEmpty(binding.Group))
                {
                    if (!parts.TryGetValue(binding.Group, out var group))
                    {
                        group = (binding, new HashSet<string>());
                        parts.Add(binding.Group, group);
                    }
                    if (group.Row.ActionId != binding.ActionId || group.Row.Device != binding.Device ||
                        binding.Part == null || !group.Parts.Add(binding.Part))
                    {
                        throw new BindingError(binding.BindingId, "Invalid composite " + binding.Group, "part");
                    }
                }
            }
            foreach (var group in parts.Values)
            {
                if (!group.Parts.SetEquals(new[] { "Up", "Down", "Left", "Right" }))
                {
                    throw new BindingError(group.Row.BindingId, "Expected Up, Down, Left, Right in " + group.Row.Group, "part");
                }
            }
            var tuned = new HashSet<(string, string)>();
            foreach (DeviceParameters item in document.Parameters)
            {
                if (!actions.TryGetValue(item.ActionId, out ActionDefinition action) ||
                    action.Kind is not ("Axis" or "Vector2") || !tuned.Add((item.ActionId, item.Device)) ||
                    !document.Bindings.Any(b => b.ActionId == item.ActionId && b.Device == item.Device) ||
                    !float.IsFinite(item.Sensitivity) || item.Sensitivity <= 0 ||
                    !float.IsFinite(item.DeadZone) || item.DeadZone < 0 || item.DeadZone >= 1)
                {
                    string field = !float.IsFinite(item.Sensitivity) || item.Sensitivity <= 0 ? "sensitivity" :
                        (!float.IsFinite(item.DeadZone) || item.DeadZone < 0 || item.DeadZone >= 1 ? "deadZone" : "device");
                    throw new BindingError(item.ActionId, "Invalid device parameters.", field, "Parameters", item.Device);
                }
            }
        }

        internal static string ControlId(BindingDefinition row)
        {
            string control = row.Control;
            if (control.StartsWith("<", StringComparison.Ordinal))
            {
                control = control.Substring(control.IndexOf('/') + 1);
            }
            if (row.Device == "Keyboard" && control.Length == 1 && char.IsDigit(control[0]))
            { control = "Digit" + control; }
            return control.ToUpperInvariant();
        }

        internal static bool ValidControl(BindingDefinition row, string kind)
        {
            if (string.IsNullOrWhiteSpace(row.Control) || string.IsNullOrWhiteSpace(row.Device))
            { return false; }
            if (!string.IsNullOrEmpty(row.Group))
            {
                if (kind != "Vector2" || row.Part is not ("Up" or "Down" or "Left" or "Right"))
                { return false; }
                kind = "Button";
            }
            else if (!string.IsNullOrEmpty(row.Part))
            { return false; }
            if (row.Control.StartsWith("<", StringComparison.Ordinal))
            {
                if (!row.Control.StartsWith("<" + row.Device + ">/", StringComparison.Ordinal) ||
                    !Regex.IsMatch(row.Control, @"^<[A-Za-z0-9]+>/[A-Za-z0-9_]+(/[A-Za-z0-9_]+)*\z"))
                { return false; }
                if (row.Device is not ("Keyboard" or "Gamepad" or "Mouse" or "Touchscreen"))
                {
                    return row.Device is not ("Virtual" or "Gesture");
                }
                string name = row.Control.Substring(row.Control.IndexOf('/') + 1);
                row.Control = row.Device == "Keyboard" && name.Length == 1 && char.IsDigit(name[0]) ?
                    "Digit" + name : char.ToUpperInvariant(name[0]) + name.Substring(1);
            }
            return row.Device switch
            {
                "Keyboard" => kind == "Button" && Regex.IsMatch(row.Control,
                    @"^([A-Z]|Digit[0-9]|F([1-9]|1[0-2])|Space|Enter|Escape|Tab|Backspace|LeftShift|LeftCtrl|LeftAlt|UpArrow|DownArrow|LeftArrow|RightArrow)\z"),
                "Gamepad" => kind switch
                {
                    "Vector2" => row.Control is "LeftStick" or "RightStick" or "Dpad",
                    "Button" => row.Control is "ButtonSouth" or "ButtonEast" or "ButtonWest" or "ButtonNorth" or "Start" or "Select" or "LeftShoulder" or "RightShoulder",
                    "Axis" => row.Control is "LeftTrigger" or "RightTrigger",
                    _ => false
                },
                "Mouse" => kind switch
                {
                    "Button" => row.Control is "LeftButton" or "RightButton" or "MiddleButton",
                    "Vector2" => row.Control is "Delta" or "Position" or "Scroll",
                    "Pointer" => row.Control == "Pointer",
                    _ => false
                },
                "Touchscreen" => kind == "Pointer" && row.Control == "Pointer",
                "Gesture" => kind == "Gesture",
                "Virtual" => kind is "Vector2" or "Button" or "Axis",
                _ => false
            };
        }
    }
}
