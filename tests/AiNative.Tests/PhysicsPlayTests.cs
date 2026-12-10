using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using AiNative.Core;
using AiNative.Hosting;
using AiNative.Physics.Jolt;
using AiNative.PhysicsSandbox;
using AiNative.PhysicsSandbox.Hosting;
using Xunit;

namespace AiNative.Tests
{
    public sealed class PhysicsPlayTests
    {
        [Fact]
        public void ArenaSnapshotRestoresDeferredDropsAndHeldInputsAtTheSameStep()
        {
            var module = new ArenaModule(new JoltWorldFactory());
            var config = ArenaModule.Configuration(new[] { 0, 1, 2, 3 }, new ArenaRules(1, 3, 8), 2);
            using var game = module.CreatePlay(config, 42);
            game.Submit(new ArenaInput(0, 60, 80, true));
            var first = game.AdvanceTick().Observation.State;
            Assert.Equal(4, first.Players.Count);
            Assert.Equal(301, first.Players[0].NextJumpTick);
            Assert.True(first.Bodies.Count(body => body.Dynamic) > 4);
            var snapshot = StateCodec.Encode(module, config, game, Fixtures.Environment());
            Assert.NotEmpty(snapshot.GetProperty("state").GetProperty("added").EnumerateArray());
            var saved = StateCodec.Read(snapshot, new GameRegistry(module));
            using var restored = (ArenaHost)StateCodec.Restore(saved, Fixtures.Environment());
            Assert.Equal(game.Observe().GetRawText(), restored.Observe().GetRawText());
            for (int tick = 0; tick < 12; tick++)
            {
                Assert.Equal(game.Advance().GetRawText(), restored.Advance().GetRawText());
                Assert.Equal(game.CaptureGameState().GetRawText(), restored.CaptureGameState().GetRawText());
            }
            Assert.Equal(1, first.Tick);
        }

        [Fact]
        public void ArenaFileRejectsDuplicateOwnersAndAnUnknownDeferredRemoval()
        {
            var module = new ArenaModule(new JoltWorldFactory());
            var config = ArenaModule.Configuration(new[] { 0, 1 }, new ArenaRules(1, 1, 1));
            using var game = module.CreatePlay(config, 1);
            game.Advance();
            var snapshot = StateCodec.Encode(module, config, game, Fixtures.Environment());
            foreach (bool changeOwner in new[] { true, false })
            {
                var changed = HostingTests.Change(snapshot, node =>
                {
                    var state = node["state"]!;
                    if (changeOwner)
                    { state["players"]![1]!["bodyId"] = state["players"]![0]!["bodyId"]!.GetValue<string>(); }
                    else
                    { state["removed"]!.AsArray().Add("999"); }
                    HostingTests.Rehash(node, snapshot);
                });
                Assert.Equal("InvalidState", Assert.Throws<ProtocolException>(() =>
                    StateCodec.Read(changed, new GameRegistry(module))).Code);
            }
        }

        [Fact]
        public void PendingForfeitSurvivesFileSaveAndDeclaresTheSameWinner()
        {
            var factory = new JoltWorldFactory();
            var module = new ArenaModule(factory);
            var seats = new[] { 0, 1 };
            var rules = new ArenaRules();
            var config = ArenaModule.Configuration(seats, rules);
            using var match = ArenaSimulation.Create(factory, seats, 42, rules);
            match.Forfeit(0);
            var runtime = new RuntimeState(0, 0, 0, 42, module.Timing);
            var checkpoint = new SimulationSnapshot<ArenaCheckpoint>(runtime, match.Capture());
            using var live = module.RestorePlay(checkpoint);
            var saved = StateCodec.Read(StateCodec.Encode(module, config, live, Fixtures.Environment()), new GameRegistry(module));
            using var restored = (ArenaHost)StateCodec.Restore(saved, Fixtures.Environment());
            var outcome = restored.AdvanceTick().Observation.State;
            Assert.Equal(1, outcome.WinnerSeat);
            Assert.Equal(1L, outcome.OutcomeTick);
            Assert.Equal(live.AdvanceTick().Observation.State.Players, outcome.Players);
        }

        [Fact]
        public void RecorderRejectsMissingDuplicateAndLateStepsWithoutPublishingThem()
        {
            var module = new ArenaModule(new JoltWorldFactory());
            var config = module.ReadConfiguration(Fixtures.Read("physics.scenario.json").GetProperty("configuration"));
            using var session = module.CreatePlay(config, 42);
            var trace = new HostTraceRecorder(module, config, session, Fixtures.Environment());
            var tick1 = session.Advance();
            trace.Advanced(tick1);
            Assert.Throws<ProtocolException>(() => trace.Advanced(tick1));
            Assert.Equal(1, trace.Count);
            var tick2 = session.Advance();
            var tick3 = session.Advance();
            Assert.Throws<ProtocolException>(() => trace.Advanced(tick2));
            Assert.Throws<ProtocolException>(() => trace.Advanced(tick3));
            Assert.Throws<ProtocolException>(() => trace.Finish());
            Assert.Equal(1, trace.Count);
        }

        [Theory]
        [InlineData("-0", int.MinValue)]
        [InlineData("7.038531E-26", 0x15ae43fd)]
        [InlineData("1.0000000596046447753906250000000001", 0x3f800001)]
        [InlineData("1.0000001788139343261718749999999999", 0x3f800001)]
        [InlineData("1.000000059604644775390625", 0x3f800000)]
        [InlineData("1e9999999999999999", 0x7f800000)]
        [InlineData("-1e-9999999999999999", int.MinValue)]
        public void DecimalReaderRoundsOnceAndPreservesNegativeZero(string json, int expected)
        {
            Assert.Equal(expected, BitConverter.SingleToInt32Bits(PhysicsJsonFloat.Parse(json)));
        }

        [Fact]
        public void PortableFloatEncodingMatchesFrameworkForEdgesAndSeededBitPatterns()
        {
            var bits = new List<int> { 0, int.MinValue, 0x7f7fffff, 1, 0x7fffff };
            for (int exponent = 1; exponent < 255; exponent++)
            {
                int power = exponent << 23;
                bits.Add(power - 1);
                bits.Add(power);
                bits.Add(power + 1);
            }
            var random = new Random(42);
            for (int i = 0; i < 20000; i++)
            {
                bits.Add(random.Next(0x7f800000) | (i % 2 == 0 ? int.MinValue : 0));
            }
            foreach (int pattern in bits)
            {
                float value = BitConverter.Int32BitsToSingle(pattern);
                string json = JsonSerializer.Serialize(value);
                Assert.Equal(json, PhysicsJsonFloat.Format(value));
                Assert.Equal(pattern, BitConverter.SingleToInt32Bits(PhysicsJsonFloat.Parse(json)));
            }
        }
    }
}
