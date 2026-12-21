using System;
using System.IO;
using System.Linq;
using AiNative.Input;
using UnityEditor;
using UnityEngine;
using UnityEngine.InputSystem;

namespace AiNative.UnityCore.Input.UI.Editor
{
    public sealed partial class InputWindow : EditorWindow
    {
        private static readonly string[] Tabs = { "实时", "时间轴", "录制与回放", "改键" };
        private static readonly string[] Stages = new[] { "全部" }.Concat(Enum.GetNames(typeof(InputStage))).ToArray();
        private int _tab, _filter, _page;
        private long _request, _session;
        private Vector2 _scroll;
        private GameInput _game;
        private InputRecording _tape;
        private DevicePlayback _playback;
        private int _frame;
        private string _status = "";
        private bool _saved;
        private bool _experiment;

        [MenuItem("AI Native/Input")]
        public static void Open() => GetWindow<InputWindow>("Input");

        private void OnInspectorUpdate() => Repaint();
        private void OnDisable() => Detach();

        private void Detach()
        {
            StopPlayback();
            ReleaseCapture();
            _game = null;
            ResetEditor();
        }

        private void OnGUI()
        {
            if (_game != null && _game.Devices.IsDisposed) { Detach(); }
            if (GameInput.Players.Count > 0)
            {
                var players = GameInput.Players;
                int index = EditorGUILayout.Popup("本地玩家", Math.Max(0, players.ToList().IndexOf(_game)),
                    players.Select((p, i) => $"{i + 1}   {p.Id}").ToArray());
                if (_game != players[index])
                {
                    Detach();
                    _game = players[index];
                    SetupEditor();
                }
            }
            else { EditorGUILayout.HelpBox("运行已接入 GameInput 的场景可查看实时数据。离线可载入录制。", MessageType.Info); }
            int tab = GUILayout.Toolbar(_tab, Tabs);
            if (tab != _tab)
            {
                ReleaseCapture();
                _tab = tab;
                _scroll = Vector2.zero;
            }
            if (!string.IsNullOrEmpty(_status)) { EditorGUILayout.HelpBox(_status, MessageType.Info); }
            using var scroll = new EditorGUILayout.ScrollViewScope(_scroll);
            _scroll = scroll.scrollPosition;
            if (_tab == 1) { Timeline(); }
            else if (_tab == 2) { Recording(); }
            else if (_game != null && _tab == 0) { Live(); }
            else if (_game != null) { Bindings(); }
        }

        private void Live()
        {
            var player = _game.Devices.Player;
            EditorGUILayout.LabelField(_game.Layout + "   " + _game.Digest);
            _game.ShowHud = EditorGUILayout.Toggle("游戏内只读面板 (F9)", _game.ShowHud);
            EditorGUILayout.LabelField("设备", string.Join(", ", InputSystem.devices.Select(d => d.displayName)));
            EditorGUILayout.LabelField("动作与权限", EditorStyles.boldLabel);
            foreach (var key in _game.Keys)
            {
                string queue = key is ButtonAction button ? $"   缓冲 {player.Buffer.Pending(button)}" : "";
                EditorGUILayout.LabelField($"{player.Context(key)} / {key.Id}   {player.Value(key)}   {player.Owner(key)} " +
                    $"{player.Control(key)}   {player.Blocker(key) ?? "允许"}{queue}");
            }
            var pointers = _game.Devices.Pointers;
            EditorGUILayout.LabelField($"指针 {pointers.Count}   丢弃点击 {pointers.DroppedTaps}   最近命中与手势", EditorStyles.boldLabel);
            InputHistory log = _game.History;
            if (log == null) { return; }
            Summary(log);
            for (int i = log.Count - 1, shown = 0; i >= Math.Max(0, log.Count - 2048) && shown < 12; i--)
            {
                var item = log[i];
                if (item.Stage is not (InputStage.Hit or InputStage.Gesture) &&
                    !(item.Stage == InputStage.Device && item.Action is "Mouse" or "Touchscreen")) { continue; }
                EditorGUILayout.LabelField(Row(item), EditorStyles.wordWrappedLabel);
                shown++;
            }
        }

