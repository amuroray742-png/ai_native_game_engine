using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using AiNative.Localization;
using UnityEditor;
using UnityEngine;

namespace AiNative.Unity.Localization.Editor
{
    [InitializeOnLoad]
    public static class LocalizationReload
    {
        [Serializable]
        public class Reply
        {
            public bool ok;
            public string catalog, error;
            public string[] warnings;
        }

        private sealed class Candidate
        {
            public TextCatalog Catalog;
            public TranslationTable Table;
            public HashSet<string> Changed;
        }

        private const string Menu = "AI Native/Localization/Watch Excel";
        private static readonly string Project = LocalizationTools.Project;
        private static readonly string Game = Path.GetFileName(Project);
        private static readonly string Flag = Path.Combine(Project, "Library/AiNativeLocalization.refresh");
        private static string Preference => "AiNative.LocalizeWatch." + Project;
        private static FileSystemWatcher _watcher;
        private static long _deadline, _request, _trialRequest, _published;
        private static bool _reading;
        private static string _previous;
        private static TranslationTable _lastTable;
        private static double _nextCheck;
        public static string Status { get; private set; } = "";
        public static event Action Reloaded;

        static LocalizationReload()
        {
            EditorApplication.delayCall += Configure;
            EditorApplication.update += Tick;
            AssemblyReloadEvents.beforeAssemblyReload += Stop;
            EditorApplication.quitting += Stop;
            EditorApplication.playModeStateChanged += state =>
            {
                Interlocked.Increment(ref _request);
                BeginTrial();
                _lastTable = null;
                _previous = null;
                if (state == PlayModeStateChange.EnteredPlayMode && _watcher != null) { Schedule(); }
            };
        }

        [MenuItem(Menu)]
        public static void Toggle()
        {
            EditorPrefs.SetBool(Preference, !EditorPrefs.GetBool(Preference, true));
            Configure();
        }

        private static void Configure()
        {
            Stop();
            bool enabled = EditorPrefs.GetBool(Preference, true);
            UnityEditor.Menu.SetChecked(Menu, enabled);
            string source = LocalizationTools.DefaultSource;
            if (!enabled || !Directory.Exists(source)) { return; }
            _watcher = new FileSystemWatcher(source);
            _watcher.Changed += Changed;
            _watcher.Created += Changed;
            _watcher.Renamed += Changed;
            _watcher.Deleted += Changed;
            _watcher.EnableRaisingEvents = true;
        }

        private static void Stop()
        {
            Interlocked.Increment(ref _request);
            _watcher?.Dispose();
            _watcher = null;
            Interlocked.Exchange(ref _deadline, 0);
        }

        private static void Changed(object sender, FileSystemEventArgs args)
        {
            string name = args.Name ?? "";
            if (name.StartsWith("~") || name.StartsWith(".")) { return; }
            if (name == "schema.json" || name.EndsWith(".xlsx", StringComparison.OrdinalIgnoreCase)) { Schedule(); }
        }

        [MenuItem("AI Native/Localization/Reload")]
        public static void Schedule()
        {
            Interlocked.Increment(ref _request);
            BeginTrial();
            Interlocked.Exchange(ref _deadline, DateTime.UtcNow.AddMilliseconds(220).Ticks);
        }

        private static void Tick()
        {
            if (EditorApplication.timeSinceStartup < _nextCheck || _reading) { return; }
            _nextCheck = EditorApplication.timeSinceStartup + 0.08;
            if (File.Exists(Flag)) { File.Delete(Flag); Schedule(); }
            long due = Interlocked.Read(ref _deadline);
            if (due == 0 || due > DateTime.UtcNow.Ticks || Interlocked.CompareExchange(ref _deadline, 0, due) != due) { return; }
            Reload(false);
        }

        [MenuItem("AI Native/Localization/Preview valid cells")]
        public static void Lenient() => Reload(true);

        private static async void Reload(bool lenient)
        {
            if (_reading || lenient && _previous == null) { return; }
            _reading = true;
            long id = lenient ? BeginTrial() : Interlocked.Increment(ref _request);
            try
            {
                string json = await LocalizationTools.Run(LocalizationTools.Repository, "localization_reload.py",
                    "--root " + LocalizationTools.Quote(LocalizationTools.DefaultSource), lenient ? _previous : "");
                var reply = JsonUtility.FromJson<Reply>(json);
                if (!reply.ok) { throw new InvalidDataException(reply.error); }
                if (!Current(id, lenient)) { return; }
                await Publish(reply.catalog, lenient, id);
                if (lenient && reply.warnings != null) { Status += " 保留旧值 " + string.Join(", ", reply.warnings); }
            }
            catch (Exception error)
            {
                if (Current(id, lenient)) { Status = error.Message; Debug.LogWarning("Localization " + Status); }
            }
            finally { _reading = false; }
        }

        public static long BeginTrial() => Interlocked.Increment(ref _trialRequest);
        private static bool Current(long id, bool trial) =>
            id == (trial ? Interlocked.Read(ref _trialRequest) : Interlocked.Read(ref _request));

