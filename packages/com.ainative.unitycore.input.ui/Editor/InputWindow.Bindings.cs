using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AiNative.Input;
using UnityEditor;
using UnityEngine;

namespace AiNative.UnityCore.Input.UI.Editor
{
    public sealed partial class InputWindow
    {
        private InputDocument _baseline;
        private readonly Dictionary<string, string> _pending = new();
        private BindingPlan _plan;
        private string _root, _input;
        private readonly List<IDisposable> _blocks = new();
        private string _capture;
        private KeyCode _held;
        private bool _navigation;

        private async void SavePersonal()
        {
            var owner = _game;
            _status = "正在保存个人设置";
            try
            {
                bool saved = await owner.SavePreferences();
                if (this != null && owner == _game) { _status = saved ? "个人设置已保存" : "个人设置未保存，请重试"; }
            }
            catch (Exception error) { if (this != null && owner == _game) { _status = error.Message; } }
            if (this != null) { Repaint(); }
        }

        private void SetupEditor()
        {
            _root = Path.GetFullPath(Path.Combine(Application.dataPath, "../../../.."));
            string game = _game.Id.Substring(0, _game.Id.Length - ".input.v1".Length);
            _input = Path.Combine(_root, "examples/config", game, "Input");
            var profile = _game.Profiles;
            if (profile.InTrial) { profile.Revert(); }
            _baseline = profile.Defaults;
        }

        private void ResetEditor()
        {
            _pending.Clear();
            _plan = null;
            _baseline = null;
        }

        private void OnLostFocus() => ReleaseCapture();

        private void ReleaseCapture()
        {
            if (_capture == null) { return; }
            if (_game?.Events != null) { _game.Events.sendNavigationEvents = _navigation; }
            foreach (var scope in _blocks) { scope.Dispose(); }
            _blocks.Clear();
            _capture = null;
            _held = KeyCode.None;
        }

        private void Capture(string id)
        {
            GUI.FocusControl(null);
            _capture = id;
            _navigation = _game.Events.sendNavigationEvents;
            _game.Events.sendNavigationEvents = false;
            foreach (string context in _baseline.Actions.Select(a => a.Context).Distinct())
            { _blocks.Add(_game.UI.Block("Rebind", context, int.MaxValue)); }
        }

        private void CaptureEvent()
        {
            Event e = Event.current;
            if (e.type == EventType.KeyDown && e.keyCode != KeyCode.None)
            {
                if (_held == KeyCode.None) { _held = e.keyCode; }
                e.Use();
            }
            else if (e.type == EventType.KeyUp && _held != KeyCode.None && e.keyCode == _held)
            {
                string key = _held switch
                {
                    KeyCode.Return => "Enter",
                    KeyCode.LeftControl => "LeftCtrl",
                    _ => _held.ToString().Replace("Alpha", "Digit")
                };
                Edit(_capture, key);
                e.Use();
                ReleaseCapture();
            }
        }

        private void Edit(string id, string control)
        {
            _plan = null;
            if (control == _baseline.Bindings.Single(b => b.BindingId == id).Control) { _pending.Remove(id); }
            else { _pending[id] = control; }
        }

        private void Personal(Action<InputProfiles> change)
        {
            Run(() =>
            {
                var profile = _game.Profiles;
                change(profile);
                _game.ApplyEdit(profile);
                _plan = null;
                _status = "已更改本次运行的个人设置。点击保存个人设置才会持久化。";
            });
        }