        private static void Summary(InputHistory log)
        {
            EditorGUILayout.LabelField($"历史 {log.Count}/{log.Capacity}   移出 {log.Dropped}   溢出 {log.Overflows}   缺失 {log.Incomplete}");
        }

        private static string Row(InputRecord e) =>
            $"{e.Time:F3}s  帧 {e.Frame}  会话 {e.Session}/{e.Request}  步 {e.Tick}  #{e.Sequence}  {e.Stage}  " +
            $"{e.Action} {e.Binding} {e.Detail}   ({e.X:G4}, {e.Y:G4}) " + (e.Stage switch
            {
                InputStage.Gesture => $"{e.Gesture} {e.Contact}/{e.Other} Δ({e.DeltaX:G3},{e.DeltaY:G3}) ×{e.Scale:G3} {e.Radians:G3}rad",
                InputStage.Hit or InputStage.Device => $"{e.Contact} {e.Phase}",
                InputStage.Action => $"{e.Source} {e.Change} {e.Buffer}",
                InputStage.Control => $"{e.Source} {(ControlMode)e.Contact}",
                InputStage.Overflow => $"丢失 {e.Contact} 省略 {e.Other}",
                _ => $"{e.Source} {e.Flag}"
            });

        private void Timeline()
        {
            InputHistory log = _game?.History;
            _saved = EditorGUILayout.Toggle("查看载入的录制", _saved);
            if (_saved ? _tape == null : log == null) { return; }
            if (!_saved) { Summary(log); }
            EditorGUI.BeginChangeCheck();
            _filter = EditorGUILayout.Popup("阶段", _filter, Stages);
            _session = EditorGUILayout.LongField("会话 (0 全部)", _session);
            _request = EditorGUILayout.LongField("请求 (0 全部)", _request);
            if (EditorGUI.EndChangeCheck()) { _page = 0; }
            const int size = 60;
            using (new EditorGUILayout.HorizontalScope())
            {
                if (GUILayout.Button("最新")) { _page = 0; }
                if (GUILayout.Button("较新")) { _page = Math.Max(0, _page - 1); }
                GUILayout.Label($"第 {_page + 1} 页");
                if (GUILayout.Button("较早")) { _page++; }
            }
            int count = _saved ? _tape.Records.Length : log.Count;
            int matched = 0;
            for (int i = count - 1; i >= 0 && matched < (_page + 1) * size; i--)
            {
                InputRecord item = _saved ? _tape.Records[i] : log[i];
                if ((_filter != 0 && (int)item.Stage != _filter - 1) || (_session != 0 && item.Session != _session) ||
                    (_request != 0 && item.Request != _request)) { continue; }
                if (matched++ >= _page * size)
                { EditorGUILayout.LabelField($"[{i}] " + Row(item), EditorStyles.wordWrappedLabel); }
            }
            if (matched <= _page * size) { EditorGUILayout.LabelField("无更多记录"); }
        }

        private void Run(Action action)
        {
            try { _status = ""; action(); }
            catch (Exception error) when (error is not ExitGUIException) { _status = error.Message; }
        }

