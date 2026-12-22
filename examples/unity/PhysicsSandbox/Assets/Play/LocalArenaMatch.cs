#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using AiNative.Hosting;
using AiNative.Physics.Jolt;
using AiNative.PhysicsSandbox;
using AiNative.PhysicsSandbox.Hosting;
using AiNative.PhysicsSandbox.Multiplayer.Protocol.Wire;
using AiNative.Unity;
using UnityEngine;

namespace AiNative.Examples.PhysicsPlay
{
    internal sealed class LocalArenaMatch : IDisposable
    {
        private static readonly Func<ArenaView, IReadOnlyList<ArenaInput>> BotInputs = ArenaBots.Decide;
        private static readonly Predicate<ArenaView> MatchEnded = state => state.OutcomeTick.HasValue;
        private readonly PlayHost<ArenaInput, ArenaView> _host = new();
        private readonly ArenaSeat[] _seats = { new(), new(), new(), new() };
        private Vector2Int _lastStick;
        private bool _jump;
#if UNITY_EDITOR || DEVELOPMENT_BUILD || AINATIVE_ACCEPTANCE
        internal Func<AiNative.Input.InputHistory?>? History;
        private readonly Dictionary<long, (long Session, long Request)> _submitted = new();
#endif

#if UNITY_EDITOR
        internal TrialControls Trials { get; }
        internal System.Action? RequireIdle { get; set; }
#endif

        private ArenaHost _game;
        private readonly SandboxIdentity _identity = new();
        private readonly ArenaModule _module;
        private System.Text.Json.JsonElement _config;
        internal ulong Seed { get; }
        internal bool CanCapture
        {
            get
            {
#if UNITY_EDITOR
                if (!Trials.CanSaveProgress) { return false; }
#endif
                return !_jump && !_host.IsFaulted && _game.Pending == 0 &&
                    (State.OutcomeTick.HasValue || _host.Interpolation < 1);
            }
        }

        internal byte[] Capture()
        {
            if (!CanCapture) { throw new InvalidOperationException("Only a settled, non-experimental match can be saved."); }
            return JsonData.CanonicalBytes(StateCodec.Encode(_module, _config, _game, _identity.Current(_module)));
        }

        internal LocalArenaMatch(ulong seed, byte[]? snapshot = null)
        {
            var module = new ArenaModule(new JoltWorldFactory(), "ainative_jolt");
            var scenario = JsonData.Parse(File.ReadAllBytes(Path.Combine(Application.streamingAssetsPath, "physics.scenario.json")));
            var config = new GameRegistry(module).ReadScenario(scenario).Configuration;
            var local = ArenaModule.Configuration(new[] { 0, 1, 2, 3 }, ArenaModule.ReadRules(config),
                ArenaModule.ReadWorkerThreads(config));
            Seed = seed;
            _module = module;
            _config = local;
            ArenaHost game;
            if (snapshot == null) { game = module.CreatePlay(local, seed); }
            else
            {
                SnapshotData saved = StateCodec.Read(JsonData.Parse(snapshot), new GameRegistry(module));
                JsonData.Require(JsonData.Hash(local) == JsonData.Hash(saved.Configuration), "ConfigurationMismatch", "$.configuration");
                game = (ArenaHost)StateCodec.Restore(saved, _identity.Current(module));
            }
            _game = game;
            try
            {
                _host.Replace(() => game);
#if UNITY_EDITOR
            Trials = new TrialControls(module, game, local, () => _identity.Current(module), (next, configuration) =>
            {
                _host.Replace(() => (ArenaHost)next);
                _game = (ArenaHost)next;
                _config = configuration;
                _submitted.Clear();
                SyncSeats();
                var player = State.Players[0];
                _lastStick = new Vector2Int(player.StickX, player.StickZ);
                HudChanged = true;
            }, () =>
            {
                JsonData.Require(!_jump, "PendingCommands", "$.jump");
                RequireIdle?.Invoke();
            });
            _host.InputRecorded = command => Trials.Active?.Submitted(module.EncodePlayCommand(command));
#endif
                SyncSeats();
                if (snapshot != null)
                {
                    _lastStick = new Vector2Int(State.Players[0].StickX, State.Players[0].StickZ);
                }
            }
            catch
            {
                _host.Dispose();
                throw;
            }
        }

