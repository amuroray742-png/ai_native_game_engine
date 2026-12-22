#nullable enable
using System;
using System.Collections;
using System.IO;
using System.Text.Json;
using AiNative.Examples.PhysicsPlay;
using AiNative.Hosting;
using AiNative.Physics.Jolt;
using AiNative.PhysicsSandbox;
using AiNative.PhysicsSandbox.Hosting;
using AiNative.Unity;
using NUnit.Framework;
using Unity.Profiling;
using UnityEngine;
using UnityEngine.TestTools;

namespace AiNative.Examples.PhysicsPlayTests
{
    public sealed class ArenaReplayTests
    {
#if UNITY_EDITOR
        [Test]
        public void TrialCannotExportProgressEvenAfterRecordingStops()
        {
            using var match = new LocalArenaMatch(42);
            var trial = SwitchDrop(match);
            match.Update(1d / 60, Vector2Int.zero);
            match.Trials.Verify(trial.Export());
            bool during = match.CanCapture;
            match.Trials.End();
            Assert.IsFalse(during);
            Assert.IsFalse(match.CanCapture);
            Assert.Throws<InvalidOperationException>(() => match.Capture());
            var second = match.Trials.Begin();
            Assert.AreEqual(1, second.Value);
            match.Trials.Switch(second.Tick, second.ConfigHash, null);
            match.Trials.End();
            Assert.IsFalse(match.CanCapture, "A new trial cannot promote its experimental checkpoint.");
        }

        private static MatchTrials SwitchDrop(LocalArenaMatch match)
        {
            var trial = match.Trials.Begin();
            match.Trials.Switch(trial.Tick, trial.ConfigHash, trial.WithValue(1));
            return trial;
        }

        [Test]
        public void TrialCanRestoreTheOriginalCheckpointForSaving()
        {
            using var match = new LocalArenaMatch(42);
            byte[] before = match.Capture();
            var trial = SwitchDrop(match);
            match.Trials.Switch(trial.Tick, trial.ConfigHash, null);
            match.Trials.End();
            CollectionAssert.AreEqual(before, match.Capture());
        }
#endif

        [Test]
        public void LocalJumpUsesTheUpcomingStep()
        {
            using var match = new LocalArenaMatch(42);
            match.Jump();
            for (int i = 1; i <= 299; i++) { match.Update(1d / 60, Vector2Int.zero); }
            Assert.AreEqual(301, match.Seats[0].NextJumpTick);
            match.Jump();
            Assert.IsTrue(match.CanCapture, "Target 300 is still cooling down.");
            match.Update(1d / 60, Vector2Int.zero);
            match.Jump();
            Assert.IsFalse(match.CanCapture, "Target 301 must queue a jump.");
            match.Update(1d / 60, Vector2Int.zero);
            Assert.AreEqual(601, match.Seats[0].NextJumpTick);
        }

        [Test]
        public void StoredMatchRejectsBufferedJumpAndContinuesTheSameTick()
        {
            using var match = new LocalArenaMatch(42);
            match.Jump();
            Assert.IsFalse(match.CanCapture);
            Assert.Throws<InvalidOperationException>(() => match.Capture());
            match.Update(0, Vector2Int.zero);
            Assert.IsFalse(match.CanCapture);
            match.Update(1d / 60, Vector2Int.zero);
            byte[] snapshot = match.Capture();
            using var restored = new LocalArenaMatch(42, snapshot);
            Assert.AreEqual(match.State.Tick, restored.State.Tick);
            match.Update(1d / 60, Vector2Int.zero);
            restored.Update(1d / 60, Vector2Int.zero);
            CollectionAssert.AreEqual(match.State.Players, restored.State.Players);
        }

        [Test]
        public void PausedBacklogCannotBeSpentBySaving()
        {
            using var match = new LocalArenaMatch(42);
            match.Update(8d / 60, Vector2Int.zero);
            long tick = match.State.Tick;
            Assert.AreEqual(4, tick);
            match.Update(0, Vector2Int.zero);
            Assert.Throws<InvalidOperationException>(() => match.Capture());
            Assert.AreEqual(tick, match.State.Tick);
        }

