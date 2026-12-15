#nullable enable
using System;
using AiNative.Unity.Localization;
using UnityEngine;

namespace AiNative.Examples.PhysicsPlay
{
    // 菜单资源自身失败时也能显示，正常对局无需运行 IMGUI。
    internal sealed class SandboxStartupError : MonoBehaviour
    {
        private StartupPanel? _panel;
        private string _message = "";
        private GameLanguage _language = null!;
        private Action _retry = null!;

        internal void Show(GameLanguage language, string message, Action retry)
        {
            _language = language;
            _message = message;
            _retry = retry;
            _panel = new StartupPanel(transform);
            _language.Changed += Refresh;
            Refresh();
        }

        private void Refresh() => _panel?.Show(_language.CurrentFont,
            _language[TextKeys.StartupFailure] + "\n" + _message, _language[TextKeys.Retry]);

        private void OnGUI()
        {
            if (_panel?.Clicked() == true) { _retry(); }
        }

        private void OnDisable()
        {
            if (_language != null) { _language.Changed -= Refresh; }
            _panel?.Dispose();
            _panel = null;
        }
    }
}
