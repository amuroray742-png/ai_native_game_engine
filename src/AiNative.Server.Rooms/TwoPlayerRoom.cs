using System;
using AiNative.Core;
using AiNative.Server.Protocol.Messages;

namespace AiNative.Server.Rooms
{
    /// <summary>双人自动开局的兼容入口。</summary>
    public class TwoPlayerRoom : PlayerRoom
    {
        /// <summary>在房间线程创建回合制适配。外部代码不接触成员绑定和消息队列。</summary>
        protected TwoPlayerRoom(RoomRoute route, Func<TurnRoomGame> create, TimeProvider clock)
            : base(route, room => new TurnRoomGame.Adapter(room, route, create(), clock))
        {
        }

        internal TwoPlayerRoom(RoomRoute route, Func<PlayerRoom, PlayerRoomState> createState) : base(route, createState) { }

        internal static Func<RoomRoute, Action, TwoPlayerRoom> RealtimeFactory(Func<IRealtimeRoomGame> create,
            int ticksPerSecond, int snapshotIntervalTicks, TimeProvider clock)
        {
            ArgumentNullException.ThrowIfNull(create);
            return RealtimeFactory(() => create, factory => factory(), ticksPerSecond, snapshotIntervalTicks, clock);
        }

        internal static Func<RoomRoute, Action, TwoPlayerRoom> RealtimeFactory<TSettings>(Func<TSettings> readSettings,
            Func<TSettings, IRealtimeRoomGame> create, int ticksPerSecond, int snapshotIntervalTicks, TimeProvider clock)
        {
            ArgumentNullException.ThrowIfNull(readSettings);
            ArgumentNullException.ThrowIfNull(create);
            ArgumentOutOfRangeException.ThrowIfZero(ticksPerSecond);
            var timing = new SimulationTiming(ticksPerSecond);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(snapshotIntervalTicks);
            return (route, frameReady) =>
            {
                var settings = readSettings();
                return new TwoPlayerRoom(route, room => new RealtimeRoomState(room, route, _ => create(settings),
                    frameReady, clock, timing.TicksPerSecond, snapshotIntervalTicks));
            };
        }
    }
}
