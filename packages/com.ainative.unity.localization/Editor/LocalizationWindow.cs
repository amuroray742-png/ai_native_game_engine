using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine;

namespace AiNative.Unity.Localization.Editor
{
    public sealed partial class LocalizationWindow : EditorWindow
    {
        private string _source, _query = "", _newKey = "", _message = "";
        private int _book;
        private bool _busy, _unused, _missing;
        private Vector2 _scroll;
        private EditorResult _snapshot;
        private EditorRow _selected;
        private EditorRow[] _undo;
        private string _undoRevision;
        private readonly List<EditorRow> _pending = new();
        private readonly List<BindingCandidate> _migration = new();

        [MenuItem("AI Native/Localization/Manage")]
        public static void Open() => GetWindow<LocalizationWindow>("本地化");

        private void OnEnable()
        {
            _source ??= LocalizationTools.DefaultSource;
            LocalizationReload.Reloaded += OnReloaded;
        }

        private void OnReloaded()
        {
            if (_snapshot != null && !_busy && _pending.Count == 0 && _source == LocalizationTools.DefaultSource)
            { Execute(Read); }
            Repaint();
        }

        private void OnDisable() => LocalizationReload.Reloaded -= OnReloaded;

        private async void Execute(Func<Task> work)
        {
            if (_busy) { return; }
            _busy = true;
            _message = "";
            try { await work(); }
            catch (Exception error) { _message = error.Message; }
            finally { _busy = false; if (this != null) { Repaint(); } }
        }

        private Task<EditorResult> Send(string op, EditorRow[] rows = null, string plan = null) =>
            LocalizationTools.Send(_source, new EditorRequest { op = op, revision = _snapshot?.revision, rows = rows, plan = plan });

        private async Task Read()
        {
            var result = await Send("list");
            _snapshot = result;
            _pending.Clear();
            _migration.Clear();
            _selected = null;
            _book = 0;
        }

        private async Task Save(EditorRow[] changes)
        {
            CheckLiveBindings(changes);
            var preview = await Send("preview", changes);
            if (this == null || !EditorUtility.DisplayDialog("核对工作簿差异", preview.diff, "写入 Excel", "保留草稿")) { return; }
            CheckLiveBindings(changes);
            var saved = await Send("apply", plan: preview.plan);
            _undo = saved.undo;
            _undoRevision = saved.revision;
            await Read();
            _message = "写入完成。新增、删除或变更参数后请退出 Play 再生成接口。";
        }

        public static void CheckLiveBindings(IEnumerable<EditorRow> changes)
        {
            var removed = new HashSet<string>(changes.Where(row => row.delete).Select(row => row.id));
            if (removed.Count == 0) { return; }
            foreach (var binding in Resources.FindObjectsOfTypeAll<MonoBehaviour>())
            {
                if (binding == null || !binding.gameObject.scene.IsValid() ||
                    (binding is not LocalizedLabel && binding.GetType().FullName != "AiNative.Unity.Localization.TMP.LocalizedTmp"))
                { continue; }
                string key = new SerializedObject(binding).FindProperty("Key").stringValue;
                if (removed.Contains(key))
                { throw new InvalidOperationException(key + " 仍由打开的界面引用 " + binding.name); }
            }
        }

        private void OnGUI()
        {
            using var disabled = new EditorGUI.DisabledScope(_busy);
            using (new EditorGUILayout.HorizontalScope())
            {
                using (new EditorGUI.DisabledScope(_pending.Count > 0))
                {
                    string folder = EditorGUILayout.TextField("Excel 目录", _source);
                    if (folder != _source) { _source = folder; _snapshot = null; _undo = null; _translations = Array.Empty<Candidate>(); _paused = null; }
                }
                if (GUILayout.Button("读取", GUILayout.Width(60)) &&
                    (_pending.Count == 0 || EditorUtility.DisplayDialog("重新读取", "放弃未保存文案？", "放弃", "取消")))
                { Execute(Read); }
            }
            if (_busy || _message.Length > 0) { EditorGUILayout.HelpBox(_busy ? "校验中…" : _message, MessageType.Info); }
            if (_snapshot == null) { return; }
            int total = _snapshot.rows.Length * _snapshot.languages.Length;
            int missing = _snapshot.rows.Sum(r => r.words.Count(string.IsNullOrWhiteSpace));
            EditorGUILayout.LabelField($"已译 {total - missing}/{total}　 未找到的引用 {string.Join(", ", _snapshot.missingKeys)}");
            using (new EditorGUILayout.HorizontalScope())
            {
                _query = EditorGUILayout.TextField("键、译文、分类或用途", _query);
                _unused = GUILayout.Toggle(_unused, "未见引用");
                _missing = GUILayout.Toggle(_missing, "缺译");
            }
            using (var list = new EditorGUILayout.ScrollViewScope(_scroll))
            {
                _scroll = list.scrollPosition;
                DrawChanges();
                DrawTrials();
                DrawReview();
                if (_selected != null) { DrawRow(_selected); }
                DrawMigration();
                foreach (var row in _snapshot.rows.Concat(_pending).Distinct())
                {
                    if (_unused && row.refs.Length > 0 || _missing && !row.words.Any(string.IsNullOrWhiteSpace)) { continue; }
                    if (!Matches(row, _query)) { continue; }
                    string label = (_pending.Contains(row) ? "* " : "") + row.id + "   " + row.words.FirstOrDefault();
                    if (GUILayout.Button(label, EditorStyles.linkLabel)) { _selected = row; }
                }
            }
        }

