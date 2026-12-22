using System;
using System.Collections.Generic;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AiNative.Core;
using AiNative.Hosting;
using AiNative.Physics;
using AiNative.Physics.Jolt;
using AiNative.PhysicsSandbox;
using AiNative.PhysicsSandbox.Hosting;
using Xunit;

namespace AiNative.Tests
{
    public sealed class ArenaStateBoundaryTests
    {
        private readonly ArenaModule _module = new ArenaModule(new JoltWorldFactory());
        private readonly JsonElement _config = ArenaModule.Configuration(new[] { 0, 1 }, new ArenaRules(60, 3, 8));

        [Theory]
        [InlineData(300, false)]
        [InlineData(301, true)]
        [InlineData(302, true)]
        public void RunnerOffersJumpForTheStepThatWillConsumeIt(int target, bool allowed)
        {
            using var host = _module.CreatePlay(new[] { 0, 1 }, 42, new ArenaRules(neutralLimit: 0));
            var jump = new ArenaInput(0, 0, 0, true);
            host.Submit(jump);
            for (int step = 1; step < target; step++)
            {
                host.AdvanceTick();
            }
            Assert.Equal(301, host.CaptureObservation().State.Players[0].NextJumpTick);
            bool offered = false;
            foreach (var action in host.AvailableActions())
            {
                var input = _module.DecodePlayCommand(action);
                offered |= input.Seat == 0 && input.Jump;
            }
            host.Submit(jump);
            host.AdvanceTick();
            Assert.Equal(allowed ? target + ArenaRules.JumpCooldownSteps : 301,
                host.CaptureObservation().State.Players[0].NextJumpTick);
            Assert.Equal(allowed, offered);
        }

        [Fact]
        public void FileCheckpointCannotMixThreePlayersWithTwoPlayerPhysics()
        {
            var factory = new JoltWorldFactory();
            var rules = new ArenaRules();
            using var two = ArenaSimulation.Create(factory, new[] { 0, 1 }, 42, rules);
            using var three = ArenaSimulation.Create(factory, new[] { 0, 1, 2 }, 42, rules);
            var state = ((IGameSimulation<ArenaInput, ArenaView, ArenaCheckpoint>)three).ExportState();
            var wrongPhysics = two.Capture().Physics;
            Assert.Throws<ArgumentException>(() => ArenaCheckpoint.FromSnapshot(factory, rules, state.Tick, state.OutcomeTick,
                state.NextId, state.RandomState, state.Forfeits, state.Players, wrongPhysics, state.Removed,
                Array.Empty<(ulong, ShapeKind, System.Numerics.Vector3)>(), state.PhysicalBodies!));
        }

        [Theory]
        [InlineData("runtime", "tick", "InvalidState")]
        [InlineData("runtime", "randomState", "InvalidState")]
        [InlineData("runtime", "submitted", "InvalidRuntime")]
        [InlineData("runtime", "processed", "InvalidRuntime")]
        [InlineData("runtime", "ticksPerSecond", "TimingMismatch")]
        [InlineData("state", "tick", "InvalidState")]
        [InlineData("state", "randomState", "InvalidState")]
        [InlineData("state", "outcomeTick", "InvalidState")]
        public void ResignedSnapshotRejectsContradictionsWithoutReplacingLiveGame(string section, string field, string code)
        {
            using var game = _module.CreatePlay(_config, 42);
            game.Submit(new ArenaInput(0, 60, 0, false));
            game.AdvanceTick();
            var original = StateCodec.Encode(_module, _config, game, Fixtures.Environment());
            var changed = JsonNode.Parse(original.GetRawText())!;
            Change(changed, section, field, original.GetProperty("configHash").GetString()!);
            uint worlds = JoltWorldFactory.ActiveWorldCount;

            var error = Assert.Throws<ProtocolException>(() =>
                StateCodec.Read(JsonSerializer.SerializeToElement(changed), new GameRegistry(_module)));
            Assert.Equal(code, error.Code);
            Assert.Equal(worlds, JoltWorldFactory.ActiveWorldCount);
            Assert.Equal(JsonData.Hash(original), JsonData.Hash(StateCodec.Encode(_module, _config, game, Fixtures.Environment())));
            Assert.Equal(2, game.AdvanceTick().Tick);
        }

        [Theory]
        [InlineData("state", "tick", "InvalidState")]
        [InlineData("runtime", "randomState", "InvalidState")]
        [InlineData("runtime", "processed", "InvalidRuntime")]
        [InlineData("runtime", "ticksPerSecond", "TimingMismatch")]
        [InlineData("state", "outcomeTick", "InvalidState")]
        public void OfflineComparisonRejectsResignedStepBeforeComparingTracks(string section, string field, string code)
        {
            var commands = CommandFile.Read(Fixtures.Json("""{"formatVersion":2,"operations":[{"op":"advance"}]}"""), _module);
            using var game = _module.CreatePlay(_config, 42);
            var run = HostVerification.Record(_module, _config, game, commands, Fixtures.Environment());
            var registry = new GameRegistry(_module);
            ReplayRecord expected = ReplayRecord.Read(run.Replay, registry);
            var changed = JsonNode.Parse(run.Replay.GetRawText())!;
            Change(changed["checkpoints"]![0]!, section, field, run.Snapshot.GetProperty("configHash").GetString()!);
            var invalid = JsonSerializer.SerializeToElement(changed);

            Assert.Equal(code, Assert.Throws<ProtocolException>(() =>
                HostVerification.Compare(expected, ReplayRecord.Read(invalid, registry))).Code);
        }

        private void Change(JsonNode record, string section, string field, string configHash)
        {
            // 重算摘要，确保走到结构和语义校验，而非仅触发哈希错误。
            record[section]![field] = field == "ticksPerSecond" ? JsonValue.Create(30) : JsonValue.Create("99");
            record["stateHash"] = StateCodec.Digest(_module, configHash, JsonSerializer.SerializeToElement(record["runtime"]),
                JsonSerializer.SerializeToElement(record["state"]));
        }

        [Fact]
        public void MutableInputAndLaterStepsCannotRewriteRetainedViewsOrCheckpoints()
        {
            using var game = _module.CreatePlay(_config, 42);
            var bytes = Encoding.UTF8.GetBytes("""{"type":"Input","seat":0,"stickX":60,"stickZ":0,"jump":false}""");
            using (var json = JsonDocument.Parse(bytes))
            {
                game.Submit(json.RootElement);
                Array.Fill(bytes, (byte)0);
            }
            var first = game.AdvanceTick().Observation.State;
            var checkpoint = game.CaptureCheckpoint();
            string hash = JsonData.Hash(game.CaptureGameState());
            game.Submit(new ArenaInput(0, -50, 0, false));
            game.AdvanceTick();
            Assert.Equal(60, first.Players[0].StickX);
            Assert.Equal(-50, game.CaptureObservation().State.Players[0].StickX);
            var players = Assert.IsAssignableFrom<IList<ArenaPlayer>>(first.Players);
            Assert.Throws<NotSupportedException>(() => players[0] = default);
            using var restored = _module.RestorePlay(checkpoint);
            Assert.Equal(hash, JsonData.Hash(restored.CaptureGameState()));
            restored.Dispose();
            restored.Dispose();
            Assert.Throws<ObjectDisposedException>(() => restored.CaptureCheckpoint());
            Assert.Throws<ObjectDisposedException>(() => restored.CaptureGameState());
            Assert.Equal(3, game.AdvanceTick().Tick);
        }
    }
}
