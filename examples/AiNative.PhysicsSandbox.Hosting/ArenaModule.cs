using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using AiNative.Core;
using AiNative.Hosting;
using AiNative.Physics;

namespace AiNative.PhysicsSandbox.Hosting
{
    public sealed class ArenaModule : IGameModule, ITrialField, IRuntimeStateValidator
    {
        private readonly IPhysicsWorldFactory _factory;
        public ArenaModule(IPhysicsWorldFactory factory, params string[] nativeLibraries)
        {
            _factory = factory ?? throw new ArgumentNullException(nameof(factory));
            CodeTypes = Array.AsReadOnly(new[] { typeof(ArenaModule), typeof(ArenaSimulation), typeof(IPhysicsWorld), factory.GetType() });
            NativeLibraries = Array.AsReadOnly((string[])nativeLibraries.Clone());
        }

        public string TrialField => "maxDropBatch";
        public string Id => "physics-sandbox";
        public int Version => 3;
        public SimulationTiming Timing { get; } = new SimulationTiming(ArenaRules.TicksPerSecond);
        public IReadOnlyList<Type> CodeTypes { get; }
        public IReadOnlyList<string> NativeLibraries { get; }
        public JsonElement Description => JsonData.Write(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("id", Id);
            writer.WriteNumber("version", Version);
            writer.WriteString("timing", "fixed");
            writer.WriteNumber("ticksPerSecond", ArenaRules.TicksPerSecond);
            writer.WriteString("physics", _factory.Backend);
            writer.WriteString("configuration", "seats (2–4), dropIntervalSteps, maxDropBatch, neutralLimit, workerThreads (0–16)");
            writer.WriteStartArray("commands");
            writer.WriteStringValue("Input(seat, stickX, stickZ, jump); integer stick coordinates inside a radius of 100");
            writer.WriteEndArray();
            writer.WriteStartObject("commandSchema");
            writer.WriteStartObject("Input");
            writer.WriteStartObject("seat");
            writer.WriteNumber("min", 0);
            writer.WriteNumber("max", 3);
            writer.WriteEndObject();
            writer.WriteStartObject("stickX");
            writer.WriteNumber("min", -100);
            writer.WriteNumber("max", 100);
            writer.WriteEndObject();
            writer.WriteStartObject("stickZ");
            writer.WriteNumber("min", -100);
            writer.WriteNumber("max", 100);
            writer.WriteEndObject();
            writer.WriteString("jump", "boolean");
            writer.WriteEndObject();
            writer.WriteEndObject();
            writer.WriteNumber("stickRadius", 100);
            writer.WriteStartArray("events");
            writer.WriteStringValue("ContactStarted");
            writer.WriteStringValue("ContactEnded");
            writer.WriteEndArray();
            writer.WriteString("objective", "Last surviving seat");
            writer.WriteString("terminalField", "outcomeTick");
            writer.WriteStartArray("errors");
            writer.WriteStringValue("MatchFinished");
            writer.WriteStringValue("UnknownSeat");
            writer.WriteStringValue("PlayerEliminated");
            writer.WriteEndArray();
            writer.WriteString("observation", "player seats, lives, ball IDs, jump cooldowns, winner and body poses; ordered contact events");
            writer.WriteEndObject();
        });

        public static ArenaRules ReadRules(JsonElement value) => new ArenaRules(ArenaData.Integer(value, "dropIntervalSteps"),
            ArenaData.Integer(value, "maxDropBatch"), ArenaData.Integer(value, "neutralLimit"));

        public static int ReadWorkerThreads(JsonElement value)
        {
            int workers = ArenaData.Integer(value, "workerThreads");
            JsonData.Require(workers >= 0 && workers <= 16, "InvalidConfiguration", "$.configuration.workerThreads");
            return workers;
        }

        public static JsonElement Configuration(IReadOnlyList<int> seats, ArenaRules rules, int workerThreads = 0)
        {
            if (workerThreads < 0 || workerThreads > 16)
            { throw new ArgumentOutOfRangeException(nameof(workerThreads)); }
            ArenaSimulation.ValidateSeats(seats);
            return JsonData.Write(writer =>
            {
                writer.WriteStartObject();
                writer.WriteNumber("workerThreads", workerThreads);
                writer.WriteStartArray("seats");
                foreach (int seat in seats.OrderBy(seat => seat))
                { writer.WriteNumberValue(seat); }
                writer.WriteEndArray();
                writer.WriteNumber("dropIntervalSteps", rules.DropIntervalSteps);
                writer.WriteNumber("maxDropBatch", rules.MaxDropBatch);
                writer.WriteNumber("neutralLimit", rules.NeutralLimit);
                writer.WriteEndObject();
            });
        }

        public JsonElement ReadConfiguration(JsonElement value) => Input(() =>
        {
            ProtocolJson.Object(value, "$.configuration", "workerThreads", "seats", "dropIntervalSteps", "maxDropBatch", "neutralLimit");
            return Configuration(ArenaData.Seats(value), ReadRules(value), ReadWorkerThreads(value));
        }, "InvalidConfiguration");

