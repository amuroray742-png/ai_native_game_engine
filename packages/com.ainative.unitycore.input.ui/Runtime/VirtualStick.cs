#nullable enable
using AiNative.Unity.Input;
using UnityEngine;
using UnityEngine.EventSystems;

namespace AiNative.UnityCore.Input.UI
{
    [RequireComponent(typeof(RectTransform))]
    public sealed class VirtualStick : MonoBehaviour, IPointerDownHandler, IDragHandler, IPointerUpHandler
    {
        private DeviceInput? _player;
        private string _control = "";
        private int? _pointer;
        public Vector2 Direction { get; private set; }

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
            OnDrag(data);
        }

        public void OnDrag(PointerEventData data)
        {
            var rect = (RectTransform)transform;
            if (_pointer != data.pointerId || !RectTransformUtility.ScreenPointToLocalPointInRectangle(
                rect, data.position, data.pressEventCamera, out Vector2 point)) { return; }
            float radius = Mathf.Min(rect.rect.width, rect.rect.height) * .5f;
            if (radius <= 0) { return; }
            Direction = Vector2.ClampMagnitude((point - rect.rect.center) / radius, 1);
            _player?.Stick(_control, Direction);
        }

        public void OnPointerUp(PointerEventData data)
        {
            if (_pointer == data.pointerId) { Release(); }
        }

        private void OnDisable() => Release();
        private void OnApplicationFocus(bool focus) { if (!focus) { Release(); } }
        private void Release()
        {
            if (_pointer.HasValue) { _player?.Stick(_control, Vector2.zero); }
            Direction = Vector2.zero;
            _pointer = null;
        }
    }
}
