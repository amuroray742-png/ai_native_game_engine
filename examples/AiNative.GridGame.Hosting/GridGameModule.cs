using System;
using System.Collections.Generic;
using System.Text.Json;
using AiNative.Core;
using AiNative.Hosting;

namespace AiNative.GridGame.Hosting
{
    public sealed class GridGameModule : IGameModule, ITrialField
    {
        public string TrialField => "attackDamage";
        public string Id => "grid-game";
        public int Version => 1;
        public SimulationTiming Timing { get; } = new SimulationTiming(0);
        public IReadOnlyList<Type> CodeTypes { get; } = Array.AsReadOnly(new[] { typeof(GridGameModule), typeof(GridGameRules) });
        public IReadOnlyList<string> NativeLibraries => Array.Empty<string>();
        public JsonElement Description => JsonData.Write(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("id", Id);
            writer.WriteNumber("version", Version);
            writer.WriteString("timing", "manual");
            writer.WriteStartArray("commands");
            writer.WriteStringValue("Move(side, unitId, direction: Up|Down|Left|Right)");
            writer.WriteStringValue("Attack(side, unitId, targetId)");
            writer.WriteStringValue("EndTurn(side)");
            writer.WriteEndArray();
            writer.WriteStartObject("commandSchema");
            writer.WriteStartObject("Move");
            writer.WriteStartArray("side");
            writer.WriteStringValue("A");
            writer.WriteStringValue("B");
            writer.WriteEndArray();
            writer.WriteString("unitId", "int32");
            writer.WriteStartArray("direction");
            writer.WriteStringValue("Up");
            writer.WriteStringValue("Down");
            writer.WriteStringValue("Left");
            writer.WriteStringValue("Right");
            writer.WriteEndArray();
            writer.WriteEndObject();
            writer.WriteStartObject("Attack");
            writer.WriteStartArray("side");
            writer.WriteStringValue("A");
            writer.WriteStringValue("B");
            writer.WriteEndArray();
            writer.WriteString("unitId", "int32");
            writer.WriteString("targetId", "int32");
            writer.WriteEndObject();
            writer.WriteStartObject("EndTurn");
            writer.WriteStartArray("side");
            writer.WriteStringValue("A");
            writer.WriteStringValue("B");
            writer.WriteEndArray();
            writer.WriteEndObject();
            writer.WriteEndObject();
            writer.WriteStartArray("events");
            writer.WriteStringValue("UnitMoved");
            writer.WriteStringValue("UnitDamaged");
            writer.WriteStringValue("TurnChanged");
            writer.WriteStringValue("GameEnded");
            writer.WriteEndArray();
            writer.WriteString("objective", "First opposing unit defeated");
            writer.WriteString("terminalField", "winner");
            writer.WriteStartArray("errors");
            writer.WriteStringValue("GameFinished");
            writer.WriteStringValue("NotYourTurn");
            writer.WriteStringValue("UnknownUnit");
            writer.WriteStringValue("NotYourUnit");
            writer.WriteStringValue("OutOfBounds");
            writer.WriteStringValue("Blocked");
            writer.WriteStringValue("Occupied");
            writer.WriteStringValue("NoActionPoints");
            writer.WriteStringValue("UnknownTarget");
            writer.WriteStringValue("FriendlyTarget");
            writer.WriteStringValue("NotAdjacent");
            writer.WriteEndArray();
            writer.WriteString("observation", "units, activeSide, actionPoints, turnIndex, winner");
            writer.WriteEndObject();
        });

        public JsonElement ReadConfiguration(JsonElement value)
        {
            ScenarioDefinition definition = GridData.ReadConfiguration(value, "$.configuration", StringComparison.OrdinalIgnoreCase);
            try
            {
                using GridGameRules validated = GridGameRules.Create(definition);
            }
            catch (ArgumentException error) { throw new ProtocolException("InvalidConfiguration", error.Message, "$.configuration", error); }
            return JsonData.Write(writer => GridData.WriteConfiguration(writer, definition));
        }

        public JsonElement ReadCommand(JsonElement value)
        {
            return EncodePlayCommand(GridData.ReadCommand(value, "$.command"));
        }

        /// <summary>把已赋予阵营的领域输入编码为 v2 命令。</summary>
        public static JsonElement EncodePlayCommand(GridCommand command)
        {
            return JsonData.Write(writer =>
            {
                writer.WriteStartObject();
                writer.WriteString("type", command switch
                {
                    Move => "Move",
                    Attack => "Attack",
                    EndTurn => "EndTurn",
                    _ => throw new ArgumentOutOfRangeException(nameof(command))
                });
                writer.WriteString("side", command.Side.ToString());
                if (command is Move move)
                {
                    writer.WriteNumber("unitId", move.UnitId);
                    writer.WriteString("direction", move.Direction.ToString());
                }
                else if (command is Attack attack)
                {
                    writer.WriteNumber("unitId", attack.UnitId);
                    writer.WriteNumber("targetId", attack.TargetId);
                }
                writer.WriteEndObject();
            });
        }

        public JsonElement ReadState(JsonElement configuration, JsonElement state, long processed)
        {
            try
            {
                GridGameState data = GridData.ReadGame(state, GridData.ReadConfiguration(configuration, "$.configuration"));
                using GridGameRules validated = GridGameRules.Restore(data);
                JsonData.Require(data.TurnIndex - 1 <= processed, "InvalidState", "$.state.turnIndex");
                return JsonData.Write(writer => GridData.WriteGame(writer, data));
            }
            catch (ArgumentException error) { throw new ProtocolException("InvalidState", error.Message, "$.state", error); }
        }