        public JsonElement ReadCommand(JsonElement value) => Input(() => EncodePlayCommand(ArenaData.ReadCommand(value)), "InvalidProtocol");
        public ArenaInput DecodePlayCommand(JsonElement command) => ArenaData.ReadCommand(command);
        public JsonElement EncodePlayCommand(ArenaInput input) => JsonData.Write(writer => ArenaData.WriteCommand(writer, input));

        public JsonElement ReadState(JsonElement configuration, JsonElement state, long processed) =>
            JsonData.Write(writer => ArenaData.WriteState(writer, ReadCheckpoint(configuration, state)));

        void IRuntimeStateValidator.ValidateRuntime(JsonElement state, long tick, ulong randomState)
        {
            RequireMatchingState(tick, randomState,
                ProtocolJson.Int64(state.GetProperty("tick"), "$.state.tick"),
                ProtocolJson.UInt64(state.GetProperty("randomState"), "$.state.randomState"));
        }

        private static void RequireMatchingState(long tick, ulong randomState, long gameTick, ulong gameRandomState)
        {
            JsonData.Require(tick == gameTick, "InvalidState", "$.runtime.tick");
            JsonData.Require(randomState == gameRandomState, "InvalidState", "$.runtime.randomState");
        }

        private ArenaCheckpoint ReadCheckpoint(JsonElement configuration, JsonElement state) => Input(() =>
        {
            return ArenaData.ReadState(state, _factory, ReadWorkerThreads(configuration), ReadRules(configuration),
                ArenaData.Seats(configuration));
        }, "InvalidState");

        public void ValidateResult(JsonElement result) => ArenaData.ValidateResult(result);
        public IHostedGame Create(JsonElement configuration, ulong seed) => CreatePlay(configuration, seed);
        public ArenaHost CreatePlay(JsonElement configuration, ulong seed)
        {
            configuration = ReadConfiguration(configuration);
            return CreatePlay(ArenaData.Seats(configuration), seed, ReadRules(configuration), ReadWorkerThreads(configuration));
        }

        public ArenaHost CreatePlay(IReadOnlyList<int> seats, ulong seed, ArenaRules rules, int workerThreads = 0) =>
            new ArenaHost(SimulationRuntime<ArenaInput, ArenaView, ArenaCheckpoint>.Create(
                () => ArenaSimulation.Create(_factory, seats, seed, rules, workerThreads), seed, Timing));

        public IHostedGame Restore(JsonElement configuration, JsonElement state, RuntimeState runtime)
        {
            var checkpoint = ReadCheckpoint(configuration, state);
            return RestorePlay(new SimulationSnapshot<ArenaCheckpoint>(runtime, checkpoint));
        }

        public ArenaHost RestorePlay(SimulationSnapshot<ArenaCheckpoint> checkpoint)
        {
            var runtime = checkpoint.Runtime;
            JsonData.Require(runtime.Timing.TicksPerSecond == ArenaRules.TicksPerSecond, "TimingMismatch", "$.runtime.ticksPerSecond");
            RequireMatchingState(runtime.Tick, runtime.RandomState, checkpoint.Game.Tick, checkpoint.Game.RandomState);
            return new ArenaHost(SimulationRuntime<ArenaInput, ArenaView, ArenaCheckpoint>.Restore(
                checkpoint, data => ArenaSimulation.Restore(_factory, data)));
        }

        private static T Input<T>(Func<T> action, string code)
        {
            try
            { return action(); }
            catch (ArgumentException error) { throw new ProtocolException(code, error.Message, "$", error); }
            catch (OverflowException error) { throw new ProtocolException(code, error.Message, "$", error); }
        }
    }

    public sealed class ArenaHost : HostedGame<ArenaInput, ArenaView, ArenaCheckpoint>, IGameActions
    {

        public bool Exhaustive => false;

        public IEnumerable<JsonElement> AvailableActions()
        {
            ArenaView view = Runtime.GetState();
            if (view.OutcomeTick.HasValue)
            { yield break; }
            foreach (ArenaPlayer player in view.Players)
            {
                if (player.Lives == 0)
                { continue; }
                yield return Encode(0, 0, false);
                yield return Encode(100, 0, false);
                yield return Encode(-100, 0, false);
                yield return Encode(0, 100, false);
                yield return Encode(0, -100, false);
                if (ArenaRules.JumpReady(view.Tick + 1, player.NextJumpTick))
                {
                    yield return Encode(player.StickX, player.StickZ, true);
                }

                JsonElement Encode(int x, int z, bool jump) =>
                    JsonData.Write(w => ArenaData.WriteCommand(w, new ArenaInput(player.Seat, x, z, jump)));
            }
        }

        internal ArenaHost(SimulationRuntime<ArenaInput, ArenaView, ArenaCheckpoint> runtime) : base(runtime) { }
        public SimulationSnapshot<ArenaCheckpoint> CaptureCheckpoint() => Runtime.ExportState();
        protected override ArenaInput ReadCommand(JsonElement command) => ArenaData.ReadCommand(command);
        protected override void WriteObservation(Utf8JsonWriter writer, ArenaView view) => ArenaData.WriteObservation(writer, view);
        protected override void WriteState(Utf8JsonWriter writer, ArenaCheckpoint state) => ArenaData.WriteState(writer, state);
        protected override void WriteEvent(Utf8JsonWriter writer, GameEvent value) => ArenaData.WriteEvent(writer, value);
    }
}