        [Test]
        public void ArenaCaptureTimingAndStrictRestoreReleaseWorlds()
        {
            uint baseline = JoltWorldFactory.ActiveWorldCount;
            using (var match = new LocalArenaMatch(42))
            {
                for (int i = 0; i < 310; i++) { match.Update(1d / 60, Vector2Int.zero); }
                var clock = System.Diagnostics.Stopwatch.StartNew();
                byte[] bytes = match.Capture();
                double cold = clock.Elapsed.TotalMilliseconds;
                for (int i = 0; i < 10; i++) { match.Capture(); }
                var samples = new double[40];
                for (int i = 0; i < samples.Length; i++)
                {
                    match.Update(1d / 60, Vector2Int.zero);
                    clock.Restart();
                    bytes = match.Capture();
                    samples[i] = clock.Elapsed.TotalMilliseconds;
                }
                Array.Sort(samples);
                JsonElement snapshot = JsonData.Parse(bytes);
                var foreign = HostEnvironment.Read(snapshot.GetProperty("environment"));
                var other = new HostEnvironment("incompatible", foreign.Os, foreign.Architecture, foreign.Components);
                byte[] rejected = JsonData.CanonicalBytes(JsonData.Write(writer =>
                {
                    writer.WriteStartObject();
                    foreach (var property in snapshot.EnumerateObject())
                    {
                        writer.WritePropertyName(property.Name);
                        if (property.Name == "environment") { other.ToJson().WriteTo(writer); }
                        else { property.Value.WriteTo(writer); }
                    }
                    writer.WriteEndObject();
                }));
                Assert.Throws<ProtocolException>(() => new LocalArenaMatch(42, rejected));
                Assert.AreEqual(baseline + 1, JoltWorldFactory.ActiveWorldCount);
                clock.Restart();
                using (var restored = new LocalArenaMatch(42, bytes))
                {
                    double restore = clock.Elapsed.TotalMilliseconds;
                    Assert.AreEqual(match.State.Tick, restored.State.Tick);
                    Assert.AreEqual(baseline + 2, JoltWorldFactory.ActiveWorldCount);
                    CollectionAssert.AreEqual(match.State.Players, restored.State.Players);
                    string report = JsonData.Write(w =>
                    {
                        w.WriteStartObject();
                        w.WriteNumber("tick", match.State.Tick);
                        w.WriteNumber("bodies", match.State.Bodies.Count);
                        w.WriteNumber("snapshotBytes", bytes.Length);
                        w.WriteNumber("coldCaptureMs", cold);
                        w.WriteNumber("samples", samples.Length);
                        w.WriteNumber("captureP50Ms", samples[19]);
                        w.WriteNumber("captureP95Ms", samples[37]);
                        w.WriteNumber("captureP99Ms", samples[39]);
                        w.WriteNumber("strictRestoreMs", restore);
                        w.WriteNumber("managedBytesWithBothWorlds", UnityEngine.Profiling.Profiler.GetMonoUsedSizeLong());
                        w.WriteEndObject();
                    }).GetRawText();
                    Debug.Log("ARENA_SAVE_TIMING " + report);
                    string? output = Environment.GetEnvironmentVariable("AINATIVE_PHYSICS_EVIDENCE");
                    if (!string.IsNullOrEmpty(output))
                    { File.WriteAllText(Path.Combine(output, "arena-save.json"), report); }
                }
                Assert.AreEqual(baseline + 1, JoltWorldFactory.ActiveWorldCount);
            }
            Assert.AreEqual(baseline, JoltWorldFactory.ActiveWorldCount);
        }

