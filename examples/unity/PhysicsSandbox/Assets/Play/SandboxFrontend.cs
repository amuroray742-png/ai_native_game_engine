#nullable enable
using System;
using System.Collections.Generic;
using AiNative.Physics;
using AiNative.Input;
using AiNative.Unity.Input;
using AiNative.PhysicsSandbox.Multiplayer.Protocol;
using Command = AiNative.PhysicsSandbox.Multiplayer.Protocol.Wire.Command;
using UnityEngine;

namespace AiNative.Examples.PhysicsPlay
{
    [DefaultExecutionOrder(100)]
    public sealed partial class SandboxFrontend : MonoBehaviour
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
        private bool _jumpQueued;
        private int _navigation;
        private IDisposable? _block;
        private string? _blockReason;
        internal DeviceInput Devices => _app.Controls.Devices;
        internal SandboxStick? Stick { get; set; }
        internal bool AutomaticInput { get; private set; }
        private Vector2 _autoDirection;
        private double _nextAutoChange;
        private readonly Command _move = new Command();
        internal LocalArenaMatch? Local { get; private set; }
        internal bool CanSteer => Local?.CanSteer ?? (OnlineMode && Session.CanSteer);
        internal bool CanJump => Local?.CanJump ?? (OnlineMode && Session.CanJump);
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
#if UNITY_EDITOR || DEVELOPMENT_BUILD || AINATIVE_ACCEPTANCE
            _app.Controls.ReleaseVirtual = device => Stick?.ReleaseDevice(device);
            _app.Controls.Tick = () => OnlineMode ? Session.Tick : Local?.State.Tick;
            _app.Controls.Conditions = new[] { "MainMenu.Ready", "Battle.Ready", "Battle.Moving", "Battle.Jumped",
                "Battle.Stopped", "ExitConfirm.Visible", "MainMenu.Released" };
            _app.Controls.Condition = ObserveInput;
            _app.Controls.Translate = TranslateInput;
#endif
        }

#if UNITY_EDITOR || DEVELOPMENT_BUILD || AINATIVE_ACCEPTANCE
        private bool ObserveInput(string condition) => condition switch
        {
            "MainMenu.Ready" => _app.State == SandboxLoadState.Ready && !OnlineMode && Local == null,
            "MainMenu.Released" => !OnlineMode && Local == null && _display == null &&
                AiNative.Physics.Jolt.JoltWorldFactory.ActiveWorldCount == 0,
            "Battle.Ready" => CanSteer && _block == null,
            "Battle.Moving" => CanSteer && Stick != null && Stick.Sample != Vector2Int.zero,
            "Battle.Stopped" => Stick != null && Stick.Sample == Vector2Int.zero,
            "Battle.Jumped" => CanSteer && JumpCooldown > 0,
            "ExitConfirm.Visible" => _blockReason == "ExitConfirm",
            _ => false
        };

        private static InputRecord TranslateInput(InputFrame frame, bool ready)
        {
            var move = frame.Read(GameActions.Move);
            SandboxInputFrame.QuantizeStick(move.X, move.Y, out int x, out int z);
            return new InputRecord { Stage = InputStage.Command, Detail = "ArenaInput", X = x, Y = z,
                Flag = ready && frame.WasPressed(GameActions.Jump) };
        }
