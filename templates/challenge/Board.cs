#nullable enable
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
}
