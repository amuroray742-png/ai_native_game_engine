using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine;

namespace AiNative.UnityCore.Config.Editor
{
    internal sealed class ConfigWindow : EditorWindow
    {
        private MonoBehaviour _host;
        private bool _automatic = true;
        private bool _busy;
        private string _stamp;
        private double _nextPoll;
        private string _report = "";
        private string _changes = "";
        private string _patch = "";
        private string _expected = "";
        private Vector2 _scroll;
        private string _root;
        private string _script;
        private string _source;

        [MenuItem("AI Native/Config/配置管理")]
        private static void Open() => GetWindow<ConfigWindow>("配置管理");

        private void OnEnable()
        {
            string game = Path.GetFullPath(Path.Combine(Application.dataPath, "../.."));
            bool standalone = Directory.Exists(Path.Combine(game, "Framework"));
            _root = standalone ? game : Path.GetFullPath(Path.Combine(game, "../.."));
            _script = standalone ? "Framework/scripts/game.py" : "scripts/game.py";
            _source = Path.Combine(_root, standalone ? "Config" : "examples/config/GridGame");
            _stamp = Stamp();
            _lastSchema = File.GetLastWriteTimeUtc(Path.Combine(_source, "schema.json"));
        }

        private string Stamp()
        {
            if (!Directory.Exists(_source)) { return ""; }
            return string.Join("|", Directory.GetFiles(_source)
                .Where(p => !Path.GetFileName(p).StartsWith("~$"))
                .OrderBy(p => p, StringComparer.Ordinal).Select(p => p + File.GetLastWriteTimeUtc(p).Ticks));
        }

        private void Update()
        {
            if (!_automatic || _busy || EditorApplication.timeSinceStartup < _nextPoll) { return; }
            _nextPoll = EditorApplication.timeSinceStartup + 1;
            string stamp = Stamp();
            if (stamp == _stamp) { return; }
            _stamp = stamp;
            _ = Run("auto");
        }

        private void OnGUI()
        {
            EditorGUILayout.LabelField("配置源", _source);
            _automatic = EditorGUILayout.Toggle("自动校验并构建", _automatic);
            using (new EditorGUI.DisabledScope(_busy))
            {
                using (new EditorGUILayout.HorizontalScope())
                {
                    if (GUILayout.Button("校验")) { _ = Run("validate"); }
                    if (GUILayout.Button("生成与导出")) { _ = Run("build"); }
                    if (GUILayout.Button("比较")) { _ = Run("diff"); }
                    if (GUILayout.Button("同步到副本")) { _ = Run("template --out artifacts/template-" + DateTime.UtcNow.Ticks); }
                    if (GUILayout.Button("配置目录")) { EditorUtility.RevealInFinder(_source); }
                }
                if (Application.isPlaying)
                {
                    _host = (MonoBehaviour)EditorGUILayout.ObjectField("对局宿主", _host, typeof(MonoBehaviour), true);
                    if (_host is IConfigPreview host)
                    {
                        EditorGUILayout.LabelField("当前对局", host.MatchVersion);
                        EditorGUILayout.LabelField("下局版本", host.NextVersion);
                        if (GUILayout.Button("重载为下局版本")) { host.ReloadGameConfig(); }
                    }
                }
                EditorGUILayout.LabelField("确认写回（单字段试算参数及原始摘要）");
                _patch = EditorGUILayout.TextField("参数", _patch);
                _expected = EditorGUILayout.TextField("源摘要", _expected);
                if (GUILayout.Button("预览写回")) { _ = Run("export " + _patch); }
                if (GUILayout.Button("确认写回") && _expected.Length == 64 &&
                    EditorUtility.DisplayDialog("写回配表", _patch, "写回", "取消"))
                { _ = Run("export " + _patch + " --apply --expected " + _expected, true); }
            }
            _scroll = EditorGUILayout.BeginScrollView(_scroll);
            EditorGUILayout.TextArea(_changes + "\n" + _report, GUILayout.ExpandHeight(true));
            EditorGUILayout.EndScrollView();
        }

        private async Task Run(string command, bool write = false)
        {
            if (_busy || (!write && command.Contains("--apply"))) { return; }
            _busy = true;
            try
            {
                if (command == "auto")
                {
                    _changes = await Invoke("diff");
                    bool schemaChanged = _lastSchema != File.GetLastWriteTimeUtc(Path.Combine(_source, "schema.json"));
                    if (schemaChanged)
                    {
                        _report = "表结构已修改，请检查后手动生成代码。";
                        return;
                    }
                    command = "build";
                }
                _report = await Invoke(command);
                if (command == "build")
                {
                    _lastSchema = File.GetLastWriteTimeUtc(Path.Combine(_source, "schema.json"));
                    AssetDatabase.Refresh();
                }
            }
            catch (Exception error) { _report = error.Message; }
            finally
            {
                _busy = false;
                if (this != null) { Repaint(); }
            }
        }

        private DateTime _lastSchema;

        private async Task<string> Invoke(string command)
        {
            var info = new ProcessStartInfo(Application.platform == RuntimePlatform.WindowsEditor ? "python" : "python3",
                _script + " config " + command)
            {
                WorkingDirectory = _root, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true
            };
            using var process = Process.Start(info);
            Task<string> stdout = process.StandardOutput.ReadToEndAsync();
            Task<string> stderr = process.StandardError.ReadToEndAsync();
            await Task.Run(() => process.WaitForExit());
            string output = await stdout + await stderr;
            if (process.ExitCode != 0) { throw new InvalidOperationException(output); }
            return output;
        }
    }
}
