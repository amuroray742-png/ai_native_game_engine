#nullable enable
using System;
using UnityEngine;

namespace AiNative.Unity.Localization
{
    // 创建独立内置界面，启动时无需业务资源或 EventSystem。
    public sealed class StartupWindow : MonoBehaviour
    {
        [SerializeField] private Texture2D? background;
        [SerializeField] private string progressKey = "StartupProgress";
        [SerializeField] private string failureKey = "StartupFailure";
        [SerializeField] private string retryKey = "StartupRetry";
        private GameLanguage? _language;
        private Action? _retry;
        private StartupPanel? _panel;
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
            _panel = new StartupPanel(transform, background);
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
            _panel?.Show(_language?.CurrentFont, Message, _failed ? RetryText : null);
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
            _panel?.Dispose();
            _panel = null;
            if (_language != null) { _language.Changed -= Refresh; }
            _language = null;
        }

        private void OnDestroy() => Close();

        private void OnGUI()
        {
            if (_failed && _panel?.Clicked() == true) { Retry(); }
        }
    }
}
