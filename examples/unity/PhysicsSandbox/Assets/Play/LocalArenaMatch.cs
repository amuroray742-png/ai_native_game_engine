#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using AiNative.Hosting;
using AiNative.Physics.Jolt;
using AiNative.PhysicsSandbox;
using AiNative.PhysicsSandbox.Hosting;
using AiNative.PhysicsSandbox.Multiplayer.Protocol;
using AiNative.PhysicsSandbox.Multiplayer.Protocol.Wire;
using AiNative.Unity;
using UnityEngine;

namespace AiNative.Examples.PhysicsPlay
{
    internal sealed class LocalArenaMatch : IDisposable
    {
        private readonly PlayHost<ArenaInput, ArenaView> _host = new();
        private readonly ArenaSeat[] _seats = { new(), new(), new(), new() };
        private readonly Vector2Int[] _inputs = new Vector2Int[ArenaRules.MaxPlayers];
        private long _nextBotDecision;
        private bool _jump;

        internal LocalArenaMatch(ulong seed)
        {
            var module = new ArenaModule(new JoltWorldFactory(), "ainative_jolt");
            var scenario = JsonData.Parse(File.ReadAllBytes(Path.Combine(Application.streamingAssetsPath, "physics.scenario.json")));
            var config = new GameRegistry(module).ReadScenario(scenario).Configuration;
            _host.Replace(() => module.CreatePlay(new[] { 0, 1, 2, 3 }, seed, ArenaModule.ReadRules(config),
                ArenaModule.ReadWorkerThreads(config)));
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
            if (CanSteer) { SetInput(0, stick, _jump); }
            _jump = false;
            if (State.Tick >= _nextBotDecision)
            {
                for (int seat = 1; seat < _seats.Length; seat++)
                {
                    if (_seats[seat].Lives > 0) { SteerBot(seat); }
                }
                _nextBotDecision = State.Tick + 12;
            }
            long tick = State.Tick;
            _host.Pump(elapsed, false);
            if (State.Tick == tick) { return; }
            HudChanged = State.OutcomeTick.HasValue;
            SyncSeats();
            HudChanged |= cooldown != Cooldown;
            // The HUD reads the current scoreboard directly.
            while (_host.Realtime!.TakeEvents() != null) { }
        }

        private void SetInput(int seat, Vector2Int direction, bool jump)
        {
            if (!jump && direction == _inputs[seat]) { return; }
            _host.Submit(new ArenaInput(seat, direction.x, direction.y, jump));
            _inputs[seat] = direction;
        }

        private void SteerBot(int seat)
        {
            var position = Position(_seats[seat].BodyId);
            Vector2 heading = Vector2.zero;
            float nearest = float.PositiveInfinity;
            foreach (var other in _seats)
            {
                if (other.Seat == seat || other.Lives == 0) { continue; }
                Vector2 offset = Position(other.BodyId) - position;
                if (offset.sqrMagnitude >= nearest) { continue; }
                nearest = offset.sqrMagnitude;
                heading = offset.normalized;
            }
            SandboxInputFrame.QuantizeStick(heading.x, heading.y, out int x, out int z);
            SetInput(seat, new Vector2Int(x, z), nearest < 4 && State.Tick >= _seats[seat].NextJumpTick);
        }

        private Vector2 Position(ulong id)
        {
            foreach (var body in State.Bodies)
            {
                if (body.Id == id) { return new Vector2(body.Position.X, body.Position.Z); }
            }
            throw new InvalidOperationException("Missing active player ball " + id);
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