#endif

        internal void Initialize(GameObject box, GameObject sphere)
        {
            _box = box;
            _sphere = sphere;
        }

        internal void Single()
        {
            if (_app.State != SandboxLoadState.Ready || OnlineMode || Local != null || Loading) { return; }
            InstallLocal(new LocalArenaMatch((ulong)DateTime.UtcNow.Ticks));
        }

        private void InstallLocal(LocalArenaMatch candidate)
        {
            SandboxDisplay? staged = null;
            try
            {
                staged = new SandboxDisplay(transform, _box, _sphere);
                candidate.Draw(staged);
                staged.Root.SetActive(true);
            }
            catch
            {
                try { staged?.Dispose(); }
                finally { candidate.Dispose(); }
                throw;
            }
            _display = staged;
            _navigation++;
            Local = candidate;
            ResetSaveState();
#if UNITY_EDITOR || DEVELOPMENT_BUILD || AINATIVE_ACCEPTANCE
            Local.History = () => Devices.Player.History;
#endif
#if UNITY_EDITOR
            Local.RequireIdle = () => AiNative.Hosting.JsonData.Require(!HasPendingJump && !SaveBusy && !HasFailedPoint &&
                !HasPendingPosition && _app.Saves.Current?.UnresolvedCommit == null, "PendingCommands", "$.save");
            Local.Trials.Switched += RedrawTrial;
#endif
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
            if (_app.State != SandboxLoadState.Ready || OnlineMode || Local != null || Loading) { return; }
            Session = new SandboxRemoteSession(client, _inputResendIntervalSteps, ReadStick, _inputSlackSteps);
#if UNITY_EDITOR || DEVELOPMENT_BUILD || AINATIVE_ACCEPTANCE
            Session.History = () => Devices.Player.History;
#endif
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

        private bool HasPendingJump => _jumpQueued || Devices.Player.Buffer.Pending(GameActions.Jump) != 0;

        internal void RequestJump()
        {
            _jumpQueued = true;
            Devices.Button("JumpButton", true);
            Devices.Button("JumpButton", false);
        }

        internal void SetInputBlock(string? reason)
        {
            if (_blockReason == reason) { return; }
            _block?.Dispose();
            _blockReason = reason;
            _block = reason == null ? null : _app.Controls.UI.Block(reason);
            if (reason != null) { ReleaseStick(); }
        }

        internal void Jump()
        {
            if (Local != null) { Local.Jump(); return; }
            if (OnlineMode && Stick != null && Stick.isActiveAndEnabled && Session.CanJump)
            { Session.PressButton(AiNative.PhysicsSandbox.Multiplayer.Protocol.Wire.Action.Jump); }
        }

        internal void SetAutomaticInput(bool enabled)
        {
            if (AutomaticInput == enabled) { return; }
            AutomaticInput = enabled;
            InputSource source = enabled ? InputSource.Assistant : InputSource.Human;
            ControlMode mode = enabled ? ControlMode.Exclusive : ControlMode.Human;
            Devices.Player.SetControl(source, mode, GameActions.Move);
            Devices.Player.SetControl(source, mode, GameActions.Jump);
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
            bool steering = CanSteer && Stick != null && Stick.isActiveAndEnabled && _block == null;
            if (AutomaticInput && steering)
            {
                double now = Time.unscaledTimeAsDouble;
                if (now >= _nextAutoChange)
                {
                    _autoDirection = UnityEngine.Random.insideUnitCircle;
                    _nextAutoChange = now + UnityEngine.Random.Range(.45f, 1.25f);
                    if (UnityEngine.Random.value < .35f)
                    {
                        var jump = Devices.Source(GameActions.Jump, InputSource.Assistant);
                        jump.Set(true, Devices.SampleTime());
                        jump.Set(false, Devices.SampleTime());
                    }
                }
                Devices.Source(GameActions.Move, InputSource.Assistant).Set(
                    new System.Numerics.Vector2(_autoDirection.x, _autoDirection.y), Devices.SampleTime());
            }
            if (steering) { Devices.Stick("MoveStick", Stick!.Touch); }
            InputFrame frame = Devices.Sample();
            if (!steering) { return; }
            var move = frame.Read(GameActions.Move);
            Stick!.ShowDirection(new Vector2(move.X, move.Y));
            // 同一次采样只有一个目标步，多次快按不能泄漏至后续目标步。
            bool jumpRequested = false;
            while (Devices.Player.Buffer.TryConsume(GameActions.Jump)) { jumpRequested = true; }
            if (jumpRequested) { Jump(); }
            _jumpQueued = false;
        }

        internal void ReleaseStick()
        {
            if (Stick != null) { Stick.Release(); }
            Devices.Interrupt("ControlsReleased");
            if (OnlineMode && Session.ArenaMatch) { Session.PollHeldButtons(); }
        }

        internal void Menu()
        {
            _navigation++;
            _jumpQueued = false;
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
            ResetSaveState();
            if (_app != null && !_app.Controls.Devices.IsDisposed)
            {
                Devices.Player.Reclaim();
                Devices.Interrupt("Menu");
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
            if (_to > _from) { Devices.Player.Buffer.EndSteps(_to - _from); }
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
            if (_app == null || Devices.IsDisposed) { return; }
            if (_leaving || (Loading && Local != null)) { return; }
            SampleArenaControls();
            if (Local != null)
            {
                long before = Local.State.Tick;
                Local.Update(Time.deltaTime, Stick?.Sample ?? Vector2Int.zero);
                if (Local.State.Tick > before) { Devices.Player.Buffer.EndSteps(Local.State.Tick - before); }
                Local.Draw(_display!);
                PumpSaveRequests();
                if (Local == null) { return; }
            }
            else if (OnlineMode)
            {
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
            _block?.Dispose();
            _block = null;
            _blockReason = null;
#if UNITY_EDITOR || DEVELOPMENT_BUILD || AINATIVE_ACCEPTANCE
            if (_app != null)
            {
                _app.Controls.ReleaseVirtual = null;
                _app.Controls.Tick = null;
                _app.Controls.Condition = null;
                _app.Controls.Translate = null;
            }
#endif
            if (_app != null) { _app.Detach(this); }
        }
    }
}