        [Test]
        public void LocalBotsUseTheSameInputsWhenCatchUpCrossesADecision()
        {
            using var uniform = new LocalArenaMatch(42);
            using var grouped = new LocalArenaMatch(42);
            int[] batches = { 4, 4, 3, 3 };
            for (int batch = 0; batch < 100; batch++)
            {
                int count = batches[batch % batches.Length];
                for (int index = 0; index < count; index++)
                { uniform.Update(1d / 60, Vector2Int.zero); }
                grouped.Update(count / 60d, Vector2Int.zero);
                var expected = uniform.State;
                var actual = grouped.State;
                Assert.AreEqual(expected.Tick, actual.Tick);
                CollectionAssert.AreEqual(expected.Players, actual.Players, "Players at " + actual.Tick);
                Assert.AreEqual(expected.Bodies.Count, actual.Bodies.Count);
                for (int i = 0; i < actual.Bodies.Count; i++)
                {
                    Assert.AreEqual(expected.Bodies[i].Id, actual.Bodies[i].Id);
                    Assert.AreEqual(expected.Bodies[i].Position, actual.Bodies[i].Position, "Position at " + actual.Tick);
                }
            }
            Assert.AreEqual(350, grouped.State.Tick);

            // 冷却首个合法步就能起跳，种子 42 的静止对局可能超过十分钟。上限只防止测试死循环。
            const int stepLimit = 15 * 60 * ArenaRules.TicksPerSecond;
            bool jumpedOnReadyStep = false;
            while (!uniform.State.OutcomeTick.HasValue && uniform.State.Tick < stepLimit)
            {
                for (int i = 0; i < 4; i++)
                {
                    long ready = uniform.Seats[1].NextJumpTick;
                    uniform.Update(1d / 60, Vector2Int.zero);
                    if (uniform.State.Tick == ready && uniform.Seats[1].NextJumpTick == ready + ArenaRules.JumpCooldownSteps)
                    { jumpedOnReadyStep = true; }
                }
                // Leave at least four whole steps in the last frame. A finished match must
                // remain capturable without advancing beyond the result.
                grouped.Update((uniform.State.OutcomeTick.HasValue ? 8d : 4d) / 60, Vector2Int.zero);
                Assert.AreEqual(uniform.State.Tick, grouped.State.Tick);
            }
            Assert.IsTrue(jumpedOnReadyStep, "Seat 1 should jump on a cooldown boundary in this match.");
            // 胜负可能在整批的中途确定，后续补步不能把本地终局的 Tick 推过 OutcomeTick。
            Assert.IsTrue(uniform.State.OutcomeTick.HasValue);
            CollectionAssert.AreEqual(uniform.State.Players, grouped.State.Players);
            Assert.AreEqual(uniform.State.OutcomeTick, grouped.State.Tick);
            Assert.AreEqual(grouped.State.OutcomeTick, grouped.State.Tick);
            Assert.AreEqual(uniform.State.WinnerSeat, grouped.State.WinnerSeat);
            Assert.IsTrue(grouped.CanCapture);
            using var restored = new LocalArenaMatch(42, grouped.Capture());
            restored.Update(1d / 60, Vector2Int.zero);
            Assert.AreEqual(grouped.State.OutcomeTick, restored.State.Tick);
            Assert.AreEqual(grouped.State.WinnerSeat, restored.State.WinnerSeat);
        }

#if UNITY_EDITOR
        [Test]
        public void DropTrialPreservesWorldAndReplaysBotInputs()
        {
            using var match = new LocalArenaMatch(42);
            // 首步三个机器人都做决策，确保 Pump 内部的提交也会进入回放。
            var opening = match.Trials.Begin();
            match.Update(1d / 60, Vector2Int.zero);
            var first = opening.Export();
            var inputs = first.GetProperty("segments")[0].GetProperty("replay").GetProperty("commands").GetProperty("operations");
            Assert.AreEqual(4, inputs.GetArrayLength());
            for (int i = 0; i < 3; i++) { Assert.AreEqual(i + 1, inputs[i].GetProperty("command").GetProperty("seat").GetInt32()); }
            match.Trials.Verify(first);
            match.Trials.End();
            for (int i = 1; i < 299; i++) { match.Update(1d / 60, Vector2Int.zero); }
            var before = match.State;
            var trial = match.Trials.Begin();
            string hash = trial.ConfigHash;
            match.Trials.Switch(299, hash, trial.WithValue(1));
            Assert.AreEqual(before.Tick, match.State.Tick);
            CollectionAssert.AreEqual(before.Players, match.State.Players);
            for (int i = 0; i < before.Bodies.Count; i++)
            {
                Assert.AreEqual(before.Bodies[i].Id, match.State.Bodies[i].Id);
                Assert.AreEqual(before.Bodies[i].Position, match.State.Bodies[i].Position);
                Assert.AreEqual(before.Bodies[i].Velocity, match.State.Bodies[i].Velocity);
            }
            var stick = new Vector2Int(1, 0);
            match.Update(1d / 60, stick);
            Assert.AreEqual(before.Bodies.Count + 1, match.State.Bodies.Count);
            match.Trials.Switch(300, trial.ConfigHash, null);
            Assert.AreEqual(hash, trial.ConfigHash);
            Assert.AreEqual(before.Bodies.Count, match.State.Bodies.Count);
            match.Update(1d / 60, stick);
            Assert.Greater(match.State.Bodies.Count, before.Bodies.Count + 1);
            var record = trial.Export();
            var segments = record.GetProperty("segments");
            Assert.AreEqual(3, segments.GetArrayLength());
            Assert.AreEqual(JsonData.Hash(segments[1].GetProperty("replay").GetProperty("commands")),
                JsonData.Hash(segments[2].GetProperty("replay").GetProperty("commands")));
            match.Trials.Verify(record);
            string? output = Environment.GetEnvironmentVariable("AINATIVE_PHYSICS_EVIDENCE");
            if (output != null) { File.WriteAllText(Path.Combine(output, "drop.trials.json"), record.GetRawText()); }
        }

