#if UNITY_EDITOR || DEVELOPMENT_BUILD
#nullable enable
using System.Text;
using AiNative.Input;
using UnityEngine;
using UnityEngine.InputSystem;

namespace AiNative.UnityCore.Input.UI
{
    public sealed partial class GameInput
    {
        private InputDebugHud? _hud;
        public bool ShowHud
        {
            get => _hud != null && _hud.enabled;
            set
            {
                if (value && _hud == null)
                {
                    _hud = Events.gameObject.AddComponent<InputDebugHud>();
                    _hud.Game = this;
                }
                if (_hud != null) { _hud.enabled = value; }
            }
        }

        private int _toggleFrame = -1;

        private void ToggleHud()
        {
            if (_toggleFrame == Time.frameCount || Keyboard.current == null ||
                !Keyboard.current.f9Key.wasPressedThisFrame || UI.Sensitive()) { return; }
            _toggleFrame = Time.frameCount;
            ShowHud = !ShowHud;
        }

        private void RemoveHud()
        {
            InputSystem.onAfterUpdate -= ToggleHud;
            if (_hud != null) { _hud.enabled = false; Object.Destroy(_hud); }
        }
    }

    /// <summary>只绘制标签。关闭时不挂接 IMGUI 的逐帧回调。</summary>
    public sealed class InputDebugHud : MonoBehaviour
    {
        internal GameInput Game = null!;
        private readonly StringBuilder _text = new(512);
        private string _label = "";
        private double _next;
        private void OnGUI()
        {
            if (Event.current.type != EventType.Repaint || Game == null || Game.Devices.IsDisposed) { return; }
            if (Game.Devices.SampleTime() >= _next)
            {
                _next = Game.Devices.Now + .2;
                var player = Game.Devices.Player;
                _text.Clear().Append(Game.Id).Append("   F9   pointers ").Append(Game.Devices.Pointers.Count);
                if (Game.History is InputHistory log)
                {
                    _text.Append("   history ").Append(log.Count).Append('/').Append(log.Capacity)
                        .Append("   dropped ").Append(log.Dropped).Append("   overflow ").Append(log.Overflows);
                    if (log.Incomplete) { _text.Append("   incomplete"); }
                }
                else { _text.Append("   history off"); }
                foreach (var key in Game.Keys)
                {
                    _text.AppendLine().Append(player.Context(key)).Append(" / ").Append(key.Id).Append("   ")
                        .Append(player.Value(key)).Append("   ").Append(player.Owner(key)).Append("   ")
                        .Append(player.Blocker(key) ?? "open");
                    if (key is ButtonAction button) { _text.Append("   pending ").Append(player.Buffer.Pending(button)); }
                }
                _label = _text.ToString();
            }
            GUI.depth = -100;
            var rect = new Rect(8, 8, Mathf.Min(670, Screen.width - 16), (Game.Keys.Count + 2) * 21);
            GUI.Box(rect, GUIContent.none);
            GUI.Label(rect, _label);
        }
    }
}
#endif
