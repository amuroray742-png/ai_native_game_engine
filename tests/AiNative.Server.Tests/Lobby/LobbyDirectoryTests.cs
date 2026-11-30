using System;
using System.Linq;
using AiNative.Server.Configuration;
using AiNative.Server.Lobby;
using AiNative.Server.Protocol.Messages;
using AiNative.Server.Tests.Integration;
using Xunit;

namespace AiNative.Server.Tests.Lobby;

public sealed class LobbyDirectoryTests
{
    private readonly ControlFixture _f = new();
    private readonly LobbyDirectory _directory;
    private readonly object _create = new { type = "Create", gameId = "grid", gameVersion = "1" };
    public LobbyDirectoryTests()
    {
        _directory = new LobbyDirectory(_f.Deployment, new ServerBudgets(), _f.Send, _f, () => Assert.Fail());
        Register(_f.Worker);
        Register(_f.Worker with { ServiceId = "worker-2", BootId = Guid.NewGuid() });
    }

    private void Register(ServerPeer peer) => _f.Deliver(_directory, peer, "RegisterWorker", new
    { gameId = "grid", gameVersion = "1", configurationDigest = new string('a', 64), maxRoomThreads = "100" });

    private void Reserve(Guid playerId, Guid membershipOperationId, Guid? envelope = null) =>
        _f.Deliver(_directory, _f.Gateway, "ReserveMembership", new { membershipOperationId, playerId, intent = _create }, envelope);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void DroppedAllocationOrAdmissionQueriesOriginalWorkerAndRetainsUniquePlayer(bool droppedAllocation)
    {
        Guid player = Guid.NewGuid(), member = Guid.NewGuid();
        Reserve(player, member);
        var allocation = _f.Last("AllocateRoom");
        var route = new RoomRoute(_f.Epoch, allocation.Payload.GetProperty("roomId").GetGuid(), allocation.Peer.ServiceId, allocation.Peer.BootId, Guid.NewGuid());
        Guid allocationReply = allocation.Id;
        if (droppedAllocation)
        {
            Retry();
            var query = _f.Last("QueryAllocation");
            Assert.Equal(allocation.Peer, query.Peer);
            Assert.Equal(allocation.Id, query.Payload.GetProperty("allocationId").GetGuid());
            _f.Deliver(_directory, query.Peer, "AllocationResult", new { allocationId = allocation.Id, code = "Busy", route = (object?)null }, query.Id);
            allocationReply = query.Id;
        }
        _f.Deliver(_directory, allocation.Peer, "AllocationResult", new { allocationId = allocation.Id, code = "Ok", route }, allocationReply);
        var admit = _f.Last("AdmitPlayer");
        Reserve(Guid.NewGuid(), Guid.NewGuid());
        Assert.NotEqual(allocation.Peer, _f.Last("AllocateRoom").Peer);
        _f.Deliver(_directory, _f.Gateway, "ResolveMembership", new { playerId = player });
        Assert.Equal("Pending", ControlFixture.Code(_f.Last("ResolveMembershipResult").Payload));
        Guid admissionReply = admit.Id;
        if (!droppedAllocation)
        {
            Retry();
            var query = _f.Last("QueryMembership");
            Assert.Equal(admit.Peer, query.Peer);
            Assert.Equal(member, query.Payload.GetProperty("membershipOperationId").GetGuid());
            _f.Deliver(_directory, admit.Peer, "MembershipResult", new { membershipOperationId = member, playerId = player, route, code = "Busy", seat = (int?)null }, query.Id);
            admissionReply = query.Id;
        }
        Reserve(player, Guid.NewGuid());
        Assert.Equal("Busy", Result());
        _f.Deliver(_directory, admit.Peer, "MembershipResult", new { membershipOperationId = member, playerId = player, route, code = "Ok", seat = 0 }, admissionReply);
        Reserve(player, member);
        Assert.Equal("Ok", Result());
        Assert.Equal(2, _f.Sent.Count(m => m.Type == "AllocateRoom"));
        Assert.Single(_f.Sent, m => m.Type == "AdmitPlayer");
        _f.Deliver(_directory, allocation.Peer, "RoomClosed", new { route, reason = "PlayerLeft" });
        Reserve(player, member);
        Assert.Equal("RoomLost", Result());
        _f.Advance(121);
        _directory.Maintain();
        Reserve(player, member);
        Assert.Equal("OperationExpired", Result());
    }

