#nullable enable
using System;
using System.Collections.Generic;
using AiNative.Core;

namespace Challenge
{
    public sealed class Round : IGameSimulation<Choice, Board, RoundState>
    {
        public const string Id = "relay-run", Objective = "Collect all flags before time runs out", Left = "Left", Right = "Right";
        public const int Hz = 20;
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
}
