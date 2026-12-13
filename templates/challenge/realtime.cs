using System;
using System.Collections.Generic;
using System.Text.Json;
using AiNative.Core;
using AiNative.Hosting;

namespace Challenge
{
    public sealed class Round : IGameSimulation<Choice, Board, RoundState>
    {
        public const string Id = "relay-run", Objective = "Collect all flags before time runs out", Left = "Left", Right = "Right";
        public const int Hz = 20;
        public static IReadOnlyList<Type> Types => new[] { typeof(Round) };
        public static IReadOnlyList<string> Libraries => Array.Empty<string>();
        private readonly int _goal;
        private int _position, _remaining = Hz * 20, _direction;

        public Round(int goal) { _goal = goal; }
        public Round(int goal, RoundState state) : this(goal)
        {
            _position = state.Position;
            _remaining = state.Remaining;
            _direction = state.Direction;
        }

        public CommandResult Execute(Choice command, DeterministicRandom random)
        {
            if (_remaining == 0 || _position == _goal) { return CommandResult.Rejected("Finished"); }
            _direction = command.Right ? 1 : -1;
            return CommandResult.Accepted();
        }

        // 每半秒越过一道旗，由右侧开始，左右交替。方向错误会退回上一道。
        public IReadOnlyList<GameEvent> Advance(StepContext context)
        {
            if (_remaining == 0 || _position == _goal) { return Array.Empty<GameEvent>(); }
            _remaining--;
            if (_remaining % (Hz / 2) == 0)
            {
                int required = _position % 2 == 0 ? 1 : -1;
                _position = _direction == required ? _position + 1 : Math.Max(0, _position - 1);
            }
            return Array.Empty<GameEvent>();
        }

        public Board GetState() => new Board(_position, _goal, _remaining, _position % 2,
            _position == _goal ? "All flags collected" : _remaining == 0 ? "Time up" : "");

        public RoundState ExportState() => new RoundState { Position = _position, Remaining = _remaining, Direction = _direction };
        public void Dispose() { }
    }

    public struct RoundState
    {
        public int Position, Remaining, Direction;
    }

    internal static class RoundCodec
    {
        public static RoundState Read(JsonElement state, int goal, long processed)
        {
            ProtocolJson.Object(state, "$.state", "position", "remaining", "direction");
            int position = ChallengeModule.Number(state, "position", 0, goal);
            int remaining = ChallengeModule.Number(state, "remaining", 0, Round.Hz * 20);
            int direction = ChallengeModule.Number(state, "direction", -1, 1);
            return new RoundState { Position = position, Remaining = remaining, Direction = direction };
        }

        public static JsonElement Write(RoundState state) => JsonData.Write(w =>
        {
            w.WriteStartObject();
            w.WriteNumber("position", state.Position);
            w.WriteNumber("remaining", state.Remaining);
            w.WriteNumber("direction", state.Direction);
            w.WriteEndObject();
        });
    }
}
