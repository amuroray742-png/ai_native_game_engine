using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using AiNative.Core;
using AiNative.Hosting;
using AiNative.Physics;

namespace AiNative.PhysicsSandbox.Hosting
{
    public sealed class ArenaModule : IGameModule
    {
        private readonly IPhysicsWorldFactory _factory;
        public ArenaModule(IPhysicsWorldFactory factory, params string[] nativeLibraries)
        {
            _factory = factory ?? throw new ArgumentNullException(nameof(factory));
            CodeTypes = Array.AsReadOnly(new[] { typeof(ArenaModule), typeof(ArenaSimulation), typeof(IPhysicsWorld), factory.GetType() });
            NativeLibraries = Array.AsReadOnly((string[])nativeLibraries.Clone());
        }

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

        private ArenaCheckpoint ReadCheckpoint(JsonElement configuration, JsonElement state) => Input(() =>
        {
            var checkpoint = ArenaData.ReadState(state, _factory.Backend, ReadRules(configuration), ArenaData.Seats(configuration));
            JsonData.Require(checkpoint.Physics.WorkerThreads == ReadWorkerThreads(configuration),
                "PhysicsSettingsMismatch", "$.state.physics.workerThreads");
            _factory.ValidateSnapshot(checkpoint.Physics, checkpoint.PhysicalBodies);
            return checkpoint;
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
            JsonData.Require(runtime.Tick == checkpoint.Game.Tick && runtime.RandomState == checkpoint.Game.RandomState,
                "InvalidState", "$.runtime");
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

    public sealed class ArenaHost : HostedGame<ArenaInput, ArenaView, ArenaCheckpoint>
    {
        internal ArenaHost(SimulationRuntime<ArenaInput, ArenaView, ArenaCheckpoint> runtime) : base(runtime) { }
        public SimulationSnapshot<ArenaCheckpoint> CaptureCheckpoint() => Runtime.ExportState();
        protected override ArenaInput ReadCommand(JsonElement command) => ArenaData.ReadCommand(command);
        protected override void WriteObservation(Utf8JsonWriter writer, ArenaView view) => ArenaData.WriteObservation(writer, view);
        protected override void WriteState(Utf8JsonWriter writer, ArenaCheckpoint state) => ArenaData.WriteState(writer, state);
        protected override void WriteEvent(Utf8JsonWriter writer, GameEvent value) => ArenaData.WriteEvent(writer, value);
    }
}
