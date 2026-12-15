#nullable enable
using System;
using UnityEngine;

namespace AiNative.Unity.Localization
{
    // 直接使用 Unity 内置 GUI。启动时没有 EventSystem、Canvas 或业务资源也能操作。
    public sealed class StartupWindow : MonoBehaviour
    {
        [SerializeField] private Texture2D? background;
        [SerializeField] private string progressKey = "StartupProgress";
        [SerializeField] private string failureKey = "StartupFailure";
        [SerializeField] private string retryKey = "StartupRetry";
        private GameLanguage? _language;
        private Action? _retry;
        private bool _failed;
        private string _code = "";
        private int _percent;
        public string Message { get; private set; } = "";
        public string RetryText { get; private set; } = "Retry";

        public void Validate(AiNative.Localization.TextCatalog catalog)
        {
            foreach (var language in catalog.Languages)
            {
                foreach (var key in new[] { progressKey, failureKey, retryKey })
                {
                    if (!catalog.Contains(key)) { throw new FormatException("Missing startup text " + key); }
                }
                catalog.Get(language, progressKey, Application.version, 99);
                catalog.Get(language, failureKey, Application.version, "E12");
                catalog.Get(language, retryKey);
            }
        }

        public void Open(GameLanguage? language, Action retry)
        {
            Close();
            _failed = false;
            _language = language;
            if (language != null) { language.Changed += Refresh; }
            _retry = retry;
            enabled = true;
            Progress(0);
        }

        public void Progress(int percent)
        {
            if (_retry == null || _failed) { return; }
            _percent = percent;
            Refresh();
        }

        public void Fail(string code)
        {
            if (_retry == null) { return; }
            _failed = true;
            _code = code;
            Refresh();
        }

        private void Refresh()
        {
            Message = _failed
                ? _language?.Format(failureKey, Application.version, _code) ?? "Startup failed " + _code
                : _language?.Format(progressKey, Application.version, _percent) ?? "Loading...";
            RetryText = _language?[retryKey] ?? "Retry";
        }

        public void Retry()
        {
            if (!_failed || _retry == null) { return; }
            _failed = false;
            Progress(0);
            _retry();
        }

        public void Close()
        {
            enabled = false;
            _retry = null;
            if (_language != null) { _language.Changed -= Refresh; }
            _language = null;
        }

        private void OnDestroy() => Close();

        private void OnGUI()
        {
            if (_retry == null) { return; }
            var style = new GUIStyle(GUI.skin.box)
            {
                alignment = TextAnchor.MiddleCenter, fontSize = 22, wordWrap = true, richText = false,
                font = _language?.CurrentFont
            };
            var panel = new Rect(0, 0, Screen.width, Screen.height);
            if (background != null) { GUI.DrawTexture(panel, background, ScaleMode.ScaleAndCrop); }
            GUI.Box(panel, Message, style);
            if (!_failed) { return; }
            var button = new GUIStyle(GUI.skin.button) { font = style.font, fontSize = 20, richText = false };
            if (GUI.Button(new Rect(panel.center.x - 90, panel.center.y + 65, 180, 48), RetryText, button)) { Retry(); }
        }
    }
}
