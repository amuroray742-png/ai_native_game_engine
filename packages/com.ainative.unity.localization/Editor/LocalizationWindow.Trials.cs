using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine;

namespace AiNative.Unity.Localization.Editor
{
    public sealed partial class LocalizationWindow
    {
        [Serializable]
        private class TrialCell
        {
            public string id, language, value, latest, reason;
            public string @base;
        }

        [Serializable]
        private class TrialRequest
        {
            public string op, name, revision, restoreKey, restoreLanguage;
            public TrialCell[] changes;
        }

        [Serializable]
        private class TrialResult
        {
            public bool ok;
            public string error, catalog, revision;
            public TrialCell[] changes, conflicts;
            public string[] names;
        }

        private string _trialName = "Draft";
        private bool _showTrials;
        private string _restoreKey = "";
        private int _restoreColumn;

        private void DrawTrials()
        {
            _showTrials = EditorGUILayout.Foldout(_showTrials, "试调和历史  " + LocalizationReload.Status);
            if (!_showTrials) { return; }
            _trialName = EditorGUILayout.TextField("方案或检查点", _trialName);
            using (new EditorGUILayout.HorizontalScope())
            {
                _restoreKey = EditorGUILayout.TextField("仅恢复指定键", _restoreKey);
                _restoreColumn = EditorGUILayout.Popup(Math.Min(_restoreColumn, _snapshot.languages.Length - 1), _snapshot.languages);
                if (_restoreKey.Length > 0 && GUILayout.Button("预览恢复"))
                { Execute(() => Trial("diff", restore: true)); }
            }
            using (new EditorGUILayout.HorizontalScope())
            {
                if (GUILayout.Button("保存草稿方案")) { Execute(() => Trial("save")); }
                if (GUILayout.Button("记录当前 Excel")) { Execute(() => Trial("checkpoint")); }
                if (GUILayout.Button("列出名称")) { Execute(() => Trial("list")); }
                if (GUILayout.Button("试调")) { Execute(() => Trial("trial")); }
                if (GUILayout.Button("停止试调")) { LocalizationReload.EndTrial(); }
                if (GUILayout.Button("合并预览")) { Execute(() => Trial("diff")); }
            }
        }

        private async Task Trial(string op, string revision = null, bool restore = false)
        {
            if (op == "save" && (_pending.Count == 0 || _pending.Any(row => row.delete || row.cells.Length == 0)))
            { throw new InvalidOperationException("试调仅支持已存在键的文字修改。"); }
            if (op == "trial" && (!EditorApplication.isPlaying || _source != LocalizationTools.DefaultSource))
            { throw new InvalidOperationException("请在当前游戏 Play 中使用试调。"); }
            var request = new TrialRequest { op = op, name = _trialName, revision = revision };
            if (restore)
            {
                request.restoreKey = _restoreKey;
                request.restoreLanguage = _snapshot.languages[_restoreColumn];
            }
            if (op == "save")
            {
                request.revision = _snapshot.revision;
                request.changes = _pending.SelectMany(row => row.words.Select((value, i) =>
                    new TrialCell { id = row.id, language = _snapshot.languages[i], value = value })).ToArray();
            }
            string cache = Path.Combine(LocalizationTools.Project, "Library/AiNativeLocalization");
            long ticket = op == "trial" ? LocalizationReload.BeginTrial() : 0;
            string json = await LocalizationTools.Run(LocalizationTools.Repository, "localization_trial.py",
                "--root " + LocalizationTools.Quote(_source) + " --cache " + LocalizationTools.Quote(cache),
                JsonUtility.ToJson(request));
            var result = JsonUtility.FromJson<TrialResult>(json);
            if (!result.ok) { throw new InvalidOperationException(result.error); }
            if (op == "list") { _message = string.Join(", ", result.names); return; }
            if (op == "trial") { await LocalizationReload.Publish(result.catalog, true, ticket); }
            _message = op + " " + _trialName;
            foreach (var cell in result.conflicts ?? Array.Empty<TrialCell>())
            { _message += $"\n{cell.id}/{cell.language} {cell.reason} 原值 {cell.@base} 当前 {cell.latest} 候选 {cell.value}"; }
            if (op != "diff") { return; }
            string diff = string.Join("\n", result.changes.Select(c => $"{c.id}/{c.language} {c.latest} → {c.value}"));
            if (diff.Length > 0 && EditorUtility.DisplayDialog(restore ? "恢复指定的历史单元格" : "仅写入无冲突项", _message + "\n" + diff, "确认", "取消"))
            { await Trial("apply", result.revision, restore); }
        }
    }
}
