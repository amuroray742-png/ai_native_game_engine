#nullable enable
using System.Collections.Generic;
using AiNative.Input;
using UnityEngine.InputSystem;

namespace AiNative.Unity.Input
{
    /// <summary>玩法与 uGUI 各有动作映射，按同一 BindingId 覆盖路径。清空时保留原槽位供恢复。</summary>
    public sealed class BindingPaths
    {
        private readonly Dictionary<string, (InputAction Action, int Index)> _slots = new();

        public void Add(InputAction action, BindingDefinition row, BindingDefinition[] rows)
        {
            if (string.IsNullOrEmpty(row.Group))
            {
                action.AddBinding(DeviceInput.ControlPath(row));
                _slots.Add(row.BindingId, (action, action.bindings.Count - 1));
                return;
            }
            var composite = action.AddCompositeBinding("2DVector");
            foreach (BindingDefinition part in rows)
            {
                if (part.Group != row.Group) { continue; }
                composite.With(part.Part, DeviceInput.ControlPath(part));
                _slots.Add(part.BindingId, (action, action.bindings.Count - 1));
            }
        }

        public HashSet<InputAction> Apply(InputDocument effective)
        {
            var changed = new HashSet<InputAction>();
            var paths = new Dictionary<string, string>();
            foreach (BindingDefinition row in effective.Bindings)
            {
                if (_slots.ContainsKey(row.BindingId)) { paths.Add(row.BindingId, DeviceInput.ControlPath(row)); }
            }
            foreach (var slot in _slots)
            {
                var (action, index) = slot.Value;
                string path = paths.TryGetValue(slot.Key, out string value) ? value : "";
                if (action.bindings[index].effectivePath == path) { continue; }
                action.ApplyBindingOverride(index, path);
                changed.Add(action);
            }
            return changed;
        }
    }
}
