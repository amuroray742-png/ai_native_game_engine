using System;
using System.Text.Json;
using AiNative.GridGame;
using AiNative.GridGame.Multiplayer.Protocol;
using AiNative.GridGame.Server;
using AiNative.Hosting;
using Google.Protobuf;
using Xunit;

namespace AiNative.Server.Tests.Game;

public sealed class GridRoomRequestTests
{
    [Theory]
    [InlineData("""{"type":"Move","unitId":1,"direction":"up"}""")]
    [InlineData("""{"type":"Move","unitId":1,"direction":"0"}""")]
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
    public void ReorderedMoveFieldsHaveTheSameCanonicalDigest()
    {
        var fixture = new GridRoomFixture();
        var first = fixture.Request(fixture.A, 1, 0, GridRoomFixture.MoveRight);
        // Move.direction precedes Move.unit_id.
        var reordered = ByteString.CopyFrom(Convert.FromHexString("0A09120552696768740801"));
        Assert.Equal(first.Digest, fixture.Request(fixture.A, 1, 0, reordered).Digest);
    }

    [Theory]
    [InlineData("1A020801")] // unknown EndTurn field
    [InlineData("1A001A00")] // duplicate oneof member
    [InlineData("12020801")] // missing Attack.target_id
    public void InvalidWireCommandIsRejectedBeforeRoomAdmission(string hex)
    {
        var fixture = new GridRoomFixture();
        var bytes = ByteString.CopyFrom(Convert.FromHexString(hex));
        Assert.Equal("InvalidMessage", Assert.Throws<ProtocolException>(() => fixture.Request(fixture.A, 1, 0, bytes)).Code);
    }
}
