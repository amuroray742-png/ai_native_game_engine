#nullable enable
using AiNative.PhysicsSandbox.Multiplayer.Protocol;
using UnityEngine;
using UnityEngine.EventSystems;

namespace AiNative.Examples.PhysicsPlay
{
    public sealed class SandboxStick : MonoBehaviour, IPointerDownHandler, IDragHandler, IPointerUpHandler
    {
        [SerializeField] internal RectTransform knob = null!;
        private int? _pointer;
        private int? _device;
        private Vector2 _touch;
        private Vector2Int _sample;
        private bool _focused = true;
        private bool _paused;
        internal event System.Action? InputInterrupted;
        internal Vector2Int Sample => _sample;

        private float Radius => (((RectTransform)transform).rect.width - knob.rect.width) * .5f;

        internal Vector2Int Poll(Vector2 keys)
        {
            Vector2 value = Vector2.zero;
            if (isActiveAndEnabled)
            {
                // 失焦或暂停会清除旧的触摸指针。新的按下事件可能早于恢复回调。
                if (_pointer.HasValue) { value = _touch; }
                else if (_focused && !_paused) { value = keys; }
            }
            return ShowDirection(value);
        }

        internal Vector2Int ShowDirection(Vector2 value)
        {
            SandboxInputFrame.QuantizeStick(value.x, value.y, out int x, out int z);
            _sample = new Vector2Int(x, z);
            knob.anchoredPosition = new Vector2(x, z) * (Radius / 100f);
            return _sample;
        }

        internal Vector2 Touch => _pointer.HasValue && isActiveAndEnabled ? _touch : Vector2.zero;
        internal void Release() => ResetStick();
        internal void ReleaseDevice(int id)
        {
            if (_device == id) { ResetStick(); }
        }

        public void OnPointerDown(PointerEventData e)
        {
            if (_pointer.HasValue || e.button != PointerEventData.InputButton.Left) { return; }
            _pointer = e.pointerId;
            _device = (e as UnityEngine.InputSystem.UI.ExtendedPointerEventData)?.device?.deviceId;
            OnDrag(e);
        }

        public void OnDrag(PointerEventData e)
        {
            if (_pointer != e.pointerId) { return; }
            var rect = (RectTransform)transform;
            if (RectTransformUtility.ScreenPointToLocalPointInRectangle(rect, e.position, e.pressEventCamera, out var point))
            { _touch = Vector2.ClampMagnitude((point - rect.rect.center) / Radius, 1f); }
        }

        public void OnPointerUp(PointerEventData e)
        {
            if (_pointer == e.pointerId) { ResetStick(); }
        }

        private void ResetStick()
        {
            _pointer = null;
            _device = null;
            _touch = Vector2.zero;
            _sample = Vector2Int.zero;
            knob.anchoredPosition = Vector2.zero;
        }

        private void OnDisable() => ResetStick();
        private void OnApplicationFocus(bool focused)
        {
            _focused = focused;
            if (!focused) { InterruptInput(); }
        }
        private void OnApplicationPause(bool paused)
        {
            _paused = paused;
            if (paused) { InterruptInput(); }
        }

        private void InterruptInput()
        {
            ResetStick();
            // 系统可能在此回调结束后立即暂停 Update。
            InputInterrupted?.Invoke();
        }
    }
}
