#nullable enable
using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using AiNative.Hosting;
using UnityEditor;
using UnityEngine;

namespace AiNative.Unity.Editor
{
    public sealed class TrialWindow : EditorWindow
    {
        private MonoBehaviour? _host;
        private MatchTrials? _selected;
        private int _value;
        private JsonElement? _preview;
        private bool _canApply;
        private string _report = "";

        [MenuItem("AI Native/Config/局中试调")]
        private static void Open() => GetWindow<TrialWindow>("局中试调");

        private void OnInspectorUpdate() => Repaint();

        private void OnGUI()
        {
            _host = (MonoBehaviour)EditorGUILayout.ObjectField("单机对局宿主", _host, typeof(MonoBehaviour), true);
            var controls = Application.isPlaying && _host != null ? (_host as ITrialTarget)?.TrialControls : null;
            if (controls == null)
            {
                EditorGUILayout.HelpBox("进入单机对局，拖入 GridGameBootstrap 或 SandboxFrontend。", MessageType.Info);
                _selected = null;
                return;
            }
            if (_selected != controls.Active)
            {
                _selected = controls.Active;
                _value = _selected?.Value ?? 0;
                _preview = null;
                _report = "";
            }
            try
            {
                if (_selected == null)
                {
                    if (GUILayout.Button("保存当前位置并暂停"))
                    {
                        controls.Begin();
                        EditorApplication.isPaused = true;
                    }
                }
                else { ShowTrial(controls, _selected); }
                if (GUILayout.Button("复验导出的记录"))
                {
                    string path = EditorUtility.OpenFilePanel("复验试调记录", "", "json");
                    if (path.Length != 0)
                    {
                        controls.Verify(JsonData.Parse(File.ReadAllBytes(path)));
                        _report = "所有分段均已复现。";
                    }
                }
            }
            catch (ProtocolException error) { _report = error.Code + "  " + error.Path; }
            catch (Exception error) { _report = error.Message; }
            EditorGUILayout.HelpBox(_report, MessageType.Info);
        }

        private void Preview(MatchTrials trial, JsonElement next)
        {
            _preview = next;
            _canApply = false;
            var changes = trial.Original.Configuration.EnumerateObject()
                .Where(p => JsonData.Hash(p.Value) != JsonData.Hash(next.GetProperty(p.Name)))
                .Select(p => p.Name + "  " + p.Value + " → " + next.GetProperty(p.Name));
            _report = string.Join("\n", changes);
            try
            {
                trial.Validate(next);
                _canApply = _report.Length != 0;
                _report += _canApply ? "\n可以试调。" : "与检查点相同。";
            }
            catch (ProtocolException error) when (error.Code == "RestartRequired")
            {
                _report += "\n包含不可试调字段，整批仅下局生效。";
            }
        }

        private void ShowTrial(TrialControls controls, MatchTrials trial)
        {
            long tick = trial.Original.Runtime.Tick;
            string hash = trial.Original.Json.GetProperty("configHash").GetString()!;
            EditorGUILayout.LabelField("检查点 / 当前步", tick + " / " + trial.Tick);
            EditorGUILayout.LabelField("当前配置摘要", trial.ConfigHash);
            if (controls.NextConfiguration != null && GUILayout.Button("检查已重载的下局配置"))
            {
                _preview = null;
                Preview(trial, controls.NextConfiguration());
            }
            if (_preview.HasValue)
            {
                if (GUILayout.Button("切换到手动输入")) { _preview = null; _report = ""; }
            }
            else
            {
                _value = EditorGUILayout.IntField(trial.Field + "（当前 " + trial.Value + "）", _value);
            }
            using (new EditorGUI.DisabledScope(_preview.HasValue && !_canApply))
            {
                if (GUILayout.Button("从检查点试调"))
                {
                    if (_preview.HasValue && JsonData.Hash(_preview.Value) != JsonData.Hash(controls.NextConfiguration!()))
                    {
                        _canApply = false;
                        throw new InvalidOperationException("下局配置已经改变，请重新检查。");
                    }
                    controls.Switch(tick, hash, _preview ?? trial.WithValue(_value));
                    _report = "已切换。使用编辑器的暂停按钮继续试玩。";
                }
            }
            if (GUILayout.Button("回到试调前"))
            {
                controls.Switch(trial.Tick, trial.ConfigHash, null);
                EditorApplication.isPaused = true;
                _report = "已恢复原局面，可更换参数再次试调。";
            }
            if (GUILayout.Button("导出差异与分段回放"))
            {
                string path = EditorUtility.SaveFilePanel("导出试调记录", "", "trials", "json");
                if (path.Length != 0)
                {
                    var record = trial.Export();
                    File.WriteAllText(path, record.GetRawText());
                    _report = "已导出 " + path;
                }
            }
            if (GUILayout.Button("结束记录并保留当前局面") &&
                EditorUtility.DisplayDialog("结束试调", "尚未导出的分段将被清除。", "结束", "取消"))
            {
                controls.End();
            }
        }
    }
}
