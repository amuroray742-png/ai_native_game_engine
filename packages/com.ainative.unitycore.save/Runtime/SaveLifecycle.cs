#nullable enable
using System;
using UnityEngine;

namespace AiNative.UnityCore.Save
{
    public sealed class SaveLifecycle : MonoBehaviour
    {
        private Action? _request;
        private float _interval;
        private float _next;

        internal void Bind(float interval, Action request)
        {
            _request = request;
            _interval = interval;
            _next = Time.unscaledTime + interval;
        }

        private void Update()
        {
            if (_interval > 0 && Time.unscaledTime >= _next)
            {
                _next = Time.unscaledTime + _interval;
                _request?.Invoke();
            }
        }

        private void OnApplicationPause(bool paused)
        {
            if (paused && isActiveAndEnabled) { _request?.Invoke(); }
        }

        private void OnApplicationFocus(bool focused)
        {
            if (!focused && isActiveAndEnabled) { _request?.Invoke(); }
        }
    }
}