        private void Recording()
        {
            if (_playback != null)
            {
                if (GUILayout.Button("停止设备播放并释放虚拟设备")) { StopPlayback(); }
                return;
            }
            if (_game != null)
            {
                if (_game.History != null) { Summary(_game.History); }
                EditorGUILayout.HelpBox("新录制会重置当前历史。先导出需要保留的片段，并松开按键和指针。", MessageType.Info);
                using (new EditorGUILayout.HorizontalScope())
                {
                    if (GUILayout.Button("开始新录制（最多 300 秒）")) { Run(() => _game.BeginRecording()); }
                    if (GUILayout.Button("恢复 30 秒窗口")) { Run(() => _game.ConfigureHistory()); }
                    if (GUILayout.Button("关闭历史")) { Run(() => _game.ConfigureHistory(0)); }
                }
                if (GUILayout.Button("截取当前历史到回放区")) { Run(() => { _tape = _game.Export(); _saved = true; }); }
            }
            if (GUILayout.Button("载入录制 JSON"))
            {
                Run(() =>
                {
                    string path = EditorUtility.OpenFilePanel("载入录制", "", "json");
                    if (path.Length == 0) { return; }
                    var tape = JsonUtility.FromJson<InputRecording>(File.ReadAllText(path));
                    if (tape?.Records == null || tape.Records.Length == 0) { throw new FormatException("没有记录"); }
                    _tape = tape;
                    _saved = true;
                    _page = 0;
                });
            }
            if (_tape == null) { return; }
            EditorGUILayout.LabelField($"录制 {_tape.Records.Length} 条   {_tape.Start}   截断 {_tape.Truncated}   {_tape.Configuration}");
            EditorGUILayout.LabelField($"设备 {_tape.Layout}   {_tape.Width} × {_tape.Height}   L1 {_tape.Replay}", EditorStyles.wordWrappedLabel);
            if (GUILayout.Button("导出录制 JSON"))
            {
                Run(() =>
                {
                    string path = EditorUtility.SaveFilePanel("导出录制", "", "InputRecording", "json");
                    if (path.Length != 0) { File.WriteAllText(path, JsonUtility.ToJson(_tape)); }
                });
            }
            if (_game == null) { return; }
            if (GUILayout.Button("L2   独立复验动作和消费")) { Run(() => Report(_game.VerifyActions(_tape))); }
            _experiment = EditorGUILayout.Toggle("L3 跨配置实验", _experiment);
            if (GUILayout.Button("L3   在当前场景播放设备输入并对照输出") &&
                EditorUtility.DisplayDialog("设备播放", "会重置历史并操作当前游戏。请先恢复等价场景，避免在真实联机房间播放。", "播放", "取消"))
            {
                Run(() =>
                {
                    var replay = new DevicePlayback(_tape, _game.Digest, _game.Layout, _experiment, _game.ReleaseVirtual);
                    if (!replay.Result.Matched) { Report(replay.Result); replay.Dispose(); return; }
                    _game.BeginRecording();
                    InputComparison origin = InputReplay.CheckDeviceOrigin(_tape, _game.Export(), _experiment);
                    if (!origin.Matched) { Report(origin); replay.Dispose(); return; }
                    _playback = replay;
                    _frame = -1;
                    EditorApplication.update += Advance;
                });
            }
        }

        private void Advance()
        {
            if (_game == null || _game.Devices.IsDisposed || !EditorApplication.isPlaying)
            { StopPlayback(); return; }
            if (Time.frameCount == _frame || EditorApplication.isPaused) { return; }
            try
            {
                if (!_playback.Finished)
                {
                    _frame = Time.frameCount;
                    _playback.Advance(_game.Devices.SampleTime());
                    return;
                }
                if (Time.frameCount <= _frame + 1) { return; }
                Report(_playback.Result.Matched ? InputReplay.Devices(_tape, _game.Export(), _experiment) : _playback.Result);
                StopPlayback();
            }
            catch (Exception error) { _status = error.Message; StopPlayback(); }
        }

        private void StopPlayback()
        {
            EditorApplication.update -= Advance;
            _playback?.Dispose();
            _playback = null;
        }

        private void Report(InputComparison result)
        {
            string label = result.Layer + (result.Experiment ? " 实验 " : " ");
            _status = result.Matched ? label + "一致" :
                $"{label}{result.Reason} [{result.Index}]\n预期 {Row(result.Expected)}\n实际 {Row(result.Actual)}";
        }
    }
}