        internal ArenaView State => _host.Realtime!.Current.State;
        internal IReadOnlyList<ArenaSeat> Seats => _seats;
        internal bool HudChanged { get; private set; }
        internal bool CanSteer => !State.OutcomeTick.HasValue && _seats[0].Lives > 0;
        internal bool CanJump => CanSteer && ArenaRules.JumpReady(State.Tick + 1, _seats[0].NextJumpTick);
        internal int Cooldown => (int)Math.Ceiling(Math.Max(0, _seats[0].NextJumpTick - (State.Tick + 1)) /
            (double)ArenaRules.TicksPerSecond);
        internal void Jump() { if (CanJump) { _jump = true; } }

        internal void Update(double elapsed, Vector2Int stick)
        {
            HudChanged = false;
            if (State.OutcomeTick.HasValue) { return; }
            int cooldown = Cooldown;
#if UNITY_EDITOR || DEVELOPMENT_BUILD || AINATIVE_ACCEPTANCE
            var history = History?.Invoke();
            history?.Add(new AiNative.Input.InputRecord { Stage = AiNative.Input.InputStage.Decision,
                Action = "jump", Tick = State.Tick + 1, Sequence = _host.Realtime!.Current.Submitted + _submitted.Count + 1,
                X = _lastStick.x, Y = _lastStick.y, Flag = CanSteer, Other = cooldown });
#endif
            if (CanSteer && (_jump || stick != _lastStick))
            {
                long sequence = _host.Submit(new ArenaInput(0, stick.x, stick.y, _jump));
#if UNITY_EDITOR || DEVELOPMENT_BUILD || AINATIVE_ACCEPTANCE
                if (history != null)
                {
                    _submitted[sequence] = (history.Session, history.Request);
                    history.Add(new AiNative.Input.InputRecord { Stage = AiNative.Input.InputStage.Command, Detail = "ArenaInput",
                        Sequence = sequence, Tick = State.Tick + 1, X = stick.x, Y = stick.y, Flag = _jump, Other = cooldown });
                }
#endif
                _lastStick = stick;
            }
            _jump = false;
            // A pause can leave whole catch-up steps in the host. Do not spend them to make a save possible.
            if (elapsed == 0) { return; }
            long tick = State.Tick;
#if UNITY_EDITOR
            if (Trials.Active is MatchTrials recording)
            {
                _host.Pump(elapsed, false, _ => recording.Advanced(), BotInputs, MatchEnded);
            }
            else
#endif
            {
                _host.Pump(elapsed, false, stepCompleted: null, collectStepInputs: BotInputs, shouldStop: MatchEnded);
            }
            if (State.Tick == tick) { return; }
            HudChanged = State.OutcomeTick.HasValue;
            SyncSeats();
            HudChanged |= cooldown != Cooldown;
            // HUD 直接读取当前记分板。
            while (_host.Realtime!.TakeEvents() is PresentationEvents batch)
            {
#if UNITY_EDITOR || DEVELOPMENT_BUILD || AINATIVE_ACCEPTANCE
                for (int i = 0; i < batch.Inputs.Count; i++)
                {
                    var input = batch.Inputs[i];
                    if (!_submitted.Remove(input.Sequence, out var source)) { continue; }
                    history?.Add(new AiNative.Input.InputRecord { Stage = AiNative.Input.InputStage.Settled,
                        Tick = batch.Tick, Sequence = input.Sequence, Session = source.Session, Request = source.Request,
                        Flag = input.Result.Succeeded });
                }
#endif
            }
        }

        private void SyncSeats()
        {
            foreach (var player in State.Players)
            {
                var seat = _seats[player.Seat];
                HudChanged |= seat.Lives != player.Lives;
                seat.Seat = player.Seat;
                seat.BodyId = player.BodyId;
                seat.Lives = player.Lives;
                seat.NextJumpTick = player.NextJumpTick;
            }
        }

        internal void Draw(SandboxDisplay display) =>
            display.Draw(_host.Realtime!.Previous.State.Bodies, State.Bodies,
                State.OutcomeTick.HasValue ? 1 : (float)_host.Interpolation, _seats);

        public void Dispose() => _host.Dispose();
    }
}
