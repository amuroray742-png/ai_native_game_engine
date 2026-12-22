#nullable enable
using System;
using System.Collections.Generic;
using System.Text.Json;
using AiNative.Core;
using AiNative.Hosting;

namespace ClickGame
{
    public sealed class ScoreModule : IGameModule
    {
        public string Id => "click-game";
        public int Version => 1;
        public SimulationTiming Timing { get; } = new SimulationTiming(0);
        public IReadOnlyList<Type> CodeTypes { get; } = new[] { typeof(ScoreRules), typeof(ScoreModule) };
        public IReadOnlyList<string> NativeLibraries => Array.Empty<string>();
        public JsonElement Description => JsonData.Write(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("id", Id);
            writer.WriteNumber("version", Version);
            writer.WriteString("timing", "manual");
            writer.WriteStartArray("commands");
            writer.WriteStringValue("Click");
            writer.WriteEndArray();
            writer.WriteStartObject("commandSchema");
            writer.WriteStartObject("Click");
            writer.WriteEndObject();
            writer.WriteEndObject();
            writer.WriteString("objective", "Increase the score");
            writer.WriteStartArray("errors");
            writer.WriteStringValue("ScoreLimit");
            writer.WriteEndArray();
            writer.WriteString("observation", "int32");
            writer.WriteEndObject();
        });

        public JsonElement ReadConfiguration(JsonElement value)
        {
            ProtocolJson.Object(value, "$.configuration", "initialScore");
            int score = ProtocolJson.Int32(value.GetProperty("initialScore"), "$.configuration.initialScore");
            JsonData.Require(score >= 0, "InvalidConfiguration", "$.configuration.initialScore");
            return value.Clone();
        }

        public JsonElement ReadCommand(JsonElement value)
        {
            DecodeClick(value);
            return value.Clone();
        }

        internal static Click DecodeClick(JsonElement value)
        {
            ProtocolJson.Object(value, "$.command", "type");
            string type = ProtocolJson.String(value.GetProperty("type"), "$.command.type");
            JsonData.Require(type == "Click", "UnknownCommand", "$.command.type");
            return new Click();
        }

        public JsonElement ReadState(JsonElement configuration, JsonElement state, long processed)
        {
            int score = ProtocolJson.Int32(state, "$.state");
            JsonData.Require(score >= 0, "InvalidState", "$.state");
            return state.Clone();
        }

        public void ValidateResult(JsonElement result)
        {
            var events = ProtocolJson.Array(result.GetProperty("events"), "$.events");
            JsonData.Require(!events.MoveNext(), "InvalidReplay", "$.events");
            foreach (JsonElement input in result.GetProperty("inputs").EnumerateArray())
            {
                JsonData.Require(input.GetProperty("accepted").GetBoolean() ||
                    input.GetProperty("error").GetString() == "ScoreLimit", "InvalidReplay", "$.inputs");
            }
        }

        public ScoreSession CreatePlay(JsonElement configuration, ulong seed)
        {
            int initial = ReadConfiguration(configuration).GetProperty("initialScore").GetInt32();
            return new ScoreSession(SimulationRuntime<Click, int, int>.Create(() => new ScoreRules(initial), seed, Timing));
        }

        public IHostedGame Create(JsonElement configuration, ulong seed) => CreatePlay(configuration, seed);

        public IHostedGame Restore(JsonElement configuration, JsonElement state, RuntimeState runtime)
        {
            int score = ReadState(configuration, state, runtime.Processed).GetInt32();
            JsonData.Require(runtime.Timing.TicksPerSecond == Timing.TicksPerSecond, "TimingMismatch", "$.runtime");
            var snapshot = new SimulationSnapshot<int>(runtime, score);
            return new ScoreSession(SimulationRuntime<Click, int, int>.Restore(snapshot, value => new ScoreRules(value)));
        }
    }

    public sealed class ScoreSession : HostedGame<Click, int, int>, IGameActions
    {

        public bool Exhaustive => true;
        public IEnumerable<JsonElement> AvailableActions()
        {
            using var trial = new ScoreRules(Runtime.GetState());
            if (trial.Execute(new Click(), new DeterministicRandom(RandomState)).Succeeded)
            {
                yield return JsonData.Write(w =>
                {
                    w.WriteStartObject();
                    w.WriteString("type", "Click");
                    w.WriteEndObject();
                });
            }
        }

        internal ScoreSession(SimulationRuntime<Click, int, int> runtime) : base(runtime) { }
        protected override Click ReadCommand(JsonElement value) => ScoreModule.DecodeClick(value);
        protected override void WriteObservation(Utf8JsonWriter writer, int value) => writer.WriteNumberValue(value);
        protected override void WriteState(Utf8JsonWriter writer, int value) => writer.WriteNumberValue(value);
        protected override void WriteEvent(Utf8JsonWriter writer, GameEvent value) => throw new ArgumentException("Unknown score event.");
    }
}