        public static async Task Publish(string json, bool trial, long id = 0)
        {
            if (id == 0) { id = trial ? BeginTrial() : Interlocked.Increment(ref _request); }
            var previous = _lastTable;
            var candidate = await Task.Run(() =>
            {
                var table = JsonUtility.FromJson<TranslationTable>(json);
                var catalog = new TextCatalog(table);
                if (catalog.MissingTranslations.Count > 0) { throw new FormatException("Missing translation"); }
                return new Candidate { Table = table, Catalog = catalog, Changed = Changes(previous, table) };
            });
            Apply(candidate, trial, id, json);
        }

        public static void TrialCell(string key, string language, string value)
        {
            var source = _lastTable;
            if (!EditorApplication.isPlaying || source == null)
            { throw new InvalidOperationException("请进入 Play 并等待首次 Excel 校验完成。"); }
            int column = Array.IndexOf(source.Languages, language);
            int index = Array.FindIndex(source.Rows, r => r.Key == key);
            if (column < 0 || index < 0 || string.IsNullOrWhiteSpace(value))
            { throw new InvalidOperationException("单格试调需要现有键、已声明的语言和非空文案。"); }
            var previous = source.Rows[index];
            var rows = (TranslationRow[])source.Rows.Clone();
            rows[index] = new TranslationRow
            {
                Key = key, Parameters = previous.Parameters,
                Variants = previous.Variants, Values = (string[])previous.Values.Clone()
            };
            rows[index].Values[column] = value;
            rows[index].Extended = previous.Parameters?.Length > 0 || previous.Variants?.Length > 0 ||
                rows[index].Values.Any(v => Regex.IsMatch(v, @"(?<!\{)(?:\{\{)*\{@"));
            var table = new TranslationTable
            {
                Languages = source.Languages, FormatVersion = source.FormatVersion,
                Fallbacks = source.Fallbacks, Rows = rows
            };
            var candidate = new Candidate { Catalog = new TextCatalog(table), Table = table };
            if (candidate.Catalog.MissingTranslations.Count > 0) { throw new FormatException("Missing translation"); }
            Apply(candidate, true, BeginTrial(), null);
        }

        private static void Apply(Candidate candidate, bool trial, long id, string json)
        {
            if (!Current(id, trial)) { return; }
            long version = ++_published;
            var players = GameLanguage.ForEditor(Game);
            if (players.Any(player => !player.AcceptsEditorTable(candidate.Catalog, version)))
            { throw new InvalidOperationException("语言列表、键或参数签名发生变化，请退出 Play 并检查引用。"); }
            foreach (var player in players)
            {
                if (trial && !Current(id, true)) { return; }
                player.PublishEditorTable(candidate.Catalog, version, trial, trial ? null : candidate.Changed);
            }
            if (!trial)
            {
                _lastTable = candidate.Table;
                _previous = json;
            }
            Status = (trial ? "试调" : "已校验") + " " + candidate.Table.Rows.Length + " 键，实例 " + players.Length;
            Reloaded?.Invoke();
        }

        [MenuItem("AI Native/Localization/End text trial")]
        public static void EndTrial()
        {
            BeginTrial();
            foreach (var player in GameLanguage.ForEditor(Game)) { player.EndTrial(); }
        }

        public static HashSet<string> Changes(TranslationTable old, TranslationTable next)
        {
            if (old == null || !old.Languages.SequenceEqual(next.Languages)) { return null; }
            string[] Fallbacks(TranslationTable input) => (input.Fallbacks ?? Array.Empty<LanguageFallback>())
                .Select(rule => JsonUtility.ToJson(rule)).ToArray();
            if (!Fallbacks(old).SequenceEqual(Fallbacks(next))) { return null; }
            var rows = old.Rows.ToDictionary(item => item.Key);
            var changed = new HashSet<string>();
            var parents = new Dictionary<string, List<string>>();
            foreach (var row in next.Rows)
            {
                if (!rows.TryGetValue(row.Key, out var prior) || JsonUtility.ToJson(row) != JsonUtility.ToJson(prior))
                { changed.Add(row.Key); }
                if (!row.Extended) { continue; }
                foreach (var text in row.Values.Concat((row.Variants ?? Array.Empty<TextVariant>()).Select(v => v.Text)))
                {
                    foreach (Match match in Regex.Matches(text ?? "", @"\{@([A-Z]\w*)\}"))
                    {
                        string child = match.Groups[1].Value;
                        if (!parents.TryGetValue(child, out var list)) { parents[child] = list = new List<string>(); }
                        list.Add(row.Key);
                    }
                }
            }
            var queue = new Queue<string>(changed);
            while (queue.Count > 0)
            {
                if (!parents.TryGetValue(queue.Dequeue(), out var list)) { continue; }
                foreach (string parent in list) { if (changed.Add(parent)) { queue.Enqueue(parent); } }
            }
            return changed;
        }
    }
}
