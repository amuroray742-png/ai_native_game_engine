#nullable enable
using System;
using UnityEngine;

namespace AiNative.Examples.PhysicsPlay
{
    // 菜单资源自身失败时也能显示，正常对局无需运行 IMGUI。
    internal sealed class SandboxStartupError : MonoBehaviour
    {
        private string _message = "";
        private Action _retry = null!;

        internal void Show(string message, Action retry)
        {
            _message = "Unable to load ball match.\n" + message;
            _retry = retry;
        }

        private void OnGUI()
        {
            GUI.Box(new Rect(16, 16, Screen.width - 32, 96), _message);
            if (GUI.Button(new Rect(24, 76, 120, 30), "Retry")) { _retry(); }
        }
    }
}
