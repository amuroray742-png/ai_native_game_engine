using System;
using System.Collections.Generic;
using System.Text.Json;
using AiNative.Core;
using AiNative.Hosting;
using AiNative.Physics;

namespace AiNative.PhysicsSandbox.Hosting
{
    public sealed class PhysicsSandboxModule : IGameModule
    {
        private readonly IPhysicsWorldFactory _factory;
        public PhysicsSandboxModule(IPhysicsWorldFactory factory, params string[] nativeLibraries)
        {
            _factory = factory ?? throw new ArgumentNullException(nameof(factory));
            CodeTypes = Array.AsReadOnly(new[] { typeof(PhysicsSandboxModule), typeof(SandboxSimulation), typeof(IPhysicsWorld), factory.GetType() });
            NativeLibraries = Array.AsReadOnly((string[])nativeLibraries.Clone());
        }
        public string Id => "physics-sandbox";
        public int Version => 2;
        public const int TicksPerSecond = 60;
        public SimulationTiming Timing { get; } = new SimulationTiming(TicksPerSecond);
        public IReadOnlyList<Type> CodeTypes { get; }
        public IReadOnlyList<string> NativeLibraries { get; }
        public JsonElement Description => JsonData.Write(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("id", Id);
            writer.WriteNumber("version", Version);
            writer.WriteString("timing", "fixed");
            writer.WriteNumber("ticksPerSecond", 60);
            writer.WriteString("physics", _factory.Backend);
            writer.WriteString("workerThreads", "explicit integer 0..16; 0 runs on the calling thread");
            writer.WriteStartArray("commands");
            writer.WriteStringValue("Spawn(shape: Sphere|Box, size[3], position[3])");
            writer.WriteStringValue("Remove(id)");
            writer.WriteStringValue("Impulse(id, impulse[3])");
            writer.WriteEndArray();
            writer.WriteString("observation", "stable body IDs, shape, size, pose, velocity, active state; ordered contact events");
            writer.WriteEndObject();
        });

        public JsonElement ReadConfiguration(JsonElement value) => Input(() =>
        {
            IReadOnlyList<BodyDefinition> bodies = SandboxData.ReadConfiguration(value);
            return JsonData.Write(writer => SandboxData.WriteConfiguration(writer, bodies, SandboxData.ReadWorkerThreads(value)));
        }, "InvalidConfiguration");

        public JsonElement ReadCommand(JsonElement value) => Input(() =>
        {
            SandboxCommand command = SandboxData.ReadCommand(value);
            return JsonData.Write(writer => SandboxData.WriteCommand(writer, command));
        }, "InvalidProtocol");

        public JsonElement ReadState(JsonElement configuration, JsonElement state, long processed)
        {
            return Input(() =>
            {
                SandboxData.ReadConfiguration(configuration);
                SandboxState snapshot = SandboxData.ReadState(state, _factory.Backend);
                JsonData.Require(snapshot.Physics.WorkerThreads == SandboxData.ReadWorkerThreads(configuration),
                    "PhysicsSettingsMismatch", "$.state.physics.workerThreads");
                _factory.ValidateSnapshot(snapshot.Physics, snapshot.Bodies);
                return JsonData.Write(writer => SandboxData.WriteState(writer, snapshot));
            }, "InvalidState");
        }

        public void ValidateResult(JsonElement result) => SandboxData.ValidateResult(result);

        public SandboxCommand DecodePlayCommand(JsonElement command) => SandboxData.ReadCommand(command);
        public JsonElement EncodePlayCommand(SandboxCommand command) => JsonData.Write(writer => SandboxData.WriteCommand(writer, command));
        public IHostedGame Create(JsonElement configuration, ulong seed) => CreatePlay(configuration, seed);

        public SandboxHost CreatePlay(JsonElement configuration, ulong seed)
        {
            IReadOnlyList<BodyDefinition> bodies = SandboxData.ReadConfiguration(ReadConfiguration(configuration));
            return new SandboxHost(SimulationRuntime<SandboxCommand, IReadOnlyList<ObservedBody>, SandboxState>.Create(
                () => SandboxSimulation.Create(_factory, bodies, SandboxData.ReadWorkerThreads(configuration)), seed, Timing));
        }

        public IHostedGame Restore(JsonElement configuration, JsonElement state, RuntimeState runtime)
        {
            state = ReadState(configuration, state, runtime.Processed);
            JsonData.Require(runtime.Timing.TicksPerSecond == TicksPerSecond, "TimingMismatch", "$.runtime.ticksPerSecond");
            SandboxState snapshot = SandboxData.ReadState(state, _factory.Backend);
            return RestorePlay(new SimulationSnapshot<SandboxState>(runtime, snapshot));
        }

        public SandboxHost RestorePlay(SimulationSnapshot<SandboxState> snapshot) =>
            new SandboxHost(SimulationRuntime<SandboxCommand, IReadOnlyList<ObservedBody>, SandboxState>.Restore(
                snapshot, data => SandboxSimulation.Restore(_factory, data)));

        private static T Input<T>(Func<T> action, string code)
        {
            try
            {
                return action();
            }
            catch (ArgumentException error) { throw new ProtocolException(code, error.Message, "$", error); }
            catch (OverflowException error) { throw new ProtocolException(code, error.Message, "$", error); }
        }
    }

    public sealed class SandboxHost : HostedGame<SandboxCommand, IReadOnlyList<ObservedBody>, SandboxState>
    {
        internal SandboxHost(SimulationRuntime<SandboxCommand, IReadOnlyList<ObservedBody>, SandboxState> runtime) : base(runtime) { }
        public SimulationSnapshot<SandboxState> CaptureCheckpoint() => Runtime.ExportState();
        protected override SandboxCommand ReadCommand(JsonElement command) => SandboxData.ReadCommand(command);
        protected override void WriteObservation(Utf8JsonWriter writer, IReadOnlyList<ObservedBody> bodies) => SandboxData.WriteObservation(writer, bodies);
        protected override void WriteState(Utf8JsonWriter writer, SandboxState state) => SandboxData.WriteState(writer, state);
        protected override void WriteEvent(Utf8JsonWriter writer, GameEvent value) => SandboxData.WriteEvent(writer, value);
    }
}