        public void ValidateResult(JsonElement result)
        {
            foreach (JsonElement input in result.GetProperty("inputs").EnumerateArray())
            {
                if (!input.GetProperty("accepted").GetBoolean())
                {
                    GridData.ValidateError(input.GetProperty("error").GetString()!);
                }
            }
            int index = 0;
            foreach (JsonElement item in ProtocolJson.Array(result.GetProperty("events"), "$.events"))
            {
                GridData.ReadEvent(item, "$.events[" + index++ + "]");
            }
        }

        public IHostedGame Create(JsonElement configuration, ulong seed)
        {
            return CreatePlay(configuration, seed);
        }

        public GridHost CreatePlay(JsonElement configuration, ulong seed) => new GridHost(CreateRuntime(configuration, seed));
        public GridCommand DecodePlayCommand(JsonElement value) => GridData.ReadCommand(value, "$.command");

        /// <summary>将事件投影为工具和回放使用的游戏 JSON。</summary>
        public static JsonElement EncodePlayEvent(GameEvent value) => JsonData.Write(writer => GridData.WriteEvent(writer, value));

        /// <summary>解码公开 Tick 事件供表现使用，无需创建模拟。</summary>
        public static GameEvent DecodePlayEvent(JsonElement value) => GridData.ReadEvent(value, "$.events[]");

        /// <summary>创建一个对局和它的顺序表现队列。每次 Advance 推送同一 Tick 的隔离观察，宿主按自己的节奏消费。</summary>
        public IHostedGame CreateWithPresentation(JsonElement configuration, ulong seed, out SequentialPresentationQueue<GridGameView> frames)
        {
            var runtime = CreateRuntime(configuration, seed);
            try
            {
                frames = new SequentialPresentationQueue<GridGameView>(runtime.Capture());
                return new GridHost(runtime, frames);
            }
            catch
            {
                runtime.Dispose();
                throw;
            }
        }

        private SimulationRuntime<GridCommand, GridGameView, GridGameState> CreateRuntime(JsonElement configuration, ulong seed)
        {
            ScenarioDefinition definition = GridData.ReadConfiguration(ReadConfiguration(configuration), "$.configuration");
            return SimulationRuntime<GridCommand, GridGameView, GridGameState>.Create(() => GridGameRules.Create(definition), seed, Timing);
        }

        public IHostedGame Restore(JsonElement configuration, JsonElement state, RuntimeState runtime)
        {
            state = ReadState(configuration, state, runtime.Processed);
            JsonData.Require(runtime.Timing.TicksPerSecond == 0, "TimingMismatch", "$.runtime.ticksPerSecond");
            GridGameState data = GridData.ReadGame(state, GridData.ReadConfiguration(configuration, "$.configuration"));
            return new GridHost(SimulationRuntime<GridCommand, GridGameView, GridGameState>.Restore(
                new SimulationSnapshot<GridGameState>(runtime, data), GridGameRules.Restore));
        }
    }

    public sealed class GridHost : HostedGame<GridCommand, GridGameView, GridGameState>, IGameActions
    {

        public bool Exhaustive => true;

        public IEnumerable<JsonElement> AvailableActions()
        {
            GridGameState state = Runtime.CaptureGameState();
            if (state.Winner.HasValue)
            { yield break; }
            foreach (GridCommand command in Candidates(state))
            {
                // 复用权威规则。每个候选使用独立副本，查询不提交输入也不推进原局。
                using var trial = GridGameRules.Restore(state);
                if (trial.Execute(command, new DeterministicRandom(RandomState)).Succeeded)
                {
                    yield return GridGameModule.EncodePlayCommand(command);
                }
            }
        }

        private static IEnumerable<GridCommand> Candidates(GridGameState state)
        {
            var side = state.ActiveSide;
            if (state.ActionPoints > 0)
            {
                foreach (var unit in state.Units)
                {
                    if (unit.Side != side)
                    { continue; }
                    foreach (MoveDirection direction in Enum.GetValues(typeof(MoveDirection)))
                    {
                        yield return new Move(side, unit.Id, direction);
                    }
                    foreach (var target in state.Units)
                    {
                        if (target.Side != side)
                        { yield return new Attack(side, unit.Id, target.Id); }
                    }
                }
            }
            yield return new EndTurn(side);
        }

        internal GridHost(SimulationRuntime<GridCommand, GridGameView, GridGameState> runtime, SequentialPresentationQueue<GridGameView>? frames = null)
            : base(runtime, frames) { }
        protected override GridCommand ReadCommand(JsonElement command) => GridData.ReadCommand(command, "$.command");
        protected override void WriteState(Utf8JsonWriter writer, GridGameState state) => GridData.WriteGame(writer, state);
        protected override void WriteEvent(Utf8JsonWriter writer, GameEvent value) => GridData.WriteEvent(writer, value);
        protected override void WriteObservation(Utf8JsonWriter writer, GridGameView view)
        {
            writer.WriteStartObject();
            writer.WriteStartArray("units");
            foreach (UnitDefinition unit in view.Units)
            {
                writer.WriteStartObject();
                writer.WriteNumber("id", unit.Id);
                writer.WriteString("side", unit.Side.ToString());
                writer.WriteNumber("x", unit.Position.X);
                writer.WriteNumber("y", unit.Position.Y);
                writer.WriteNumber("health", unit.Health);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteString("activeSide", view.ActiveSide.ToString());
            writer.WriteNumber("actionPoints", view.ActionPoints);
            writer.WriteString("turnIndex", StateCodec.Text(view.TurnIndex));
            if (view.Winner.HasValue)
            {
                writer.WriteString("winner", view.Winner.Value.ToString());
            }
            else
            {
                writer.WriteNull("winner");
            }
            writer.WriteEndObject();
        }
    }
}
