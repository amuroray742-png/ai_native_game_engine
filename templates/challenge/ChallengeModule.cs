using System;
using System.Collections.Generic;
using System.Text.Json;
using AiNative.Core;
using AiNative.Hosting;

namespace Challenge
{
    public sealed class Choice
    {
        public Choice(int seat, bool right) { Seat = seat; Right = right; }
        public int Seat { get; }
        public bool Right { get; }
    }

    public readonly struct Board
    {
        public Board(int position, int goal, int remaining, int turn, string result)
        {
            Position = position;
            Goal = goal;
            Remaining = remaining;
            Turn = turn;
            Result = result;
        }
        public int Position { get; }
        public int Goal { get; }
        public int Remaining { get; }
        public int Turn { get; }
        public string Result { get; }
    }

    public sealed class ChallengeModule : IGameModule
    {
        public string Id => Round.Id;
        public int Version => 1;
        public SimulationTiming Timing { get; } = new SimulationTiming(Round.Hz);
        public IReadOnlyList<Type> CodeTypes => Round.Types;
        public IReadOnlyList<string> NativeLibraries => Round.Libraries;

        public JsonElement Description => JsonData.Write(w =>
        {
            w.WriteStartObject();
            w.WriteString("id", Id);
            w.WriteNumber("version", Version);
            w.WriteNumber("ticksPerSecond", Timing.TicksPerSecond);
            w.WriteString("objective", Round.Objective);
            w.WriteStartArray("commands");
            w.WriteStringValue("Left(seat)");
            w.WriteStringValue("Right(seat)");
            w.WriteEndArray();
            w.WriteStartObject("commandSchema");
            w.WriteStartObject("Left");
            w.WriteStartObject("seat");
            w.WriteNumber("min", 0);
            w.WriteNumber("max", 1);
            w.WriteEndObject();
            w.WriteEndObject();
            w.WriteStartObject("Right");
            w.WriteStartObject("seat");
            w.WriteNumber("min", 0);
            w.WriteNumber("max", 1);
            w.WriteEndObject();
            w.WriteEndObject();
            w.WriteEndObject();
            w.WriteStartObject("configurationSchema");
            w.WriteStartObject("goal");
            w.WriteNumber("min", 3);
            w.WriteNumber("max", 15);
            w.WriteEndObject();
            w.WriteEndObject();
            w.WriteString("terminalField", "result");
            w.WriteStartArray("observationFields");
            w.WriteStringValue("position");
            w.WriteStringValue("goal");
            w.WriteStringValue("turn");
            w.WriteStringValue("remaining");
            w.WriteStringValue("result");
            w.WriteEndArray();
            w.WriteEndObject();
        });

        public JsonElement ReadConfiguration(JsonElement value)
        {
            ProtocolJson.Object(value, "$.configuration", "goal");
            int goal = Number(value, "goal", 3, 15);
            return JsonData.Write(w =>
            {
                w.WriteStartObject();
                w.WriteNumber("goal", goal);
                w.WriteEndObject();
            });
        }

        internal static int Number(JsonElement value, string key, int min, int max)
        {
            int number = ProtocolJson.Int32(value.GetProperty(key), "$." + key);
            JsonData.Require(number >= min && number <= max, "OutOfRange", "$." + key);
            return number;
        }

        public static JsonElement Encode(Choice input) => JsonData.Write(w =>
        {
            w.WriteStartObject();
            w.WriteString("type", input.Right ? "Right" : "Left");
            w.WriteNumber("seat", input.Seat);
            w.WriteEndObject();
        });

        public static Choice Decode(JsonElement value)
        {
            ProtocolJson.Object(value, "$.command", "type", "seat");
            string type = ProtocolJson.String(value.GetProperty("type"), "$.command.type");
            JsonData.Require(type == "Left" || type == "Right", "UnknownCommand", "$.command.type");
            return new Choice(Number(value, "seat", 0, 1), type == "Right");
        }

        public JsonElement ReadCommand(JsonElement value) => Encode(Decode(value));

        public void ValidateResult(JsonElement result)
        {
            JsonData.Require(!ProtocolJson.Array(result.GetProperty("events"), "$.events").MoveNext(), "InvalidReplay", "$.events");
            foreach (var input in result.GetProperty("inputs").EnumerateArray())
            {
                if (input.GetProperty("accepted").GetBoolean()) { continue; }
                string error = input.GetProperty("error").GetString();
                JsonData.Require(error == "Finished" || error == "WrongTurn" || error == "TooMany", "InvalidReplay", "$.inputs");
            }
        }

        public JsonElement ReadState(JsonElement configuration, JsonElement state, long processed) =>
            RoundCodec.Write(RoundCodec.Read(state, Number(configuration, "goal", 3, 15), processed));

        public IHostedGame Create(JsonElement configuration, ulong seed)
        {
            int goal = ReadConfiguration(configuration).GetProperty("goal").GetInt32();
            return new ChallengeSession(SimulationRuntime<Choice, Board, RoundState>.Create(() => new Round(goal), seed, Timing));
        }

        public IHostedGame Restore(JsonElement configuration, JsonElement state, RuntimeState runtime)
        {
            int goal = ReadConfiguration(configuration).GetProperty("goal").GetInt32();
            JsonData.Require(runtime.Timing.TicksPerSecond == Round.Hz, "TimingMismatch", "$.runtime");
            var snapshot = new SimulationSnapshot<RoundState>(runtime, RoundCodec.Read(state, goal, runtime.Processed));
            return new ChallengeSession(SimulationRuntime<Choice, Board, RoundState>.Restore(snapshot, saved => new Round(goal, saved)));
        }
    }

    public sealed class ChallengeSession : HostedGame<Choice, Board, RoundState>, IGameCompletion, IPlayerGameInput, IGameActions
    {

        public bool Exhaustive => true;
        public IEnumerable<JsonElement> AvailableActions()
        {
            Board board = Runtime.GetState();
            if (board.Result.Length != 0) { yield break; }
            for (int seat = 0; seat < 2; seat++)
            {
                if (Round.Id == "last-stone" && board.Turn != seat) { continue; }
                yield return ChallengeModule.Encode(new Choice(seat, false));
                if (Round.Id != "last-stone" || board.Remaining >= 2)
                {
                    yield return ChallengeModule.Encode(new Choice(seat, true));
                }
            }
        }

        internal ChallengeSession(SimulationRuntime<Choice, Board, RoundState> runtime) : base(runtime) { }
        public bool IsFinished => Runtime.GetState().Result.Length > 0;
        public bool LocalHotSeat { private get; set; }

        public long SubmitFor(int seat, JsonElement command)
        {
            var choice = ChallengeModule.Decode(command);
            // 联机身份只信任房间，单机同屏由当前行动方操作。
            return Submit(new Choice(LocalHotSeat ? Runtime.GetState().Turn : seat, choice.Right));
        }

        protected override Choice ReadCommand(JsonElement value) => ChallengeModule.Decode(value);
        protected override void WriteState(Utf8JsonWriter w, RoundState state) => RoundCodec.Write(state).WriteTo(w);
        protected override void WriteEvent(Utf8JsonWriter w, GameEvent value) => throw new ArgumentException("Unexpected event");

        protected override void WriteObservation(Utf8JsonWriter w, Board board)
        {
            w.WriteStartObject();
            w.WriteNumber("position", board.Position);
            w.WriteNumber("goal", board.Goal);
            w.WriteNumber("remaining", board.Remaining);
            w.WriteNumber("turn", board.Turn);
            w.WriteString("result", board.Result);
            w.WriteEndObject();
        }
    }
}
