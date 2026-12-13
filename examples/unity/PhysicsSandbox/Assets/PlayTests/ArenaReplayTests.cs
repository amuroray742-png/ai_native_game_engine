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

            // 胜负可能在整批的中途确定，后续补步不能把本地终局的 Tick 推过 OutcomeTick。
            while (!uniform.State.OutcomeTick.HasValue && uniform.State.Tick < 36000)
            {
                for (int i = 0; i < 4; i++) { uniform.Update(1d / 60, Vector2Int.zero); }
                grouped.Update(4d / 60, Vector2Int.zero);
                Assert.AreEqual(uniform.State.Tick, grouped.State.Tick);
            }
            Assert.IsTrue(uniform.State.OutcomeTick.HasValue);
            Assert.AreEqual(uniform.State.OutcomeTick, grouped.State.Tick);
            Assert.AreEqual(grouped.State.OutcomeTick, grouped.State.Tick);
            Assert.AreEqual(uniform.State.WinnerSeat, grouped.State.WinnerSeat);
        }

#if UNITY_EDITOR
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
