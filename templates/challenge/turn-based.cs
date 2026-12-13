using System;
using System.Collections.Generic;
using System.Text.Json;
using AiNative.Core;
using AiNative.Hosting;

namespace Challenge
{
    public sealed class Round : IGameSimulation<Choice, Board, RoundState>
    {
        public const string Id = "last-stone", Objective = "Take the last stone", Left = "Take 1", Right = "Take 2";
        public const int Hz = 0;
        public static IReadOnlyList<Type> Types => new[] { typeof(Round) };
        public static IReadOnlyList<string> Libraries => Array.Empty<string>();
        private readonly int _goal;
        private int _taken, _turns;

        public Round(int goal) { _goal = goal; }
        public Round(int goal, RoundState state) : this(goal)
        {
            _taken = state.Taken;
            _turns = state.Turns;
        }

        public CommandResult Execute(Choice command, DeterministicRandom random)
        {
            if (_taken == _goal) { return CommandResult.Rejected("Finished"); }
            if (command.Seat != _turns % 2) { return CommandResult.Rejected("WrongTurn"); }
            int count = command.Right ? 2 : 1;
            if (_taken + count > _goal) { return CommandResult.Rejected("TooMany"); }
            _taken += count;
            _turns++;
            return CommandResult.Accepted();
        }

        public IReadOnlyList<GameEvent> Advance(StepContext context) => Array.Empty<GameEvent>();
        public Board GetState() => new Board(_taken, _goal, _goal - _taken, _turns % 2,
            _taken == _goal ? $"Player {2 - _turns % 2} wins" : "");

        public RoundState ExportState() => new RoundState { Taken = _taken, Turns = _turns };
        public void Dispose() { }
    }

    public struct RoundState
    {
        public int Taken, Turns;
    }

    internal static class RoundCodec
    {
        public static RoundState Read(JsonElement state, int goal, long processed)
        {
            ProtocolJson.Object(state, "$.state", "taken", "turns");
            int taken = ChallengeModule.Number(state, "taken", 0, goal);
            int turns = ChallengeModule.Number(state, "turns", (taken + 1) / 2, taken);
            JsonData.Require(turns <= processed, "InvalidState", "$.state.turns");
            return new RoundState { Taken = taken, Turns = turns };
        }

        public static JsonElement Write(RoundState state) => JsonData.Write(w =>
        {
            w.WriteStartObject();
            w.WriteNumber("taken", state.Taken);
            w.WriteNumber("turns", state.Turns);
            w.WriteEndObject();
        });
    }
}
