using System;
using System.Linq;
using System.Collections.Generic;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine;

namespace AiNative.Unity.Localization.Editor
{
    public sealed partial class LocalizationWindow
    {
        private string _profile = "dev", _reviewGame;
        private int _budget = 10000, _calls = 10;
        private bool _showReview;
        private Candidate[] _translations = Array.Empty<Candidate>();
        private TranslationRequest _paused;
        private readonly HashSet<string> _received = new();

        private async Task FetchTranslations()
        {
            var report = await TranslationTools.Send(_source, new TranslationRequest { op = "query" });
            _reviewGame = report.game;
            _translations = report.items;
        }

        private void DrawReview()
        {
            _showReview = EditorGUILayout.Foldout(_showReview, "翻译、模型与审核");
            if (!_showReview) { return; }
            if (_pending.Count > 0)
            {
                EditorGUILayout.HelpBox("先保存或放弃文案草稿。", MessageType.Info);
                return;
            }
            _profile = EditorGUILayout.TextField("模型配置名", _profile);
            _budget = EditorGUILayout.IntField("预算（百万分之一美元）", _budget);
            _calls = EditorGUILayout.IntField("调用上限", _calls);
            if (_paused != null && GUILayout.Button("继续已暂停任务（下一步）"))
            { Execute(() => Advance(_paused)); }
            using (new EditorGUILayout.HorizontalScope())
            {
                if (GUILayout.Button("读取译文 / 放弃候选")) { Execute(FetchTranslations); }
                using var disabled = new EditorGUI.DisabledScope(!_translations.Any(t => t.Selected));
                if (GUILayout.Button("估价并翻译")) { Execute(() => Estimate("translate")); }
                if (GUILayout.Button("原表语义复核")) { Execute(() => Estimate("review")); }
                if (GUILayout.Button("选中项试调")) { Execute(() => Review("preview")); }
                if (GUILayout.Button("核对差异")) { Execute(() => Review("diff")); }
            }
            foreach (var row in _translations)
            {
                if (_query.Length > 0 && !new[] { row.id, row.source, row.@base }.Any(s =>
                    s.IndexOf(_query, StringComparison.OrdinalIgnoreCase) >= 0)) { continue; }
                using var box = new EditorGUILayout.VerticalScope(EditorStyles.helpBox);
                string flag = row.locked ? "锁定" : row.stale ? "需复核" : row.review;
                row.Selected = EditorGUILayout.ToggleLeft($"{row.id} / {row.language}  {flag}  {row.location}", row.Selected);
                EditorGUILayout.LabelField(row.source + " → " + row.@base, EditorStyles.wordWrappedLabel);
                EditorGUILayout.LabelField(string.Join(", ", row.quality.errors.Concat(row.quality.warnings)));
                using (new EditorGUI.DisabledScope(row.locked))
                {
                    string edited = EditorGUILayout.TextField("候选", row.text);
                    if (edited != row.text) { row.text = edited; row.origin = "Human"; }
                    if (!string.IsNullOrEmpty(row.memory) && GUILayout.Button("采用记忆 " + row.memory))
                    { row.text = row.memory; row.origin = "Memory"; }
                    row.reason = EditorGUILayout.TextField("原因", row.reason ?? "");
                }
                if (GUILayout.Button(row.locked ? "解锁" : "锁定"))
                { Execute(() => Review("diff", row)); }
            }
        }

        private async Task Review(string op, Candidate toggle = null)
        {
            var rows = toggle == null ? _translations.Where(r => r.Selected).ToArray() : new[] { toggle };
            if (toggle != null) { toggle.action = toggle.locked ? "unlock" : "lock"; }
            try
            {
                var request = new TranslationRequest { op = op, game = _reviewGame, items = rows };
                long ticket = op == "preview" ? LocalizationReload.BeginTrial() : 0;
                var result = await TranslationTools.Send(_source, request);
                _message = string.Join("\n", result.conflicts.Select(c => $"{c.id} {c.conflict} 原 {c.@base} 现 {c.current} 候选 {c.text}")
                    .Concat(result.invalid.Select(c => c.id + " " + string.Join(", ", c.quality.errors))));
                if (op == "preview") { await LocalizationReload.Publish(result.catalog, true, ticket); return; }
                if (result.changes.Length == 0 || this == null) { return; }
                string diff = string.Join("\n", result.changes.Select(c => toggle == null
                    ? $"{c.id}/{c.language} {c.current} → {c.text} {string.Join(", ", c.quality.warnings)}"
                    : $"{toggle.id}/{toggle.language} {toggle.action}"));
                if (!EditorUtility.DisplayDialog("确认仅提交以下有效项", diff + "\n" + _message, "通过", "取消")) { return; }
                request.op = "apply";
                request.revision = result.revision;
                request.confirm = true;
                var applied = await TranslationTools.Send(_source, request);
                var drafts = _translations;
                await Read();
                await FetchTranslations();
                _translations = TranslationTools.KeepDrafts(drafts, _translations,
                    toggle == null ? applied.changes : Array.Empty<Candidate>());
            }
            finally { if (toggle != null) { toggle.action = "approve"; } }
        }

        private async Task Estimate(string mode, string label = null)
        {
            var request = new TranslationRequest
            {
                op = "estimate", profile = _profile, mode = mode, language = _snapshot.source,
                label = label, tasks = _translations.Where(t => t.Selected).Select(t => t.task).ToArray(),
                budget = _budget, maxCalls = _calls
            };
            var report = await TranslationTools.Send(_source, request, true);
            string cost = report.known ? report.estimated + "（百万分之一美元）" : "未知，请先将金额预算设为 0，仅用调用上限";
            if (mode != "name" && report.items.Any(t => !_translations.Any(current =>
                current.task == t.task && current.version == t.version && current.@base == t.@base)))
            { throw new InvalidOperationException("Excel 已变化，请重新读取译文。"); }
            string scope = string.Join("\n", report.scope);
            string info = $"{report.url}\n{report.model} 首轮 {report.planned} 项，估计 {cost}，最多 {_calls} 次。" +
                "\n将发送所列原文、参数与适用术语等上下文。语义复核包括译文。\n" + scope;
            if (this == null || !EditorUtility.DisplayDialog(report.external ? "允许外发这些文案？" : "确认本机任务",
                info, "确认并运行一步", "取消")) { return; }
            request.revision = report.revision;
            request.authorizeExternal = report.external;
            request.allowUnpriced = !report.known;
            request.confirm = true;
            _received.Clear();
            await Advance(request);
        }

        private async Task Advance(TranslationRequest request)
        {
            request.op = "resume";
            var result = await TranslationTools.Send(_source, request, true);
            _paused = result.status == "paused" ? request : null;
            _message = $"{result.status}  {result.calls} 次，已计 {result.spent}（百万分之一美元）";
            foreach (var item in result.items)
            {
                if (item.status == "pending") { continue; }
                _message += $"\n{item.id} {item.status} {item.reason} {item.text}";
                if (item.status != "ready") { continue; }
                if (request.mode == "name") { _newKey = item.text; }
                if (request.mode != "translate" || !_received.Add(item.task)) { continue; }
                var current = _translations.FirstOrDefault(row => row.task == item.task);
                if (current == null || current.version != item.version || current.@base != item.@base) { continue; }
                if (current.text != current.@base && current.origin == "Human")
                { _message += "（已保留人工修改）"; continue; }
                current.origin = item.origin;
                current.text = item.text;
            }
        }
    }
}
