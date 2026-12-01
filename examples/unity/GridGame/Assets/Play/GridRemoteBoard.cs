#nullable enable
using System.Collections.Generic;
using AiNative.GridGame;
using AiNative.GridGame.Multiplayer.Protocol.Wire;
using AiNative.Hosting;

namespace AiNative.Examples.GridGame.Play
{
    internal sealed class GridRemoteBoard
    {
        private readonly int _width;
        private readonly int _height;
        private readonly GridPosition[] _obstacles;

        internal GridRemoteBoard(Board board)
        {
            _width = board.Width;
            _height = board.Height;
            Require(_width > 0 && _height > 0 && (long)_width * _height <= 4096, "configuration");
            _obstacles = new GridPosition[board.Obstacles.Items.Count];
            for (int i = 0; i < _obstacles.Length; i++) { _obstacles[i] = Position(board.Obstacles.Items[i]); }
        }

        internal GridGameView Read(Observation observation, GridGameView? previous)
        {
            var units = new List<UnitDefinition>();
            var ids = new HashSet<int>();
            foreach (Pawn unit in observation.Units.Items)
            {
                Require(unit.Id > 0 && ids.Add(unit.Id) && unit.Health >= 0, "unit");
                units.Add(new UnitDefinition(unit.Id, ReadSide(unit.Side), Position(unit.Position), unit.Health));
            }
            Require(units.Count == 2 && units[0].Side != units[1].Side, "units");
            if (previous != null)
            {
                foreach (UnitDefinition piece in previous.Units)
                {
                    Require(units.Exists(unit => unit.Id == piece.Id && unit.Side == piece.Side), "units");
                }
            }
            return new GridGameView(_width, _height, _obstacles, units.ToArray(), ReadSide(observation.ActiveSide),
                observation.ActionPoints, observation.TurnIndex, observation.WinnerNull ? (Side?)null : ReadSide(observation.Winner));
        }

        private GridPosition Position(Point point)
        {
            Require(point.X >= 0 && point.X < _width && point.Y >= 0 && point.Y < _height, "position");
            return new GridPosition(point.X, point.Y);
        }

        private static Side ReadSide(string side) => side switch
        {
            "A" => Side.A, "B" => Side.B, _ => throw new ProtocolException("InvalidMessage", "Unknown GridGame side.")
        };

        private static void Require(bool condition, string field)
        {
            if (!condition) { throw new ProtocolException("InvalidProtocol", "Invalid GridGame board.", field); }
        }
    }
}
