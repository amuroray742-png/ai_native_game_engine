#if UNITY_EDITOR || AINATIVE_ACCEPTANCE
#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using AiNative.Physics;
using UnityEngine;
using Unity.Profiling;
using UnityEngine.Profiling;
using UnityEngine.Rendering;
using V = System.Numerics.Vector3;

namespace AiNative.Examples.PhysicsPlay
{
    // 按需启用的四 Player 探针。每个席位收到相同的 20 次脚本起跳输入。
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
        private readonly List<string> _rows = new() { "kind,trial,tick,target,neutral,value,forward_steps,replay_steps,matched,rebased,forward_ms,replay_ms" };
        private readonly FrameTiming[] _timing = new FrameTiming[1];
        // 在采样结束后再格式化整帧统计，避免长局中保留每帧的 CSV 字符串。
        private readonly List<FrameSample> _frames = new(16384);
        private struct FrameSample
        {
            public int Frame, Collections;
            public long Tick, Managed, Unity;
            public double Interval;
            public double? Cpu, Gpu;
            public long? Allocated, Pause;
            public uint Worlds;

            public string Csv() => FormattableString.Invariant($"{Frame},{Tick},{Interval:R},{Cpu:R},{Gpu:R},{Managed},{Unity},{Collections},{Allocated},{Pause},{Worlds}");
        }
        private ProfilerRecorder _allocated = ProfilerRecorder.StartNew(ProfilerCategory.Memory, "GC Allocated In Frame");
        private ProfilerRecorder _paused = ProfilerRecorder.StartNew(ProfilerCategory.Scripts, "GC.Collect");
        private double _previousFrame;
        private ulong _lastTimestamp;
        private int _trial, _neutral, _lastRender = -1;
        private long _sampleTime, _cpu, _target;
        private long _forwardTime, _replayTime, _lastForward, _lastReplay, _lastMatched, _lastRebased;
        private float _startY;
        private bool _visible, _applied, _localJump;
        internal bool Complete => _session.Tick >= First + Trials * Period;

        internal ArenaPredictionBenchmark(SandboxFrontend game, ulong ball, int seat, string output)
        {
            _game = game;
            _session = game.Session;
            _ball = ball;
            _seat = seat;
            _output = output;
            _session.SimulatedLatency.UplinkMilliseconds = seat == 1 ? 60 : 0;
            _session.SimulatedLatency.DownlinkMilliseconds = seat == 1 ? 80 : seat == 2 ? 350 : 0;
            _session.Benchmark = this;
            _session.Frame += Observe;
            RenderPipelineManager.endCameraRendering += Rendered;
        }

        internal void SampleInput()
        {
            if (_trial >= Trials || _session.Tick < First + _trial * Period) { return; }
            if (_trial > 0 && (!_visible || !_applied)) { return; }
            if (!_session.CanSendInput || _session.JumpCooldownSeconds != 0) { return; }
            _trial++;
            _target = _session.ArenaInputTarget!.Value;
            _startY = _game.ArenaBody(_ball).position.y;
            _visible = _applied = _localJump = false;
            _sampleTime = Stopwatch.GetTimestamp();
            _game.Jump();
            Row("input", _session.Tick!.Value, 0);
        }

        private void Observe()
        {
            long tick = _session.Tick!.Value;
            _neutral = _session.Bodies.Count(b => b.Dynamic) - _session.MotionFrame!.Players.Count(p => p.Lives > 0);
            if (_seat == 2) { _session.SimulatedLatency.DownlinkMilliseconds = 350 + (int)((tick / 15) % 3 - 1) * 30; }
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
            if (!_localJump && _trial > 0 && _session.LocalPrediction?.LastPredictedJump is long jumped && jumped >= _target)
            {
                Row("predicted_jump", jumped, jumped - _target);
                _localJump = true;
            }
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
            CaptureFrame();
            if (_trial > 0)
            {
                long forward = _session.ForwardSteps - _lastForward, replay = _session.CorrectionSteps - _lastReplay;
                long matched = _session.MatchedSnapshots - _lastMatched, rebased = _session.RebasedSnapshots - _lastRebased;
                _rows.Add(FormattableString.Invariant($"cpu_ms,{_trial},{_session.Tick!.Value},{_target},{_neutral},{Milliseconds(_cpu):R},{forward},{replay},{matched},{rebased},{Milliseconds(_forwardTime):R},{Milliseconds(_replayTime):R}"));
            }
            _lastForward = _session.ForwardSteps;
            _lastReplay = _session.CorrectionSteps;
            _lastMatched = _session.MatchedSnapshots;
            _lastRebased = _session.RebasedSnapshots;
            _cpu = _forwardTime = _replayTime = 0;
        }

