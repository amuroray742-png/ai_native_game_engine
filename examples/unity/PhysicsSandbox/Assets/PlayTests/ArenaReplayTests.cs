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
using UnityEngine;
using UnityEngine.TestTools;

namespace AiNative.Examples.PhysicsPlayTests
{
    public sealed class ArenaReplayTests
    {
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