    [Fact]
    public void NegativeQueryFencesLateSuccessAndSameEnvelopeCannotStartDifferentOperation()
    {
        Guid player = Guid.NewGuid(), id = Guid.NewGuid(), envelope = Guid.NewGuid();
        Reserve(player, id, envelope);
        var allocation = _f.Last("AllocateRoom");
        Reserve(Guid.NewGuid(), Guid.NewGuid(), envelope);
        Assert.Equal("OperationConflict", Result());
        Retry();
        _f.Deliver(_directory, allocation.Peer, "AllocationResult", new { allocationId = allocation.Id, code = "NotAllocated", route = (object?)null }, _f.Last("QueryAllocation").Id);
        var route = new RoomRoute(_f.Epoch, allocation.Payload.GetProperty("roomId").GetGuid(), allocation.Peer.ServiceId, allocation.Peer.BootId, Guid.NewGuid());
        _f.Deliver(_directory, allocation.Peer, "AllocationResult", new { allocationId = allocation.Id, code = "Ok", route }, allocation.Id);
        Reserve(player, id);
        Assert.Equal("NotAllocated", Result());
        Assert.DoesNotContain(_f.Sent, m => m.Type == "AdmitPlayer");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void IdleIdentityRetirementAndReservationHaveOneOrder(bool reserveFirst)
    {
        Guid playerId = Guid.NewGuid(), operation = Guid.NewGuid();
        if (reserveFirst)
        { Reserve(playerId, Guid.NewGuid()); }
        _f.Deliver(_directory, _f.Auth, "ExpireIdleIdentity", new { playerId }, operation);
        Assert.Equal(reserveFirst ? "Busy" : "Ok", ControlFixture.Code(_f.Last("ExpireIdleIdentityResult").Payload));
        if (!reserveFirst)
        {
            Reserve(playerId, Guid.NewGuid());
            Assert.Equal("SessionExpired", Result());
            Assert.DoesNotContain(_f.Sent, m => m.Type == "AllocateRoom");
        }
        _f.Deliver(_directory, _f.Auth, "ExpireIdleIdentity", new { playerId }, operation);
        Assert.Equal(reserveFirst ? "Busy" : "Ok", ControlFixture.Code(_f.Last("ExpireIdleIdentityResult").Payload));
    }

    [Fact]
    public void DrainingAndSuspectWorkersAreExcludedAndOnlyNewBootCanRegisterAfterLoss()
    {
        _f.Deliver(_directory, _f.Worker, "CapacityReport", new { activeThreads = "0", reservedThreads = "0", draining = true });
        Reserve(Guid.NewGuid(), Guid.NewGuid());
        var allocated = _f.Last("AllocateRoom");
        Assert.Equal("worker-2", allocated.Peer.ServiceId);
        _directory.Disconnected(allocated.Peer);
        Reserve(Guid.NewGuid(), Guid.NewGuid());
        Assert.Equal("Busy", Result());
        _f.Advance(30);
        _directory.Maintain();
        Assert.Equal("RoomLost", Result());
        Register(allocated.Peer);
        Assert.Equal("Rejected", ControlFixture.Code(_f.Last("RegisterWorkerResult").Payload));
        var restarted = allocated.Peer with { BootId = Guid.NewGuid() };
        _f.Deliver(_directory, restarted, "RegisterWorker", new
        { gameId = "grid", gameVersion = "1", configurationDigest = new string('b', 64), maxRoomThreads = "100" });
        Assert.Equal("Rejected", ControlFixture.Code(_f.Last("RegisterWorkerResult").Payload));
        Register(restarted);
        Reserve(Guid.NewGuid(), Guid.NewGuid());
        Assert.Equal(restarted, _f.Last("AllocateRoom").Peer);
    }

    [Fact]
    public void FullLedgerKeepsLostWorkerFencedUntilControlGroupStops()
    {
        int retirements = 0;
        var lobby = new LobbyDirectory(_f.Deployment, new ServerBudgets(), _f.Send, _f, () => retirements++);
        var registration = new { gameId = "grid", gameVersion = "1", configurationDigest = new string('a', 64), maxRoomThreads = "100" };
        _f.Deliver(lobby, _f.Worker, "RegisterWorker", registration);
        for (int i = 0; i < 5000; i++)
        {
            _f.Deliver(lobby, _f.Auth, "ExpireIdleIdentity", new { playerId = Guid.NewGuid() });
            _f.Sent.Clear();
        }
        lobby.Disconnected(_f.Worker);
        _f.Advance(30);
        lobby.Maintain();
        Assert.True(retirements > 0);
        _f.Deliver(lobby, _f.Worker with { BootId = Guid.NewGuid() }, "RegisterWorker", registration);
        Assert.Equal("Rejected", ControlFixture.Code(_f.Last("RegisterWorkerResult").Payload));
    }

    private string Result() => ControlFixture.Code(_f.Last("ReserveMembershipResult").Payload);
    private void Retry() { _f.Advance(5); _directory.Maintain(); }
}