        // 计时器会延后几帧返回。只统计新样本，空字段表示平台未提供测量。
        private void CaptureFrame()
        {
            double now = Time.realtimeSinceStartupAsDouble;
            FrameTimingManager.CaptureFrameTimings();
            double? cpu = null, gpu = null;
            if (FrameTimingManager.GetLatestTimings(1, _timing) == 1 && _timing[0].frameStartTimestamp != _lastTimestamp)
            {
                _lastTimestamp = _timing[0].frameStartTimestamp;
                if (_timing[0].cpuFrameTime > 0) { cpu = _timing[0].cpuFrameTime; }
                if (_timing[0].gpuFrameTime > 0) { gpu = _timing[0].gpuFrameTime; }
            }
            if (_previousFrame > 0)
            {
                long? allocated = _allocated.Valid && _allocated.Count > 0 ? _allocated.LastValue : null;
                long? pause = _paused.Valid && _paused.Count > 0 ? _paused.LastValue : null;
                long managed = GC.GetTotalMemory(false);
                long unity = Profiler.GetTotalAllocatedMemoryLong();
                uint worlds = AiNative.Physics.Jolt.JoltWorldFactory.ActiveWorldCount;
                _frames.Add(new FrameSample
                {
                    Frame = _lastRender, Tick = _session.Tick!.Value, Interval = (now - _previousFrame) * 1000,
                    Cpu = cpu, Gpu = gpu, Managed = managed, Unity = unity, Collections = GC.CollectionCount(0),
                    Allocated = allocated, Pause = pause, Worlds = worlds
                });
            }
            _previousFrame = now;
        }

        private void Row(string kind, long tick, double value) =>
            _rows.Add(FormattableString.Invariant($"{kind},{_trial},{tick},{_target},{_neutral},{value:R},,,,,,"));
        private static double Milliseconds(long ticks) => ticks * 1000d / Stopwatch.Frequency;
        internal Timing Measure() => new Timing(this, null);
        internal Timing MeasureSteps(bool replay) => new Timing(this, replay);
        internal readonly struct Timing : IDisposable
        {
            private readonly ArenaPredictionBenchmark _owner;
            private readonly long _begin, _initialSteps;
            private readonly bool? _replay;
            internal Timing(ArenaPredictionBenchmark owner, bool? replay)
            {
                _owner = owner;
                _replay = replay;
                _initialSteps = replay == true ? owner._session.CorrectionSteps : owner._session.ForwardSteps;
                _begin = Stopwatch.GetTimestamp();
            }
            public void Dispose()
            {
                long elapsed = Stopwatch.GetTimestamp() - _begin;
                if (!_replay.HasValue) { _owner._cpu += elapsed; }
                else if (_replay.Value && _owner._session.CorrectionSteps > _initialSteps) { _owner._replayTime += elapsed; }
                else if (!_replay.Value && _owner._session.ForwardSteps > _initialSteps) { _owner._forwardTime += elapsed; }
            }
        }

        internal void Save()
        {
            const string header = "frame,tick,intervalMs,cpuMs,gpuMs,managedBytes,unityBytes,collections,gcAllocBytes,gcPauseNs,worlds";
            File.WriteAllLines(Path.Combine(_output, $"timing-{_seat}.csv"), _frames.Select(f => f.Csv()).Prepend(header));
            File.WriteAllLines(Path.Combine(_output, $"bench-{_seat}.csv"), _rows);
            File.WriteAllLines(Path.Combine(_output, $"forecast-{_seat}.csv"), _poses);
            if (_trial != Trials || !_visible || !_applied) { throw new InvalidDataException("Incomplete jump benchmark."); }
        }
        public void Dispose()
        {
            _allocated.Dispose();
            _paused.Dispose();
            _session.Benchmark = null;
            _session.Frame -= Observe;
            RenderPipelineManager.endCameraRendering -= Rendered;
            _session.SimulatedLatency.DownlinkMilliseconds = _session.SimulatedLatency.UplinkMilliseconds = 0;
        }
    }
}
#endif
