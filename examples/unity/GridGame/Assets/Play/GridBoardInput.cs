#nullable enable
using System.Linq;
using AiNative.GridGame;

namespace AiNative.Examples.GridGame.Play
{
    internal static class GridBoardInput
    {
        internal static (int? SelectedUnit, GridCommand? Command) Choose(GridGameView view, GridPosition cell, int? selected)
        {
            if (cell.X < 0 || cell.Y < 0 || cell.X >= view.Width || cell.Y >= view.Height) { return default; }
            var side = view.ActiveSide;
            var target = view.Units.FirstOrDefault(u => u.Position.Equals(cell) && u.Health > 0);
            if (target != null && target.Side == side)
            {
                return (target.Id, null);
            }
            var unit = view.Units.FirstOrDefault(u => u.Id == selected && u.Side == side);
            if (unit == null) { return default; }
            if (target != null) { return (null, new Attack(side, unit.Id, target.Id)); }
            MoveDirection? direction = (cell.X - unit.Position.X, cell.Y - unit.Position.Y) switch
            {
                (1, 0) => MoveDirection.Right, (-1, 0) => MoveDirection.Left,
                (0, 1) => MoveDirection.Up, (0, -1) => MoveDirection.Down, _ => null
            };
            return (null, direction.HasValue ? new Move(side, unit.Id, direction.Value) : null);
        }
    }
}
