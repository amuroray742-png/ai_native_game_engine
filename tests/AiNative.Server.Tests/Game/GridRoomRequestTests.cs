using System;
using System.Text.Json;
using AiNative.GridGame;
using AiNative.GridGame.Server;
using AiNative.Hosting;
using Xunit;

namespace AiNative.Server.Tests.Game;

public sealed class GridRoomRequestTests
{
    [Theory]
    [InlineData("""{"type":"Move","unitId":1e10000,"direction":"Right"}""")]
    [InlineData("""{"type":"Move","unitId":-0,"direction":"Left"}""")]
    [InlineData("""{"type":"Attack","unitId":1,"targetId":2147483648}""")]
    [InlineData("""{"type":"EndTurn","side":"A"}""")]
    [InlineData("""{"type":"EndTurn","extra":3}""")]
    [InlineData("""{"type":"Move","unitId":1,"direction":"up"}""")]
    [InlineData("""{"type":"Move","unitId":1,"direction":"0"}""")]
    [InlineData("""{"type":"Attack","unitId":1}""")]
    [InlineData("""{}""")]
    [InlineData("""{"type":"Unknown","extra":[{"z":null,"a":true},1.20e-8]}""")]
    public void InvalidIntentKeepsCompleteCanonicalDigest(string command)
    {
        var fixture = new GridRoomFixture();
        GridRoomRequest request = fixture.Request(fixture.A, 7, 3, command);
        JsonElement expected = JsonSerializer.SerializeToElement(new
        {
            match = new { controlEpoch = fixture.Route.ControlEpoch, roomId = fixture.Route.RoomId },
            expectedTick = "3",
            command = JsonSerializer.Deserialize<JsonElement>(command)
        });
        Assert.Equal(JsonData.Hash(expected), request.Digest);
        Assert.Null(request.Prepare(Side.B));
    }

    [Fact]
    public void MoveUsesTheSuppliedSeatAndHashesOnlyMatchTickAndOriginalIntent()
    {
        var fixture = new GridRoomFixture();
        GridRoomRequest first = fixture.Request(fixture.A, 1, 0, GridRoomFixture.MoveRight);
        GridRoomRequest retry = fixture.Request(fixture.B, 9, 0,
            """{ "direction":"R\u0069ght", "unitId":1, "type":"Move" }""", "another-request");

        Assert.Equal(first.Digest, retry.Digest);
        Assert.Equal(fixture.Route, retry.Route);
        Assert.Equal(fixture.B.PlayerId, retry.PlayerId);
        Assert.Equal(fixture.B.Connection, retry.Connection);
        Assert.Equal("another-request", retry.RequestId);
        Assert.Equal(9, retry.RequestSequence);
        Assert.Equal(0, retry.ExpectedTick);
        Move move = Assert.IsType<Move>(retry.Prepare(Side.B));
        Assert.Equal(Side.B, move.Side);
        Assert.Equal(1, move.UnitId);
        Assert.Equal(MoveDirection.Right, move.Direction);
    }

    [Fact]
    public void EquivalentMatchUuidSpellingsProduceSameDigest()
    {
        var fixture = new GridRoomFixture();
        var route = fixture.Route with { RoomId = Guid.Parse("abcdefff-abcd-abcd-abcd-123456789012") };
        GridRoomRequest lower = fixture.Request(fixture.A, 1, 0, GridRoomFixture.EndTurn, route: route);
        GridRoomRequest upper = fixture.Request(fixture.A, 1, 0, GridRoomFixture.EndTurn, route: route, uppercaseMatch: true);
        Assert.Equal(lower.Route, upper.Route);
        Assert.Equal(lower.Digest, upper.Digest);
    }
}
