using System;
using System.Collections.Generic;
using System.Linq;

namespace AiNative.Input
{
    [Serializable]
    public struct BindingOverride
    {
        public string BindingId;
        public string ActionId;
        public string Kind;
        public string Device;
        public string? Part;
        public string? Control;
        public bool Clear;
    }

    [Serializable]
    public sealed class InputPreferences
    {
        public int SchemaVersion = 1;
        public BindingOverride[] Overrides = Array.Empty<BindingOverride>();
    }

    /// <summary>只在配置变化时创建候选副本。加载磁盘和切换实际设备由宿主负责。</summary>
    public sealed class InputProfiles
    {
        private InputDocument _defaults;
        private InputDocument _effective;
        private InputDocument? _beforeTrial;
        private BindingOverride[] _preferences = Array.Empty<BindingOverride>();
        private Dictionary<string, string> _issues = new Dictionary<string, string>();

        public bool InTrial => _beforeTrial != null;
        public InputDocument Effective => _effective.Copy();
        public InputDocument Defaults => _defaults.Copy();
        public InputPreferences Save() => new InputPreferences { Overrides = (BindingOverride[])_preferences.Clone() };
        public string? Issue(string bindingId) => _issues.TryGetValue(bindingId, out string reason) ? reason : null;

        public InputProfiles(InputDocument defaults)
        {
            InputValidation.CheckDefaults(defaults);
            _defaults = defaults.Copy();
            _effective = _defaults.Copy();
        }

        public InputProfiles Copy()
        {
            var copy = new InputProfiles(_defaults) { _beforeTrial = _beforeTrial?.Copy() };
            copy.Load(Save());
            return copy;
        }

        public void Load(InputPreferences saved)
        {
            if (saved.SchemaVersion != 1 || saved.Overrides == null)
            { throw new FormatException("Unsupported binding profile."); }
            Replace(_defaults, (BindingOverride[])saved.Overrides.Clone());
        }

        public void Rebind(string bindingId, string control)
        {
            if (string.IsNullOrWhiteSpace(control))
            { throw new ArgumentException(nameof(control)); }
            Change(bindingId, control);
        }

        public void Clear(string bindingId) => Change(bindingId, null);

        private void Change(string id, string? control)
        {
            BindingDefinition row = _defaults.Bindings.Single(b => b.BindingId == id);
            var item = new BindingOverride
            {
                BindingId = id,
                ActionId = row.ActionId,
                Device = row.Device,
                Part = row.Part,
                Kind = _defaults.Actions.Single(a => a.Id == row.ActionId).Kind,
                Clear = control == null,
                Control = control
            };
            Replace(_defaults, _preferences.Where(p => p.BindingId != id).Append(item).ToArray(), true);
        }

        public void Reset(string? bindingId = null, string? actionId = null, string? device = null)
        {
            Replace(_defaults, _preferences.Where(p =>
                (bindingId != null && p.BindingId != bindingId) ||
                (actionId != null && p.ActionId != actionId) ||
                (device != null && p.Device != device)).ToArray());
        }

        /// <summary>试调多次仍保留第一次的起点。动作或符号改变要求重新生成代码。</summary>
        public void Reload(InputDocument candidate, bool trial = false)
        {
            InputValidation.CheckDefaults(candidate);
            if (candidate.Actions.Length != _defaults.Actions.Length ||
                _defaults.Actions.Any(a => !candidate.Actions.Any(b => a.Id == b.Id && a.Kind == b.Kind && a.Symbol == b.Symbol)))
            {
                throw new InvalidOperationException("Regenerate GameActions before changing actions.");
            }
            InputDocument original = _defaults;
            Replace(candidate.Copy(), _preferences);
            if (trial)
            { _beforeTrial ??= original; }
            else
            { _beforeTrial = null; }
        }

        public void Revert()
        {
            if (_beforeTrial == null)
            { throw new InvalidOperationException("No active input trial."); }
            Replace(_beforeTrial, _preferences);
            _beforeTrial = null;
        }

        private void Replace(InputDocument defaults, BindingOverride[] changes, bool strict = false)
        {
            var pending = new Dictionary<string, BindingOverride>();
            var issues = new Dictionary<string, string>();
            var actions = defaults.Actions.ToDictionary(a => a.Id);
            foreach (BindingOverride item in changes)
            {
                if (string.IsNullOrEmpty(item.BindingId) || !pending.TryAdd(item.BindingId, item))
                { throw new FormatException("Duplicate or empty binding id."); }
            }
            InputDocument next = defaults.Copy();
            for (int i = 0; i < next.Bindings.Length; i++)
            {
                ref BindingDefinition row = ref next.Bindings[i];
                if (!pending.TryGetValue(row.BindingId, out BindingOverride item))
                { continue; }
                pending.Remove(row.BindingId);
                BindingDefinition changed = row;
                changed.Control = item.Control ?? "";
                if (item.ActionId != row.ActionId || item.Device != row.Device || item.Kind != actions[row.ActionId].Kind ||
                    (item.Part ?? "") != (row.Part ?? "") || (!item.Clear && !InputValidation.ValidControl(changed, item.Kind)))
                {
                    issues.Add(row.BindingId, "IncompatibleBinding");
                    continue;
                }
                row.Control = item.Clear ? "" : changed.Control;
            }
            foreach (string missing in pending.Keys)
            { issues.Add(missing, "RemovedBinding"); }

            // 一个回退可能占用另一项改键，重复至没有冲突。每轮至少移除一个覆盖。
            while (true)
            {
                var collisions = next.Bindings.Select((row, index) => (row, index))
                    .Where(x => x.row.Control.Length != 0)
                    .GroupBy(x => (actions[x.row.ActionId].Context, x.row.Device, InputValidation.ControlId(x.row)))
                    .Where(g => g.Count() > 1).ToArray();
                if (collisions.Length == 0)
                { break; }
                foreach (var group in collisions)
                {
                    foreach (var (row, index) in group)
                    {
                        if (row.Control == defaults.Bindings[index].Control)
                        { continue; }
                        issues.Add(row.BindingId, "ControlConflict");
                        next.Bindings[index] = defaults.Bindings[index];
                    }
                }
            }
            if (strict)
            {
                foreach (var problem in issues)
                {
                    if (!_issues.ContainsKey(problem.Key) || changes[changes.Length - 1].BindingId == problem.Key)
                    { throw new BindingError(problem.Key, problem.Value); }
                }
            }
            next.Bindings = next.Bindings.Where(b => b.Control.Length != 0).ToArray();
            next.Parameters = next.Parameters.Where(p => next.Bindings.Any(b => b.ActionId == p.ActionId && b.Device == p.Device)).ToArray();
            _issues = issues;
            _effective = next;
            _defaults = defaults;
            _preferences = changes;
        }
    }
}