        public static bool Matches(EditorRow row, string search) =>
            row.words.Concat(new[] { row.id, row.category, row.usage, row.table })
                .Any(word => word != null && word.IndexOf(search, StringComparison.OrdinalIgnoreCase) >= 0);

        private void DrawChanges()
        {
            using (new EditorGUILayout.HorizontalScope())
            {
                _book = EditorGUILayout.Popup(_book, _snapshot.books);
                _newKey = EditorGUILayout.TextField(_newKey);
                if (GUILayout.Button("新建键") && !string.IsNullOrWhiteSpace(_newKey))
                {
                    if (_snapshot.rows.Concat(_pending).Any(row => row.id == _newKey))
                    { _message = "键已存在"; return; }
                    _selected = new EditorRow { id = _newKey, table = _snapshot.books[_book],
                        words = _snapshot.languages.Select(_ => "").ToArray(), refs = Array.Empty<string>(),
                        cells = Array.Empty<string>(), parameters = Array.Empty<string>() };
                    _pending.Add(_selected);
                    _newKey = "";
                }
                using (new EditorGUI.DisabledScope(_pending.Count == 0))
                {
                    if (GUILayout.Button($"预览并写回 {_pending.Count} 项")) { Execute(() => Save(_pending.ToArray())); }
                }
                using (new EditorGUI.DisabledScope(_pending.Count != 0 || _undo == null || _undoRevision != _snapshot.revision))
                {
                    if (GUILayout.Button("撤销上批写回")) { Execute(() => Save(_undo)); }
                }
            }
        }

        private void DrawRow(EditorRow row)
        {
            EditorGUILayout.LabelField(row.id + " · " + row.table, EditorStyles.boldLabel);
            EditorGUI.BeginChangeCheck();
            for (int i = 0; i < row.words.Length; i++)
            {
                string cell = i < row.cells.Length ? row.cells[i] : "";
                using var line = new EditorGUILayout.HorizontalScope();
                if (GUILayout.Button(_snapshot.languages[i] + " " + cell, GUILayout.Width(235)) && cell.Length > 0)
                { EditorUtility.RevealInFinder(Path.Combine(_source, cell.Split('/')[0])); }
                row.words[i] = EditorGUILayout.TextArea(row.words[i] ?? "", GUILayout.MinHeight(30));
                if (EditorApplication.isPlaying && _source == LocalizationTools.DefaultSource && cell.Length > 0 &&
                    GUILayout.Button("试调此格", GUILayout.Width(80)))
                {
                    try { LocalizationReload.TrialCell(row.id, _snapshot.languages[i], row.words[i]); }
                    catch (Exception error) { _message = error.Message; }
                }
            }
            if (_snapshot.rows.Contains(row)) { row.delete = EditorGUILayout.Toggle("删除该键", row.delete); }
            if (EditorGUI.EndChangeCheck() && !_pending.Contains(row)) { _pending.Add(row); }
            EditorGUILayout.LabelField("参数建议", string.Join(", ", row.parameters));
            foreach (string reference in row.refs)
            {
                if (GUILayout.Button(reference, EditorStyles.linkLabel) && reference.StartsWith("Assets/"))
                {
                    int hash = reference.LastIndexOf('#');
                    var asset = AssetDatabase.LoadMainAssetAtPath(reference.Substring(0, hash));
                    if (asset != null) { AssetDatabase.OpenAsset(asset, int.Parse(reference.Substring(hash + 1))); }
                }
            }
        }

        private void DrawMigration()
        {
            if (_pending.Count != 0)
            {
                _migration.Clear();
                EditorGUILayout.HelpBox("先保存或放弃草稿，再按已发布文字扫描绑定。", MessageType.Info);
                return;
            }
            using (new EditorGUILayout.HorizontalScope())
            {
                if (GUILayout.Button("扫描选中窗口或预制体") && Selection.activeGameObject != null)
                {
                    _migration.Clear();
                    _migration.AddRange(BindingMigration.Scan(Selection.activeGameObject, _snapshot.rows));
                }
                if (GUILayout.Button("多语言预览") && Selection.activeGameObject != null)
                { LocalizationPreview.Open(Selection.activeGameObject, _snapshot); }
            }
            if (_migration.Count == 0) { return; }
            foreach (var item in _migration)
            {
                using var line = new EditorGUILayout.HorizontalScope();
                EditorGUILayout.LabelField(item.Location + " · " + item.Original);
                var keys = new[] { "" }.Concat(item.Options).ToArray();
                item.Key = keys[EditorGUILayout.Popup(Math.Max(0, Array.IndexOf(keys, item.Key)), keys)];
                if (item.Options.Length == 0 && GUILayout.Button("AI 命名"))
                { Execute(() => Estimate("name", item.Original)); }
                if (item.Options.Length == 0 && GUILayout.Button("填入新键"))
                { _newKey = item.Label.name; _message = "新建并写回该键的各语言译文后重新扫描"; }
            }
            int count = _migration.Count(item => item.Key.Length > 0);
            if (count > 0 && GUILayout.Button($"绑定 {count} 个控件") &&
                EditorUtility.DisplayDialog("核对绑定", string.Join("\n", _migration.Where(c => c.Key.Length > 0)
                    .Select(c => c.Location + " → " + c.Key)), "绑定", "取消"))
            {
                _message = "已绑定 " + BindingMigration.Apply(_migration) + " 项，可通过 Unity Undo 撤销。";
                _migration.Clear();
            }
        }
    }
}
