using System;
using System.Text.Json;
using AiNative.GridGame.Hosting;
using AiNative.GridGame.Multiplayer.Protocol;
using AiNative.Server.Protocol.Messages;
using AiNative.Server.Rooms;

namespace AiNative.GridGame.Server
{
    /// <summary>Worker 的内存房间入口。普通请求与可信控制请求共用 FIFO；返回的任务在房间线程完成业务处理后结算。</summary>
    public sealed class GridGameRoom : TwoPlayerRoom
    {
        /// <summary>从服务器配置和种子开房。配置可在返回后释放；第二个席位加入时才创建对局。</summary>
        public static GridGameRoom Create(RoomRoute route, JsonElement configuration, ulong seed, TimeProvider? clock = null, GridRoomTraceOptions? trace = null)
        {
            var module = new GridGameModule();
            return new GridGameRoom(route, configuration, validated => module.CreatePlay(validated, seed), clock, trace);
        }

        /// <summary>工厂在第二次成功占席时在房间线程调用一次，须以传入的规范配置创建仅归本局所有的全新 GridHost。</summary>
        public GridGameRoom(RoomRoute route, JsonElement configuration, Func<JsonElement, GridHost> createHost, TimeProvider? clock = null, GridRoomTraceOptions? trace = null)
            : base(route, Prepare(route, configuration, createHost, clock ?? TimeProvider.System, trace)) { }

        private static Func<TwoPlayerRoom, TwoPlayerRoomState> Prepare(RoomRoute route, JsonElement configuration,
            Func<JsonElement, GridHost> createHost, TimeProvider clock, GridRoomTraceOptions? trace)
        {
            ArgumentNullException.ThrowIfNull(createHost);
            JsonElement ownedConfiguration = configuration.Clone();
            return room =>
            {
                var roomTrace = trace == null ? null : new GridRoomTrace(route, trace);
                JsonElement validated;
                try
                { validated = new GridGameModule().ReadConfiguration(ownedConfiguration); }
                catch
                {
                    roomTrace?.Publish("InvalidConfiguration");
                    throw;
                }
                JsonElement board = JsonSerializer.SerializeToElement(new
                {
                    width = validated.GetProperty("width"),
                    height = validated.GetProperty("height"),
                    obstacles = validated.GetProperty("obstacles")
                });
                return new GridGameRoomState(room, route, GridWireJson.EncodeConfiguration(board), () => createHost(validated),
                    clock, roomTrace, validated);
            };
        }
    }
}
