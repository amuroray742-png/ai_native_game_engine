#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using AiNative.Physics;
using UnityEngine;
using UnityEngine.Rendering;
using V = System.Numerics.Vector3;

namespace AiNative.Examples.PhysicsPlay
{
    // Opt-in four-Player probe. Each seat receives the same 20 scripted jump edges.
    internal sealed class ArenaPredictionBenchmark : IDisposable
    {
        private const int First = 180, Period = 360, Trials = 20;
        private readonly SandboxFrontend _game;
        private readonly SandboxRemoteSession _session;
        private readonly ulong _ball;
        private readonly int _seat;
        private readonly string _output;
        private readonly HashSet<long> _forecasts = new();
        private readonly List<string> _poses = new() { "trial,tick,target,x,y,z" };
        private readonly List<string> _rows = new() { "kind,trial,tick,target,neutral,value" };
        private int _trial, _neutral, _lastRender = -1;
        private long _sampleTime, _cpu, _target;
        private float _startY;
        private bool _visible, _applied;
        internal bool Complete => _session.Tick >= First + Trials * Period;

        internal ArenaPredictionBenchmark(SandboxFrontend game, ulong ball, int seat, string output)
        {
            _game = game;
            _session = game.Session;
            _ball = ball;
            _seat = seat;
            _output = output;
            _session.SimulatedUplinkMs = seat == 1 ? 60 : 0;
            _session.SimulatedDownlinkMs = seat == 1 ? 80 : seat == 2 ? 350 : 0;
            _session.Benchmark = this;
            _session.Frame += Observe;
            RenderPipelineManager.endCameraRendering += Rendered;
        }

        internal void SampleInput()
        {
            if (_trial >= Trials || _session.Tick < First + _trial * Period) { return; }
            if (_trial > 0 && (!_visible || !_applied)) { return; }
            if (!_session.CanSteer || !_session.CanPush || _session.JumpCooldownSeconds != 0) { return; }
            _trial++;
            _target = _session.ArenaInputTarget!.Value;
            _startY = _game.ArenaBody(_ball).position.y;
            _visible = _applied = false;
            _sampleTime = Stopwatch.GetTimestamp();
            _game.Jump();
            Row("input", _session.Tick!.Value, 0);
        }

        private void Observe()
        {
            long tick = _session.Tick!.Value;
            _neutral = _session.Bodies.Count(b => b.Dynamic) - _session.MotionFrame!.Players.Count(p => p.Lives > 0);
            if (_seat == 2) { _session.SimulatedDownlinkMs = 350 + (int)((tick / 15) % 3 - 1) * 30; }
            if (_trial == 0) { return; }
            long jump = _session.NextJumpTick - AiNative.PhysicsSandbox.ArenaRules.JumpCooldownSteps;
            if (!_applied && jump >= _target)
            {
                Row("authority", jump, jump - _target);
                _applied = true;
            }
        }

        internal void Forecast(long tick, IReadOnlyList<ObservedBody> bodies)
        {
            if (_trial == 0 || tick < _target - 24 || tick > _target + 60 || tick <= _session.Tick ||
                !_forecasts.Add(tick)) { return; }
            foreach (var body in bodies)
            {
                if (body.Id != _ball) { continue; }
                V p = body.Position;
                _poses.Add(FormattableString.Invariant($"{_trial},{tick},{_target},{p.X:R},{p.Y:R},{p.Z:R}"));
                return;
            }
        }

        private void Rendered(ScriptableRenderContext context, Camera camera)
        {
            if (camera.cameraType != CameraType.Game || _lastRender == Time.frameCount) { return; }
            _lastRender = Time.frameCount;
            if (_trial > 0 && !_visible && _game.ArenaBody(_ball).position.y >= _startY + .01f)
            {
                Row("jump_ms", _session.Tick!.Value, Milliseconds(Stopwatch.GetTimestamp() - _sampleTime));
                _visible = true;
            }
            if (_trial > 0) { Row("cpu_ms", _session.Tick!.Value, Milliseconds(_cpu)); }
            _cpu = 0;
        }

        private void Row(string kind, long tick, double value) =>
            _rows.Add(FormattableString.Invariant($"{kind},{_trial},{tick},{_target},{_neutral},{value:R}"));
        private static double Milliseconds(long ticks) => ticks * 1000d / Stopwatch.Frequency;
        internal Timing Measure() => new Timing(this);
        internal readonly struct Timing : IDisposable
        {
            private readonly ArenaPredictionBenchmark _owner;
            private readonly long _begin;
            internal Timing(ArenaPredictionBenchmark owner) { _owner = owner; _begin = Stopwatch.GetTimestamp(); }
            public void Dispose() => _owner._cpu += Stopwatch.GetTimestamp() - _begin;
        }

        internal void Save()
        {
            File.WriteAllLines(Path.Combine(_output, $"bench-{_seat}.csv"), _rows);
            File.WriteAllLines(Path.Combine(_output, $"forecast-{_seat}.csv"), _poses);
            if (_trial != Trials || !_visible || !_applied) { throw new InvalidDataException("Incomplete jump benchmark."); }
        }
        public void Dispose()
        {
            _session.Benchmark = null;
            _session.Frame -= Observe;
            RenderPipelineManager.endCameraRendering -= Rendered;
            _session.SimulatedDownlinkMs = _session.SimulatedUplinkMs = 0;
        }
    }
}
