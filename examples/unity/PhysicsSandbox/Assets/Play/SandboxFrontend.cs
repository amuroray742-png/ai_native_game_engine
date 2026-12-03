#nullable enable
using System;
using System.Collections.Generic;
using AiNative.Physics;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace AiNative.Examples.PhysicsPlay
{
    public sealed class SandboxFrontend : MonoBehaviour
    {
        private SandboxApplication _app = null!;
        private GameObject _box = null!, _sphere = null!;
        private SandboxDisplay? _display;
        private IReadOnlyList<ObservedBody> _previous = Array.Empty<ObservedBody>();
        private IReadOnlyList<ObservedBody> _current = Array.Empty<ObservedBody>();
        private ulong _generation;
        private long _from, _to;
        private double _arrival, _smoothUntil;
        private bool _wasPredicting;
        internal SandboxRemoteSession Session { get; private set; } = null!;
        internal bool OnlineMode { get; private set; }
        internal event Action? Changed;

        private void OnEnable()
        {
            _app = FindFirstObjectByType<SandboxApplication>() ?? SandboxApplication.Create();
            _app.Attach(this);
        }

        internal void Initialize(GameObject box, GameObject sphere)
        {
            _box = box;
            _sphere = sphere;
        }

        internal void Single() => SceneManager.LoadSceneAsync("PhysicsSandboxSingle");

        internal void Online() => Online(_app.Messages);

        internal void Online(AiNative.UnityCore.Network.IMessageClient client)
        {
            if (OnlineMode) { return; }
            Session = new SandboxRemoteSession(client);
            Session.Frame += Frame;
            Session.Changed += Refresh;
            OnlineMode = true;
            Refresh();
        }

        internal void Menu()
        {
            if (OnlineMode)
            {
                Session.Frame -= Frame;
                Session.Changed -= Refresh;
                Session.Dispose();
            }
            OnlineMode = false;
            ClearWorld();
            Changed?.Invoke();
        }

        private void Refresh()
        {
            if (Session.RoomId == null) { ClearWorld(); }
            Changed?.Invoke();
        }

        private void ClearWorld()
        {
            _display?.Dispose();
            _display = null;
            _generation = 0;
            _wasPredicting = false;
            _smoothUntil = 0;
            _previous = _current = Array.Empty<ObservedBody>();
        }

        private void Frame()
        {
            if (!Session.Tick.HasValue) { return; }
            bool reset = _generation != Session.Generation || Session.Status != "Running" || Session.Paused;
            if (_generation != Session.Generation)
            {
                ClearWorld();
                _display = new SandboxDisplay(transform, _box, _sphere);
                _display.Root.SetActive(true);
            }
            _previous = reset ? Session.Bodies : _current;
            _from = reset ? Session.Tick.Value : _to;
            _to = Session.Tick.Value;
            _generation = Session.Generation;
            _current = Session.Bodies;
            _arrival = Time.unscaledTimeAsDouble;
            Draw();
        }

        internal void Update() => Draw();

        private void Draw()
        {
            if (_display == null) { return; }
            double now = Time.unscaledTimeAsDouble;
            double elapsed = Math.Max(0, now - _arrival);
            long lead = (long)Math.Min(24, elapsed * 60);
            var prediction = Session.PredictThrough(_to + lead);
            if (_wasPredicting && prediction == null)
            {
                // The pre-replay frame belongs to the discarded trajectory.
                _previous = _current;
                _from = _to;
                _smoothUntil = now + 0.12;
            }
            _wasPredicting = prediction != null;
            float blend = prediction != null || now < _smoothUntil
                ? 1f - Mathf.Exp(-Mathf.Max(Time.unscaledDeltaTime, 0.001f) * 45f) : 1f;
            if (prediction != null)
            { _display.Draw(_to, prediction, _to + lead, prediction, 1, blend); return; }
            float fraction = _to == _from ? 1 : Mathf.Clamp01((float)(elapsed * 60 / (_to - _from)));
            _display.Draw(_from, _previous, _to, _current, fraction, blend);
        }

        private void OnDisable()
        {
            Menu();
            if (_app != null) { _app.Detach(this); }
        }
    }
}
