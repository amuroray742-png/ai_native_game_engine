#nullable enable
using System;
using AiNative.Unity.Localization;
using UnityEngine;

namespace AiNative.Examples.PhysicsPlay
{
    // 菜单资源自身失败时也能显示，正常对局无需运行 IMGUI。
    internal sealed class SandboxStartupError : MonoBehaviour
    {
        private string _message = "";
        private GameLanguage _language = null!;
        private Action _retry = null!;

        internal void Show(GameLanguage language, string message, Action retry)
        {
            _language = language;
            _message = message;
            _retry = retry;
        }

        private void OnGUI()
        {
            var box = new GUIStyle(GUI.skin.box) { font = _language.CurrentFont };
            var button = new GUIStyle(GUI.skin.button) { font = _language.CurrentFont };
            GUI.Box(new Rect(16, 16, Screen.width - 32, 96), _language[TextKeys.StartupFailure] + "\n" + _message, box);
            if (GUI.Button(new Rect(24, 76, 120, 30), _language[TextKeys.Retry], button)) { _retry(); }
        }
    }
}
