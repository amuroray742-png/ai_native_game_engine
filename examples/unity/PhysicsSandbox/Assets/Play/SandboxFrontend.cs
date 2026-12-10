#nullable enable
using System;
using System.Collections.Generic;
using AiNative.Physics;
using AiNative.PhysicsSandbox.Multiplayer.Protocol;
using Command = AiNative.PhysicsSandbox.Multiplayer.Protocol.Wire.Command;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace AiNative.Examples.PhysicsPlay
{
    public sealed class SandboxFrontend : MonoBehaviour
    {
        [SerializeField, Min(1)] private int _inputResendIntervalSteps = AiNative.Hosting.ButtonInputSender.DefaultResendIntervalSteps;
        [SerializeField, Range(0, SandboxInputFrame.MaximumLead)] private int _inputSlackSteps = AiNative.Hosting.InputTargetClock.DefaultSlackSteps;
        [SerializeField, Range(0, .5f)] private float _networkPlaybackDelay = .1f;
        [SerializeField, Range(.1f, .95f)] private float _minimumSeparationPlaybackSpeed = .5f;
        private readonly ArenaPlayback _arenaPlayback = new();
        private SandboxApplication _app = null!;
        private GameObject _box = null!, _sphere = null!;
        private SandboxDisplay? _display;
        private IReadOnlyList<ObservedBody> _previous = Array.Empty<ObservedBody>();
        private IReadOnlyList<ObservedBody> _current = Array.Empty<ObservedBody>();
        private ulong _generation;
        private long _from, _to;
        private bool _running, _arenaStopped;
        internal SandboxStick? Stick { get; set; }
        internal bool AutomaticInput { get; private set; }
        private Vector2 _autoDirection;
        private double _nextAutoChange;
        private readonly Command _move = new Command();
        private readonly SandboxObserverPlayback _playback = new SandboxObserverPlayback();
        internal SandboxRemoteSession Session { get; private set; } = null!;
        internal Bounds? ArenaFloor => _display?.ArenaFloor;
        internal double NetworkPlaybackTick => _arenaPlayback.Tick;
        internal double PresentedTick(ulong body) => _arenaPlayback.PresentedTick(body);
        internal long? ClientFrame { get; private set; }
        internal Transform ArenaBody(ulong id) => _display!.Body(id).transform;
        internal bool OnlineMode { get; private set; }
        internal event Action? Changed;
        internal event Action? MatchUpdated;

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
            Session = new SandboxRemoteSession(client, _inputResendIntervalSteps, ReadStick, _inputSlackSteps);
            Session.Frame += Frame;
            Session.Changed += Refresh;
            OnlineMode = true;
            Refresh();
        }

        private Command? ReadStick()
        {
            if (!Session.CanSteer || Stick == null || !Stick.isActiveAndEnabled) { return null; }
            var direction = Stick.Sample;
            if (direction == Vector2Int.zero) { return null; }
            SandboxInputFrame.SetStick(_move, direction.x, direction.y);
            return _move;
        }

        internal void Jump()
        {
            if (OnlineMode && Stick != null && Stick.isActiveAndEnabled && Session.CanSteer && Session.CanPush &&
                Session.JumpCooldownSeconds == 0)
            { Session.PressButton(AiNative.PhysicsSandbox.Multiplayer.Protocol.Wire.Action.Jump); }
        }

        internal void SetAutomaticInput(bool enabled)
        {
            if (AutomaticInput == enabled) { return; }
            AutomaticInput = enabled;
            _nextAutoChange = 0;
            _autoDirection = Vector2.zero;
            if (!enabled && Stick != null)
            {
                Stick.ShowDirection(Vector2.zero);
                if (OnlineMode && Session.CanPush) { Session.PollHeldButtons(); }
            }
        }

        private void SampleArenaControls()
        {
            if (Stick == null || !Stick.isActiveAndEnabled || !Session.CanSteer) { return; }
            if (!AutomaticInput)
            {
                Stick.Poll();
                if (Application.isFocused && Input.GetKeyDown(KeyCode.Space)) { Jump(); }
                return;
            }
            double now = Time.unscaledTimeAsDouble;
            if (now >= _nextAutoChange)
            {
                _autoDirection = UnityEngine.Random.insideUnitCircle;
                _nextAutoChange = now + UnityEngine.Random.Range(.45f, 1.25f);
                if (UnityEngine.Random.value < .35f) { Jump(); }
            }
            Stick.ShowDirection(_autoDirection);
        }

        internal void ReleaseStick()
        {
            if (OnlineMode && Session.ArenaMatch) { Session.PollHeldButtons(); }
        }

        internal void Menu()
        {
            if (OnlineMode)
            {
                Session.Frame -= Frame;
                Session.Changed -= Refresh;
                Session.Dispose();
            }
            AutomaticInput = false;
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
            _running = false;
            _arenaStopped = false;
            ClientFrame = null;
            _playback.Reset(0);
            _arenaPlayback.Reset();
            _previous = _current = Array.Empty<ObservedBody>();
        }

        private void Frame()
        {
            if (!Session.Tick.HasValue) { return; }
            bool reset = _generation != Session.Generation || Session.Status != "Running" || Session.Paused ||
                Session.ArenaStopped || _arenaStopped;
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
            _arenaStopped = Session.ArenaStopped;
            _current = Session.Bodies;
            if (reset || !_running)
            {
                _playback.Reset(_to);
                _arenaPlayback.Reset();
            }
            if (Session.ArenaMatch) { _arenaPlayback.Observe(_to, _current, Session.Clock.ReceivedAt); }
            _running = Session.Status == "Running" && !Session.Paused;
            if (_running && !Session.ArenaMatch && Session.MotionFrame != null && Session.Seat.HasValue)
            { _playback.Frame(Session.MotionFrame, Session.Seat.Value, _to, Session.Clock.ReceivedAt); }
            // Coalesce arena snapshots and sample this frame's controls before forward prediction.
            if (!Session.ArenaMatch || _arenaStopped) { Draw(); }
        }

        internal void Update()
        {
            if (OnlineMode)
            {
                SampleArenaControls();
                Session.Benchmark?.SampleInput();
                Session.UpdateNetwork();
                if (!Session.ArenaMatch && Input.GetMouseButtonDown(0)) { HandlePointer(Input.mousePosition); }
            }
            Draw();
            if (OnlineMode) { MatchUpdated?.Invoke(); }
        }

        internal void HandlePointer(Vector2 screen)
        {
            if (_display != null) { _app.SelectBodyAt(_display, screen); }
        }

        private void Draw()
        {
            if (_display == null) { return; }
            if (_arenaStopped)
            {
                ClientFrame = _to;
                _display.Draw(_to, _current, _to, _current, 1, players: Session.MotionFrame!.Players);
                return;
            }
            double now = Time.unscaledTimeAsDouble;
            var clock = Session.Clock;
            var prediction = Session.PredictThrough(Session.DisplayTarget(now));
            if (prediction != null && Session.PredictedBallTick is long predictedTick)
            { Session.Benchmark?.Forecast(predictedTick, prediction); }
            float fraction = _to == _from ? 1 : Mathf.Clamp01((float)(clock.ElapsedSteps(now) / (_to - _from)));
            double ordinaryTick = _from + (_to - _from) * (double)fraction;
            if (Session.ArenaMatch)
            {
                _arenaPlayback.Begin(now, _networkPlaybackDelay, _minimumSeparationPlaybackSpeed,
                    Session.LocalPrediction, prediction);
                ClientFrame = Session.PredictedBallTick ?? (long)_arenaPlayback.Tick;
                _display.Draw(_from, _previous, _to, _current, fraction, players: Session.MotionFrame!.Players,
                    arenaPlayback: _arenaPlayback);
                return;
            }
            ClientFrame = Session.PredictedBallTick ?? (long)ordinaryTick;
            Session.SampleConfirmed(_from, _previous, ordinaryTick, now);
            _playback.BeginDraw(now, ordinaryTick, prediction, Session.LocalPrediction, Session.ConfirmedPlayback);
            float blend = 1f - Mathf.Exp(-Mathf.Max(Time.unscaledDeltaTime, 0.001f) * 45f);
            _display.Draw(_from, _previous, _to, _current, fraction, blend, _playback);
        }

        private void OnDisable()
        {
            Menu();
            if (_app != null) { _app.Detach(this); }
        }
    }
}
