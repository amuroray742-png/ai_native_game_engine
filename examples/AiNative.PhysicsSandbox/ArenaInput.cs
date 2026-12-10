using System;
using System.Collections.Generic;
using AiNative.Core;
using AiNative.Physics;

namespace AiNative.PhysicsSandbox
{
    public sealed class ArenaInput
    {
        public ArenaInput(int seat, int stickX, int stickZ, bool jump)
        {
            if (seat < 0 || seat >= ArenaRules.MaxPlayers)
            { throw new ArgumentOutOfRangeException(nameof(seat)); }
            _ = ArenaRules.StickImpulse(stickX, stickZ);
            Seat = seat;
            StickX = stickX;
            StickZ = stickZ;
            Jump = jump;
        }

        public int Seat { get; }
        public int StickX { get; }
        public int StickZ { get; }
        public bool Jump { get; }
    }

    public sealed class ArenaView
    {
        internal ArenaView(long tick, long? outcomeTick, int winnerSeat,
            IReadOnlyList<ArenaPlayer> players, IReadOnlyList<ObservedBody> bodies)
        {
            Tick = tick;
            OutcomeTick = outcomeTick;
            WinnerSeat = winnerSeat;
            Players = players;
            Bodies = bodies;
        }

        public long Tick { get; }
        public long? OutcomeTick { get; }
        public int WinnerSeat { get; }
        public IReadOnlyList<ArenaPlayer> Players { get; }
        public IReadOnlyList<ObservedBody> Bodies { get; }
    }

    public sealed class ArenaContact : GameEvent
    {
        internal ArenaContact(PhysicsContact contact) => Contact = contact;
        public PhysicsContact Contact { get; }
    }
}
