#nullable enable
using System;
using System.Collections.Generic;
using AiNative.Physics;
using AiNative.PhysicsSandbox.Multiplayer.Protocol;
using Command = AiNative.PhysicsSandbox.Multiplayer.Protocol.Wire.Command;
using UnityEngine;

namespace AiNative.Examples.PhysicsPlay
{
    public sealed class SandboxFrontend : MonoBehaviour
#if UNITY_EDITOR
        , AiNative.Unity.ITrialTarget
#endif
    {
#if UNITY_EDITOR
        public AiNative.Unity.TrialControls? TrialControls => Local?.Trials;
#endif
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
        internal LocalArenaMatch? Local { get; private set; }
        internal bool CanSteer => Local?.CanSteer ?? (OnlineMode && Session.CanSteer);
        internal int JumpCooldown => Local?.Cooldown ?? Session.JumpCooldownSeconds;
        internal SandboxRemoteSession Session { get; private set; } = null!;
        internal Bounds? ArenaFloor => _display?.ArenaFloor;
        internal double NetworkPlaybackTick => _arenaPlayback.Tick;
        internal double PresentedTick(ulong body) => _arenaPlayback.PresentedTick(body);
        internal bool FollowsPrediction(ulong body) => _arenaPlayback.FollowsPrediction(body);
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

        internal void Single()
        {
            if (_app.State != SandboxLoadState.Ready || OnlineMode || Local != null) { return; }
            Local = new LocalArenaMatch((ulong)DateTime.UtcNow.Ticks);
#if UNITY_EDITOR
            Local.Trials.Switched += RedrawTrial;
#endif
            _display = new SandboxDisplay(transform, _box, _sphere);
            _display.Root.SetActive(true);
            Local.Draw(_display);
            Changed?.Invoke();
        }

#if UNITY_EDITOR
        private void RedrawTrial()
        {
            // 编辑器可能仍在暂停。切换提交后立即让场景和 HUD 反映同一个恢复帧。
            Local!.Draw(_display!);
            MatchUpdated?.Invoke();
        }
#endif

        internal void Online() => Online(_app.Messages);

        internal void Online(AiNative.UnityCore.Network.IMessageClient client)
        {
            if (_app.State != SandboxLoadState.Ready || OnlineMode || Local != null) { return; }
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
            if (Local != null) { Local.Jump(); return; }
            if (OnlineMode && Stick != null && Stick.isActiveAndEnabled && Session.CanSteer && Session.CanSendInput &&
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
                if (OnlineMode && Session.CanSendInput) { Session.PollHeldButtons(); }
            }
        }

        private void SampleArenaControls()
        {
            if (Stick == null || !Stick.isActiveAndEnabled || !CanSteer) { return; }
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
#if UNITY_EDITOR
            if (Local != null) { Local.Trials.Switched -= RedrawTrial; }
#endif
            Local?.Dispose();
            Local = null;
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
            _arenaPlayback.Reset();
            _previous = _current = Array.Empty<ObservedBody>();
        }

        private void Frame()
        {
            if (!Session.Tick.HasValue) { return; }
            bool reset = _generation != Session.Generation || Session.Status != "Running" ||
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
                _arenaPlayback.Reset();
            }
            if (!Session.ArenaMatch) { return; }
            _arenaPlayback.Observe(_to, _current, Session.Clock.ReceivedAt);
            _running = Session.Status == "Running";
            if (_arenaStopped) { DrawOnline(); }
        }

        internal void Update()
        {
            if (Local != null)
            {
                SampleArenaControls();
                Local.Update(Time.deltaTime, Stick?.Sample ?? Vector2Int.zero);
                Local.Draw(_display!);
            }
            else if (OnlineMode)
            {
                SampleArenaControls();
#if UNITY_EDITOR || AINATIVE_ACCEPTANCE
                Session.Benchmark?.SampleInput();
#endif
                Session.UpdateNetwork();
                DrawOnline();
            }
            else { return; }
            MatchUpdated?.Invoke();
        }

        private void DrawOnline()
        {
            if (_display == null || !Session.ArenaMatch) { return; }
            var seats = Session.MotionFrame!.Players;
            if (_arenaStopped)
            {
                ClientFrame = _to;
                _display.Draw(_current, _current, 1, seats);
                return;
            }
            double now = Time.unscaledTimeAsDouble;
            var prediction = Session.PredictThrough(Session.DisplayTarget(now));
#if UNITY_EDITOR || AINATIVE_ACCEPTANCE
            if (prediction != null && Session.PredictedBallTick is long predictedTick)
            { Session.Benchmark?.Forecast(predictedTick, prediction); }
#endif
            float fraction = _to == _from ? 1 : Mathf.Clamp01((float)(Session.Clock.ElapsedSteps(now) / (_to - _from)));
            _arenaPlayback.Begin(now, _networkPlaybackDelay, _minimumSeparationPlaybackSpeed,
                Session.LocalPrediction, prediction);
            ClientFrame = Session.PredictedBallTick ?? (long)_arenaPlayback.Tick;
            _display.Draw(_previous, _current, fraction, seats, _arenaPlayback);
        }

        private void OnDisable()
        {
            Menu();
            if (_app != null) { _app.Detach(this); }
        }
    }
}