        private void Bindings()
        {
            if (_game.Agent != null || _playback != null)
            { ReleaseCapture(); EditorGUILayout.HelpBox("请先结束 Agent 会话或设备播放。", MessageType.Info); return; }
            if (_capture != null)
            {
                CaptureEvent();
                EditorGUILayout.HelpBox($"正在录入 {_capture}，按键再松开。切换窗口取消。", MessageType.Info);
                if (GUILayout.Button("取消录入")) { ReleaseCapture(); }
                return;
            }
            var profiles = _game.Profiles;
            var defaults = profiles.Defaults.Bindings.ToDictionary(b => b.BindingId);
            var personal = profiles.Save().Overrides.ToDictionary(b => b.BindingId);
            var active = profiles.Effective.Bindings.ToDictionary(b => b.BindingId);
            EditorGUILayout.HelpBox("文本框填写备选控件。个人改键使用本行备选值。下方 Excel 操作使用全部备选值，个人设置单独保存。", MessageType.Info);
            foreach (var row in _baseline.Bindings)
            {
                string id = row.BindingId;
                string context = _baseline.Actions.Single(a => a.Id == row.ActionId).Context;
                string current = active.TryGetValue(id, out var bound) ? bound.Control : "无";
                string own = personal.TryGetValue(id, out var saved) ? (saved.Clear ? "已清空" : saved.Control) : "无";
                EditorGUILayout.LabelField($"{context} / {row.ActionId}    {id}  ({row.Device})", EditorStyles.boldLabel);
                EditorGUILayout.LabelField($"原始 {row.Control}   当前默认 {defaults[id].Control}   个人 {own}   生效 {current}   {profiles.Issue(id)}");
                if (!GameInput.Editable(_baseline, row)) { continue; }
                using var line = new EditorGUILayout.HorizontalScope();
                string control = _pending.TryGetValue(id, out var draft) ? draft : row.Control;
                string value = EditorGUILayout.TextField(control, GUILayout.MinWidth(84));
                if (control != value) { Edit(id, value); }
                if (row.Device == "Keyboard" && GUILayout.Button("录入")) { Capture(id); }
                if (GUILayout.Button("个人改键")) { Personal(p => p.Rebind(id, value)); }
                if (GUILayout.Button("清空")) { Personal(p => p.Clear(id)); }
                if (GUILayout.Button("恢复")) { Personal(p => p.Reset(id)); }
            }
            foreach (string id in personal.Keys.Where(id => !defaults.ContainsKey(id)))
            { EditorGUILayout.HelpBox(id + " " + profiles.Issue(id), MessageType.Warning); }
            using (new EditorGUILayout.HorizontalScope())
            {
                if (GUILayout.Button("恢复全部个人设置")) { Personal(p => p.Reset()); }
                if (GUILayout.Button("保存个人设置")) { SavePersonal(); }
                if (profiles.InTrial && GUILayout.Button("回退默认值试调"))
                {
                    Run(() =>
                    {
                        profiles.Revert();
                        _game.ApplyEdit(profiles);
                        _plan = null;
                        _status = "已回退到首次试调前的默认值";
                    });
                }
            }
            EditorGUILayout.LabelField($"默认值草稿   {_pending.Count} 项", EditorStyles.boldLabel);
            EditorGUI.BeginChangeCheck();
            _root = EditorGUILayout.TextField("仓库根目录", _root);
            _input = EditorGUILayout.TextField("输入源目录", _input);
            if (EditorGUI.EndChangeCheck()) { _plan = null; }
            if (_pending.Count == 0) { return; }
            var candidate = _baseline.Copy();
            for (int i = 0; i < candidate.Bindings.Length; i++)
            {
                ref var row = ref candidate.Bindings[i];
                if (_pending.TryGetValue(row.BindingId, out string value)) { row.Control = value; }
            }
            var trial = profiles.Copy();
            try { trial.Reload(candidate, true); }
            catch (BindingError error)
            {
                EditorGUILayout.HelpBox($"{error.Key}   {error.Message}", MessageType.Error);
                return;
            }
            var proposed = trial.Effective.Bindings.ToDictionary(b => b.BindingId);
            foreach (var row in candidate.Bindings)
            {
                string id = row.BindingId;
                string next = proposed.TryGetValue(id, out var bound) ? bound.Control : "无";
                string current = active.TryGetValue(id, out var was) ? was.Control : "无";
                if (_pending.ContainsKey(id) || next != current)
                { EditorGUILayout.LabelField($"{id}  默认 {row.Control}   实际 {current} → {next}   {trial.Issue(id)}"); }
            }
            var request = new BindingRequest { changes = _pending.OrderBy(p => p.Key, StringComparer.Ordinal)
                .Select(p => new BindingChange { bindingId = p.Key, control = p.Value }).ToArray() };
            using (new EditorGUILayout.HorizontalScope())
            {
                if (GUILayout.Button("临时试调")) { Run(() => { _game.ApplyEdit(trial); _status = "已临时应用，未修改源文件"; }); }
                if (GUILayout.Button("预览 Excel 差异")) { Run(() => Preview(request)); }
                if (GUILayout.Button("清除草稿")) { _pending.Clear(); _plan = null; }
            }
            if (_plan == null) { return; }
            string diff = _plan.source + "\n" + string.Join("\n", _plan.changes.Select(c =>
                $"{c.cell}   {_plan.table}[{c.bindingId}].{_plan.field}   {c.previous} → {c.control}"));
            EditorGUILayout.HelpBox(diff, MessageType.Warning);
            if (GUILayout.Button("确认写回并重建…") && EditorUtility.DisplayDialog("修改 Excel 默认绑定", diff, "写回并重建", "取消"))
            { Run(() => Apply(request)); }
        }

        private void Preview(BindingRequest request)
        {
            _plan = null;
            BindingPlan plan = BindingCompiler.Run(_root, _input, request);
            if (plan.version != _baseline.Version)
            { throw new InvalidOperationException("源版本和运行版本不同。请重新准备项目并载入最新输入表。"); }
            var next = _game.Profiles;
            next.Reload(plan.Document);
            _game.ValidateEdit(next);
            _plan = plan;
        }

        private void Apply(BindingRequest request)
        {
            string token = _plan.token;
            _plan = null;
            string target = Path.Combine(Application.dataPath, "Resources/AiNativeInput.json");
            string original = File.ReadAllText(target);
            if (JsonUtility.FromJson<InputDocument>(original).Version != _baseline.Version)
            { throw new InvalidOperationException("Resources 中的输入版本已改变，请重新载入。"); }
            BindingPlan applied = BindingCompiler.Run(_root, _input, request, token);
            var next = _game.Profiles;
            next.Reload(applied.Document);
            try
            {
                BindingCompiler.Install(target, original, applied.Json, () => _game.ApplyEdit(next));
                _baseline = next.Defaults;
                _pending.Clear();
                AssetDatabase.ImportAsset("Assets/Resources/AiNativeInput.json");
                _status = "Excel 已写回，新版本 " + _baseline.Version;
            }
            catch (Exception error)
            { throw new InvalidOperationException("Excel 已验证并写回，请重新准备项目。 " + error.Message); }
        }
    }
}
