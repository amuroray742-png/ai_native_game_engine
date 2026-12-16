#nullable enable
using AiNative.Unity.Input;
using UnityEngine;
using UnityEngine.EventSystems;

namespace AiNative.UnityCore.Input.UI
{
    public sealed class VirtualButton : MonoBehaviour, IPointerDownHandler, IPointerUpHandler
    {
        private DeviceInput? _player;
        private string _control = "";
        private int? _pointer;

        public void Bind(DeviceInput player, string control)
        {
            Release();
            _player = player;
            _control = control;
        }

        public void OnPointerDown(PointerEventData data)
        {
            if (_pointer.HasValue || _player == null || !isActiveAndEnabled) { return; }
            _pointer = data.pointerId;
            _player.Button(_control, true);
        }

        public void OnPointerUp(PointerEventData data)
        {
            if (_pointer == data.pointerId) { Release(); }
        }

        private void OnDisable() => Release();
        private void OnApplicationFocus(bool focus) { if (!focus) { Release(); } }
        private void Release()
        {
            if (_pointer.HasValue) { _player?.Button(_control, false); }
            _pointer = null;
        }
    }
}
