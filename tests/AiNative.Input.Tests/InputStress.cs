using System;
using System.Diagnostics;
using System.Numerics;
using AiNative.Input;
#if UNITY_EDITOR
using NUnit.Framework;
using Unity.Profiling;

namespace InputAcceptance
{
    public partial class DeviceTests
    {
        [Test]
#else
using Xunit;

namespace AiNative.Input.Tests
{
    [Collection("Input allocation")]
    public sealed class InputStress
    {
        [Fact]
#endif
        public void MeasureWarmInputWithAndWithoutDiagnostics()
        {
#if UNITY_EDITOR
            using var recorder = new ProfilerRecorder(ProfilerCategory.Memory, "GC.Alloc", 1024,
                ProfilerRecorderOptions.CollectOnlyOnCurrentThread);
            recorder.Start();
            GC.KeepAlive(new byte[1024]);
            recorder.Stop();
            Assert.Positive(recorder.Count, "Invalid GC.Alloc counter");
            RunAll();
#else
            Exception? fault = null;
            var worker = new System.Threading.Thread(() =>
            {
                try
                { RunAll(); }
                catch (Exception error) { fault = error; }
            });
            worker.Start();
            worker.Join();
            Assert.Null(fault);
#endif
        }

        private static void RunAll()
        {
#if !UNITY_EDITOR
            long calibration = GC.GetAllocatedBytesForCurrentThread();
            GC.KeepAlive(new byte[1024]);
            if (GC.GetAllocatedBytesForCurrentThread() - calibration < 1024)
            { throw new InvalidOperationException("Invalid allocation counter"); }
#endif
            var results = new System.Collections.Generic.List<string>();
            foreach (string load in new[] { "normal", "ten-touch", "1000Hz" })
            {
                for (int mode = 0; mode <= 2; mode++)
                { results.Add(Measure(load, mode)); }
            }
            foreach (string result in results)
            {
#if UNITY_EDITOR
                UnityEngine.Debug.Log(result);
#else
                Console.WriteLine(result);
#endif
            }
        }

        private static string Measure(string load, int mode)
        {
            using var player = new PlayerInputState();
            var point = new PointerAction("touch");
            var axis = new AxisAction("analog");
            player.Define(point, "game");
            player.Define(axis, "game");
            InputBinding touch = player.Bind(point, "screen");
            InputBinding analog = player.Bind(axis, "stick");
            var tracker = new PointerTracker();
            tracker.Pointer += p => touch.Set(p, p.Time);
            if (load == "ten-touch")
            {
                for (int i = 1; i <= 10; i++)
                {
                    if (!tracker.Down(i, "Scene", new Vector2(i * 30, 0), 0))
                    { throw new InvalidOperationException("Touch capacity"); }
                }
                player.Sample(0);
            }
            if (mode > 0)
            { player.History = new InputHistory(); }
            int count = 0, observations = 0;
            void Run(int start, int end)
            {
                for (int i = start; i < end; i++)
                {
                    double now = (i + 1) / 60d;
                    if (load == "ten-touch")
                    {
                        for (int finger = 1; finger <= 10; finger++)
                        { tracker.Move(finger, new Vector2(finger * 30, i), now); }
                    }
                    else
                    {
                        int hz = load == "1000Hz" ? 1000 : 60;
                        for (int n = i * hz / 60; n < (i + 1) * hz / 60; n++)
                        { analog.Set((n & 1) == 0 ? 1 : -1, (n + 1) / (double)hz); }
                    }
                    InputFrame frame = player.Sample(now);
                    if (frame.LostEvents != 0)
                    { throw new InvalidOperationException("Lost event"); }
                    count += frame.EventCount;
                    player.Buffer.EndStep();
                    if (mode == 2)
                    {
                        InputHistory history = player.History!;
                        if (player.Blocker(axis) == null && player.Owner(axis) == InputSource.Human &&
                            player.Value(axis).X == frame.Read(axis) && history[history.Count - 1].Stage == InputStage.Steps)
                        { observations++; }
                    }
                }
            }

            const int frames = 3600;
            Run(0, frames);
            count = observations = 0;
#if UNITY_EDITOR
            using var counter = new ProfilerRecorder(ProfilerCategory.Memory, "GC.Alloc", 1024,
                ProfilerRecorderOptions.CollectOnlyOnCurrentThread);
            counter.Start();
#else
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            long baseline = GC.GetAllocatedBytesForCurrentThread();
#endif
            long started = Stopwatch.GetTimestamp();
            Run(frames, frames * 2);
#if UNITY_EDITOR
            counter.Stop();
            long allocations = counter.Count;
            const string unit = "gcSamples";
#else
            long allocations = GC.GetAllocatedBytesForCurrentThread() - baseline;
            const string unit = "bytes";
#endif
            double micros = (Stopwatch.GetTimestamp() - started) * 1000000d / Stopwatch.Frequency / frames;
            int expected = load == "ten-touch" ? frames * 10 : load == "1000Hz" ? 60000 : frames;
            if (count != expected || observations != (mode == 2 ? frames : 0))
            { throw new InvalidOperationException("Workload not executed"); }
            if (mode > 0 && load != "normal" && (player.History!.Count > player.History.Capacity || player.History.Dropped == 0))
            { throw new InvalidOperationException("Expected bounded history with evictions"); }
            string result = FormattableString.Invariant($"InputStress {load} mode={mode} events={count} {unit}={allocations} us/frame={micros:F3} dropped={player.History?.Dropped ?? 0}");
            if (allocations != 0)
            { throw new InvalidOperationException(result); }
            return result;
        }
    }
}
