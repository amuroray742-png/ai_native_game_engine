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

#if UNITY_EDITOR
        internal TrialControls Trials { get; }
#endif

        internal LocalArenaMatch(ulong seed)
        {
            var module = new ArenaModule(new JoltWorldFactory(), "ainative_jolt");
            var scenario = JsonData.Parse(File.ReadAllBytes(Path.Combine(Application.streamingAssetsPath, "physics.scenario.json")));
            var config = new GameRegistry(module).ReadScenario(scenario).Configuration;
            var local = ArenaModule.Configuration(new[] { 0, 1, 2, 3 }, ArenaModule.ReadRules(config),
                ArenaModule.ReadWorkerThreads(config));
            var game = module.CreatePlay(local, seed);
            _host.Replace(() => game);
#if UNITY_EDITOR
            Trials = new TrialControls(module, game, local, () => SandboxIdentity.Read(module), (next, _) =>
            {
                _host.Replace(() => (ArenaHost)next);
                SyncSeats();
                var player = State.Players[0];
                _lastStick = new Vector2Int(player.StickX, player.StickZ);
                HudChanged = true;
            }, () => JsonData.Require(!_jump, "PendingCommands", "$.jump"));
            _host.InputRecorded = command => Trials.Active?.Submitted(module.EncodePlayCommand(command));
#endif
            SyncSeats();
        }

        internal ArenaView State => _host.Realtime!.Current.State;
        internal IReadOnlyList<ArenaSeat> Seats => _seats;
        internal bool HudChanged { get; private set; }
        internal bool CanSteer => !State.OutcomeTick.HasValue && _seats[0].Lives > 0;
        internal int Cooldown => (int)Math.Ceiling(Math.Max(0, _seats[0].NextJumpTick - State.Tick) /
            (double)ArenaRules.TicksPerSecond);
        internal void Jump() { if (CanSteer && Cooldown == 0) { _jump = true; } }

        internal void Update(double elapsed, Vector2Int stick)
        {
            HudChanged = false;
            if (State.OutcomeTick.HasValue) { return; }
            int cooldown = Cooldown;
            if (CanSteer && (_jump || stick != _lastStick))
            {
                _host.Submit(new ArenaInput(0, stick.x, stick.y, _jump));
                _lastStick = stick;
            }
            _jump = false;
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
            while (_host.Realtime!.TakeEvents() != null) { }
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