        [Test]
        public void MeasureArenaStepAllocationsAfterWarmUp()
        {
            var module = new ArenaModule(new JoltWorldFactory());
            using var recorder = new ProfilerRecorder(ProfilerCategory.Memory,
                "GC.Alloc", 8192, ProfilerRecorderOptions.CollectOnlyOnCurrentThread);
            recorder.Start();
            GC.KeepAlive(new byte[1024]);
            recorder.Stop();
            Assert.Positive(recorder.Count, "GC.Alloc control sample missing");
            foreach (int limit in new[] { 0, 60 })
            {
                using var game = module.CreatePlay(new[] { 0, 1, 2, 3 }, 42,
                    new ArenaRules(dropIntervalSteps: 10, maxDropBatch: 12, neutralLimit: limit), 2);
                for (int i = 0; i < 250; i++) { game.AdvanceTick(); }
                recorder.Reset();
                recorder.Start();
                const int steps = 30;
                int bodies = 0;
                for (int i = 0; i < steps; i++) { bodies = game.AdvanceTick().Observation.State.Bodies.Count; }
                recorder.Stop();
                Assert.AreEqual(17 + limit, bodies);
                Assert.That(recorder.Count, Is.InRange(1, recorder.Capacity - 1));
                Debug.Log($"ArenaHost: {bodies} bodies, {steps} ticks, {recorder.Count} GC.Alloc samples");
            }
        }
#endif

        [UnityTest]
        public IEnumerator UnityBallMatchProducesCliReplayAndRestoresAtBothBoundaries()
        {
            var module = new ArenaModule(new JoltWorldFactory(), "ainative_jolt");
            var registry = new GameRegistry(module);
            JsonElement Read(string name) => JsonData.Parse(File.ReadAllBytes(Path.Combine(Application.streamingAssetsPath, name)));
            var config = registry.ReadScenario(Read("physics.scenario.json")).Configuration;
            var ops = CommandFile.Read(Read("physics.commands.json"), module).Operations;
            var identity = SandboxIdentity.Read(module);
            var output = Environment.GetEnvironmentVariable("AINATIVE_PHYSICS_EVIDENCE") ??
                Path.Combine(Application.temporaryCachePath, "arena-replay");
            Directory.CreateDirectory(output);
            foreach (var (name, batchSize, start) in new[] { ("uniform", 1, 0), ("catchup", 4, 0),
                ("from-90", 4, 90), ("from-91", 4, 91) })
            {
                using var host = new PlayHost<ArenaInput, ArenaView>();
                var game = start == 0 ? module.CreatePlay(config, 42) : (ArenaHost)StateCodec.Restore(
                    StateCodec.Read(JsonData.Parse(File.ReadAllBytes(Path.Combine(output, $"tick-{start}.snapshot.json"))), registry), identity);
                host.Replace(() => game);
                var recorder = new HostTraceRecorder(module, config, game, identity);
                int index = 0, tick = 0, largestBatch = 0;
                while (tick < start) { if (!ops[index++].Command.HasValue) { tick++; } }
                while (index < ops.Count)
                {
                    while (index < ops.Count && ops[index].Command is JsonElement cmd)
                    {
                        recorder.Submitted(cmd, host.Submit(module.DecodePlayCommand(cmd)));
                        index++;
                    }
                    int count = 0;
                    while (index < ops.Count && !ops[index].Command.HasValue && count < batchSize)
                    {
                        count++;
                        tick++;
                        index++;
                        if (tick == 90 || tick == 91) { break; }
                    }
                    host.Pump(count / 60d, false, frame => recorder.Advanced(game.EncodeTick(frame)));
                    Assert.AreEqual(tick, host.Realtime!.Current.Tick);
                    Assert.AreEqual(tick - 1, host.Realtime.Previous.Tick);
                    largestBatch = Math.Max(largestBatch, count);
                    if (start == 0 && (tick == 90 || tick == 91))
                    {
                        File.WriteAllBytes(Path.Combine(output, $"tick-{tick}.snapshot.json"),
                            JsonData.CanonicalBytes(StateCodec.Encode(module, config, game, identity)));
                    }
                    yield return null;
                }
                Assert.AreEqual(240, tick);
                Assert.AreEqual(batchSize, largestBatch);
                File.WriteAllBytes(Path.Combine(output, name + ".replay.json"), JsonData.CanonicalBytes(recorder.Finish().Replay));
            }
        }
    }
}
