using System;
using System.Linq;
using System.Text.Json;
using AiNative.Hosting;
using Xunit;

namespace AiNative.Tests
{
    public sealed class CompactTraceTests
    {
        private static JsonElement Run(string trace, string game = "grid")
        {
            var result = Fixtures.Invoke("run", "--scenario", Fixtures.Data(game + ".scenario.json"),
                "--seed", "42", "--commands", Fixtures.Data(game + ".commands.json"), "--trace", trace);
            Assert.Equal(0, result.Code);
            return result.Result;
        }

        [Theory]
        [InlineData("grid")]
        [InlineData("physics")]
        public void CompactModesVerifyTheSameOperationsAndKeepTheLastTrustedState(string game)
        {
            var full = Run("full", game);
            var checkpoints = full.GetProperty("checkpoints");
            foreach (string trace in new[] { "digest", "interval:3", "tail:2" })
            {
                var result = Run(trace, game);
                var data = result.GetProperty("data");
                Assert.Equal(checkpoints.GetArrayLength(), data.GetProperty("verifiedOperations").GetInt32());
                foreach (string name in new[] { "initialCheckpoint", "finalCheckpoint", "observation", "accepted", "rejected" })
                { Assert.Equal(JsonData.Hash(full.GetProperty(name)), JsonData.Hash(result.GetProperty(name))); }
                var kept = result.GetProperty("checkpoints");
                var samples = data.GetProperty("samples");
                if (trace == "tail:2")
                {
                    Assert.Equal(2, kept.GetArrayLength());
                    Assert.Equal(JsonData.Hash(checkpoints[checkpoints.GetArrayLength() - 2]), JsonData.Hash(kept[0]));
                    Assert.Equal(JsonData.Hash(result.GetProperty("finalCheckpoint")), JsonData.Hash(kept[1]));
                    continue;
                }
                Assert.Equal(0, kept.GetArrayLength());
                if (trace == "digest")
                {
                    Assert.Equal(checkpoints.GetArrayLength(), samples.GetArrayLength());
                    foreach (var sample in samples.EnumerateArray())
                    {
                        var original = checkpoints[sample.GetProperty("operationIndex").GetInt32()];
                        Assert.Equal(original.GetProperty("stateHash").GetString(), sample.GetProperty("stateHash").GetString());
                        Assert.Equal(JsonData.Hash(original.GetProperty("result")), sample.GetProperty("resultHash").GetString());
                    }
                    continue;
                }
                int count = checkpoints.EnumerateArray().Count(item => item.GetProperty("result").GetProperty("kind").GetString() == "tick");
                Assert.Equal(count / 3, samples.GetArrayLength());
                var registry = Fixtures.Registry();
                var first = samples[0];
                var snapshot = StateCodec.Read(first.GetProperty("snapshot"), registry);
                Assert.Equal(3, snapshot.Runtime.Tick);
                using var restored = StateCodec.Restore(snapshot, Fixtures.Environment());
                var commands = CommandFile.Read(data.GetProperty("commands"), snapshot.Module);
                foreach (var operation in commands.Operations.Skip(first.GetProperty("operationIndex").GetInt32() + 1))
                {
                    if (operation.Command is JsonElement command)
                    { restored.Submit(command); }
                    else
                    { restored.Advance(); }
                }
                Assert.Equal(JsonData.Hash(full.GetProperty("observation")), JsonData.Hash(restored.Observe()));
            }
        }

        [Fact]
        public void StreamingRecorderDoesNotExposeAnIncompleteReplay()
        {
            var module = Fixtures.Registry().Get("grid-game");
            using var game = module.Create(Fixtures.Configuration, 42);
            var recorder = new HostTraceRecorder(module, Fixtures.Configuration, game, Fixtures.Environment(), retainReplay: false);
            recorder.Advanced(game.Advance());
            Assert.Equal(1, recorder.Count);
            Assert.Throws<InvalidOperationException>(() => recorder.CaptureReplayPrefix());
            Assert.Throws<InvalidOperationException>(() => recorder.Finish());
            Assert.Equal(recorder.LastCheckpoint.GetProperty("stateHash").GetString(),
                recorder.FinishSnapshot().GetProperty("stateHash").GetString());
        }
    }
}
