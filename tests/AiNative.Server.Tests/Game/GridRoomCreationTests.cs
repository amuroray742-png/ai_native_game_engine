using AiNative.Server.Rooms;
using System.Text.Json;
using System.Threading.Tasks;
using AiNative.GridGame.Multiplayer.Protocol;
using AiNative.GridGame.Server;
using Xunit;

namespace AiNative.Server.Tests.Game;

public sealed class GridRoomCreationTests
{
    [Fact]
    public async Task BaselinesPublishOnlyBoardGeometryFromTheServerScenario()
    {
        var match = new GridRoomFixture();
        JsonElement board = JsonSerializer.Deserialize<JsonElement>("""{"width":5,"height":3,"obstacles":[{"x":2,"y":1}]}""");
        using JsonDocument config = JsonDocument.Parse("""
            {"width":5,"height":3,"obstacles":[{"x":2,"y":1}],"actionPointsPerTurn":3,"attackDamage":1,
             "units":[{"id":1,"side":"A","position":{"x":0,"y":0},"health":4},
                      {"id":2,"side":"B","position":{"x":4,"y":0},"health":4}]}
            """);
        await using var room = GridGameRoom.Create(match.Route, config.RootElement, seed: 5);
        config.Dispose();

        var waiting = await room.AdmitAsync(match.A.PlayerId);
        Assert.Null(waiting.Tick);
        CheckBoard(waiting);
        await match.Start(room);
        CheckBoard(await room.SnapshotAsync(match.A.PlayerId));
        await room.DisconnectAsync(match.A.PlayerId, match.A.Connection);
        var replacement = match.A.Connection with { ConnectionGeneration = 2 };
        CheckBoard(await room.BindAsync(match.A.PlayerId, replacement));
        var resumed = await room.SynchronizeAsync(match.A.PlayerId, replacement);
        Assert.Equal("Running", resumed.Status);
        CheckBoard(resumed);

        void CheckBoard(RoomFrame snapshot)
        {
            Assert.True(JsonElement.DeepEquals(board, GridWireJson.DecodeConfiguration(snapshot.Configuration)));
        }
    }

    [Fact]
    public async Task RoomKeepsItsServerConfigurationUntilPlayersArrive()
    {
        var match = new GridRoomFixture();
        GridGameRoom room;
        using (JsonDocument config = JsonDocument.Parse("""
            {"width":3,"height":2,"obstacles":[],"actionPointsPerTurn":2,"attackDamage":1,
             "units":[{"id":1,"side":"A","position":{"x":0,"y":0},"health":2},
                      {"id":2,"side":"B","position":{"x":2,"y":0},"health":2}]}
            """))
        {
            room = GridGameRoom.Create(match.Route, config.RootElement, seed: 42);
        }
        await using (room)
        {
            await match.Start(room);
            var reply = await room.SubmitAsync(match.Request(match.A, 1, 0, GridRoomFixture.MoveRight));
            Assert.Equal("Ok", reply.Code);
            Assert.Equal(1L, reply.Tick);
        }
    }
}
