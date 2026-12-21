#nullable enable
using System;
using UnityEngine;

namespace AiNative.UnityCore.Save
{
    public sealed class SaveLifecycle : MonoBehaviour
    {
        private Func<bool>? _request;
        private float _interval;
        private float _next;
        private float _earliest;
        private bool _requested;

        private void Request()
        {
            _requested = true;
            if (Time.unscaledTime < _earliest) { return; }
            if (_request == null || !_request()) { return; }
            _earliest = Time.unscaledTime + 1;
            _requested = false;
        }

        internal void Bind(float interval, Func<bool> request)
        {
            _request = request;
            _interval = interval;
            _next = Time.unscaledTime + interval;
        }

        private void Update()
        {
            if (_requested || (_interval > 0 && Time.unscaledTime >= _next))
            {
                _next = Time.unscaledTime + _interval;
                Request();
            }
        }

        private void OnApplicationPause(bool paused)
        {
            if (paused && isActiveAndEnabled) { Request(); }
        }

        private void OnApplicationFocus(bool focused)
        {
            if (!focused && isActiveAndEnabled) { Request(); }
        }
    }
}
