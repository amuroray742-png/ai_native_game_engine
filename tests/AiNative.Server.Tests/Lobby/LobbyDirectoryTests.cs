using System;
using System.Linq;
using AiNative.Server.Configuration;
using AiNative.Server.Game;
using AiNative.Server.Lobby;
using AiNative.Server.Protocol.Messages;
using AiNative.Server.Protocol.Serialization;
using AiNative.Server.Tests.Integration;
using AiNative.Server.Tests.Protocol;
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

    private object Connection(Guid player, string generation) => new
    {
        gatewayId = _f.Gateway.ServiceId,
        gatewayBootId = _f.Gateway.BootId,
        connectionId = player,
        connectionGeneration = generation
    };

    private void Reserve(Guid playerId, Guid membershipOperationId, Guid? envelope = null)
    {
        var connection = Connection(playerId, "1");
        _f.Deliver(_directory, _f.Auth, "ClaimSession", new { playerId, connection }, playerId);
        _f.Deliver(_directory, _f.Gateway, "ReserveMembership", new { membershipOperationId, playerId, connection, intent = _create }, envelope);
    }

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
    public void RecoveryRequiresExactInventoryAndAckBeforeOriginalLostDeadline()
    {
        Guid player = Guid.NewGuid(), member = Guid.NewGuid();
        Reserve(player, member);
        var allocation = _f.Last("AllocateRoom");
        var route = new RoomRoute(_f.Epoch, allocation.Payload.GetProperty("roomId").GetGuid(),
            allocation.Peer.ServiceId, allocation.Peer.BootId, Guid.NewGuid());
        _f.Deliver(_directory, allocation.Peer, "AllocationResult", new { allocationId = allocation.Id, code = "Ok", route }, allocation.Id);
        _directory.Disconnected(allocation.Peer);
        string Reconcile(Guid operation, params object[] rooms)
        {
            _f.Deliver(_directory, allocation.Peer, "ReconcileWorker", new { offset = "0", rooms, draining = false }, operation);
            return ControlFixture.Code(_f.Last("ReconcileWorkerResult").Payload);
        }
        object Entry(Guid id) => new { allocationId = id, route.RoomId, route.RoomIncarnation, endReason = (string?)null };
        Assert.Equal("Rejected", Reconcile(Guid.NewGuid()));
        Assert.Equal("Rejected", Reconcile(Guid.NewGuid(), Entry(Guid.NewGuid())));
        Guid valid = Guid.NewGuid();
        Assert.Equal("Ok", Reconcile(valid, Entry(allocation.Id)));
        void Confirm(Guid id) => _f.Deliver(_directory, allocation.Peer, "WorkerResumed", new { reconciliationId = id }, id);
        int Available()
        {
            _f.Deliver(_directory, _f.Gateway, "GatewayReadyQuery", new { nonce = "1" });
            return _f.Last("GatewayReadyResult").Payload.GetProperty("workers").GetArrayLength();
        }
        Confirm(Guid.NewGuid());
        Assert.Equal(1, Available());
        Confirm(valid);
        Assert.Equal(2, Available());
        _directory.Disconnected(allocation.Peer);
        _f.Advance(29);
        Assert.Equal("Ok", Reconcile(valid, Entry(allocation.Id)));
        _directory.Disconnected(allocation.Peer);
        _f.Advance(1);
        Confirm(valid);
        Assert.Equal("Rejected", Reconcile(valid, Entry(allocation.Id)));
        Assert.Equal(1, Available());
    }

    [Fact]
    public void SmallFrameBudgetReconcilesAllPagesBeforeMakingWorkerAvailable()
    {
        Reserve(Guid.NewGuid(), Guid.NewGuid());
        var alloc = _f.Last("AllocateRoom");
        var route = new RoomRoute(_f.Epoch, alloc.Payload.GetProperty("roomId").GetGuid(),
            alloc.Peer.ServiceId, alloc.Peer.BootId, Guid.NewGuid());
        _f.Deliver(_directory, alloc.Peer, "AllocationResult", new { allocationId = alloc.Id, code = "Ok", route }, alloc.Id);
        _directory.Disconnected(alloc.Peer);
        // 末页才列出大厅唯一已知的活动房间。中间页只包含已关闭的摘要。
        var rooms = Enumerable.Range(0, 74).Select(_ => new WorkerRoomEntry(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "PlayerLeft"))
            .Append(new WorkerRoomEntry(alloc.Id, route.RoomId, route.RoomIncarnation, null)).ToArray();
        Guid id = Guid.NewGuid();
        var pages = new WorkerInventoryPages(new WorkerInventory(rooms, false), alloc.Peer, _f.Lobby, _f.Epoch, id, 4096);
        int count = 0;
        while (!pages.FinalSent)
        {
            var page = pages.Next();
            Assert.InRange(ServerCodec.Encode(page, id, alloc.Peer, _f.Lobby, _f.Epoch, _f.Epoch).Length, 1, 4096);
            _f.Deliver(_directory, alloc.Peer, page.BodyCase.ToString(), TestWire.Payload(page), id);
            if (!pages.FinalSent)
            {
                var ack = _f.Last("WorkerInventoryPageResult");
                Assert.Equal(id, ack.Id);
                Assert.Equal(pages.NextOffset.ToString(System.Globalization.CultureInfo.InvariantCulture), ack.Payload.GetProperty("nextOffset").GetString());
                var premature = new { reconciliationId = id };
                _f.Deliver(_directory, alloc.Peer, "WorkerResumed", premature, id);
                Assert.Equal("Rejected", ControlFixture.Code(_f.Last("WorkerResumeResult").Payload));
            }
            count++;
        }
        Assert.True(count > 1);
        Assert.Equal("Ok", ControlFixture.Code(_f.Last("ReconcileWorkerResult").Payload));
        _f.Deliver(_directory, alloc.Peer, "WorkerResumed", new { reconciliationId = id }, id);
        Assert.Equal("Ok", ControlFixture.Code(_f.Last("WorkerResumeResult").Payload));
    }

    [Fact]
    public void QuiesceRefusesNewReservationsButCompletesTheOriginalOperation()
    {
        Guid player = Guid.NewGuid(), member = Guid.NewGuid();
        Reserve(player, member);
        var allocated = _f.Last("AllocateRoom");
        _directory.StopNewReservations();
        Reserve(Guid.NewGuid(), Guid.NewGuid());
        Assert.Equal("Busy", Result());
        Reserve(player, member);
        Assert.Equal("Pending", Result());
        Assert.Equal(allocated, _f.Last("AllocateRoom"));
        _f.Deliver(_directory, _f.Gateway, "GatewayReadyQuery", new { nonce = "1" });
        Assert.Equal(0, _f.Last("GatewayReadyResult").Payload.GetProperty("workers").GetArrayLength());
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

    [Fact]
    public void ReplacedIdleConnectionCannotReserveOrRestoreItselfWithLateClaim()
    {
        Guid playerId = Guid.NewGuid();
        var old = Connection(playerId, "1");
        var current = Connection(playerId, "2");
        Guid first = Guid.NewGuid();
        _f.Deliver(_directory, _f.Auth, "ClaimSession", new { playerId, connection = old }, first);
        _f.Deliver(_directory, _f.Auth, "ClaimSession", new { playerId, connection = current });
        _f.Deliver(_directory, _f.Auth, "ClaimSession", new { playerId, connection = old }, first);
        Assert.Equal("StaleConnection", ControlFixture.Code(_f.Last("ResolveMembershipResult").Payload));
        _f.Deliver(_directory, _f.Gateway, "ReserveMembership", new { playerId, membershipOperationId = Guid.NewGuid(), connection = old, intent = _create });
        Assert.Equal("StaleConnection", Result());
        Assert.DoesNotContain(_f.Sent, m => m.Type == "AllocateRoom");
        _f.Deliver(_directory, _f.Gateway, "ReserveMembership", new { playerId, membershipOperationId = Guid.NewGuid(), connection = current, intent = _create });
        Assert.Single(_f.Sent, m => m.Type == "AllocateRoom");
    }

    [Fact]
    public void PendingClaimRetainsReservationAndRetryCannotClaimAfterAllocationTerminates()
    {
        Guid playerId = Guid.NewGuid();
        Reserve(playerId, Guid.NewGuid());
        var allocate = _f.Last("AllocateRoom");
        Guid request = Guid.NewGuid();
        var candidate = Connection(playerId, "2");
        _f.Deliver(_directory, _f.Auth, "ClaimSession", new { playerId, connection = candidate }, request);
        Assert.Equal("Pending", ControlFixture.Code(_f.Last("ResolveMembershipResult").Payload));
        _f.Deliver(_directory, allocate.Peer, "AllocationResult", new { allocationId = allocate.Id, code = "Rejected", route = (object?)null }, allocate.Id);
        _f.Deliver(_directory, _f.Auth, "ClaimSession", new { playerId, connection = candidate }, request);
        Assert.Equal("Pending", ControlFixture.Code(_f.Last("ResolveMembershipResult").Payload));
        _f.Deliver(_directory, _f.Gateway, "ReserveMembership", new { playerId, membershipOperationId = Guid.NewGuid(), connection = candidate, intent = _create });
        Assert.Equal("StaleConnection", Result());
        Reserve(playerId, Guid.NewGuid());
        Assert.Equal(2, _f.Sent.Count(m => m.Type == "AllocateRoom"));
    }

    [Fact]
    public void ReadyWorkersRequireRegistrationAndExcludeDrainingOrDisconnectedBoots()
    {
        object request = new { nonce = "9" };
        _f.Deliver(_directory, _f.Gateway, "GatewayReadyQuery", request);
        var result = _f.Last("GatewayReadyResult").Payload;
        Assert.Equal("9", result.GetProperty("nonce").GetString());
        Assert.Equal(2, result.GetProperty("workers").GetArrayLength());
        var second = result.GetProperty("workers")[1];
        _directory.Disconnected(new ServerPeer(second.GetProperty("workerId").GetString()!, second.GetProperty("workerBootId").GetGuid(), ServerRole.Game));
        _f.Deliver(_directory, _f.Worker, "CapacityReport", new { activeThreads = "0", reservedThreads = "0", draining = true });
        _f.Deliver(_directory, _f.Gateway, "GatewayReadyQuery", request);
        Assert.Equal(0, _f.Last("GatewayReadyResult").Payload.GetProperty("workers").GetArrayLength());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LostClientBeforeAdmissionIsForwardedAfterCommitAndRetriedUntilConfirmed(bool gatewayLost)
    {
        Guid playerId = Guid.NewGuid(), membershipOperationId = Guid.NewGuid();
        var connection = Connection(playerId, "1");
        Reserve(playerId, membershipOperationId);
        var start = _f.Last("AllocateRoom");
        if (gatewayLost)
        { _directory.Disconnected(_f.Gateway); }
        else
        { _f.Deliver(_directory, _f.Gateway, "AbandonMembership", new { playerId, membershipOperationId, connection }); }
        var route = new RoomRoute(_f.Epoch, start.Payload.GetProperty("roomId").GetGuid(), start.Peer.ServiceId, start.Peer.BootId, Guid.NewGuid());
        _f.Deliver(_directory, start.Peer, "AllocationResult", new { allocationId = start.Id, code = "Ok", route }, start.Id);
        Assert.DoesNotContain(_f.Sent, m => m.Type == "AbandonSeat");
        _f.Deliver(_directory, start.Peer, "MembershipResult", new { playerId, membershipOperationId, route, code = "Ok", seat = 0 }, membershipOperationId);
        var lost = _f.Last("AbandonSeat");
        Retry();
        Assert.Equal(2, _f.Sent.Count(m => m.Type == "AbandonSeat" && m.Id == lost.Id));
        _f.Deliver(_directory, start.Peer, "SeatAbandoned", new { membershipOperationId, playerId, route, connection, code = "Ok" }, lost.Id);
        Retry();
        Assert.Equal(2, _f.Sent.Count(m => m.Type == "AbandonSeat"));

        var left = new { membershipOperationId, playerId, route };
        _f.Deliver(_directory, start.Peer, "MembershipLeft", left, membershipOperationId);
        Assert.Equal(membershipOperationId, _f.Last("MembershipLeftAck").Id);
        Guid next = Guid.NewGuid();
        Reserve(playerId, next);
        Assert.Equal(2, _f.Sent.Count(m => m.Type == "AllocateRoom"));
        _f.Deliver(_directory, start.Peer, "MembershipLeft", left, membershipOperationId);
        _f.Deliver(_directory, _f.Auth, "ResolveMembership", new { playerId });
        Assert.Equal("Pending", ControlFixture.Code(_f.Last("ResolveMembershipResult").Payload));
    }

    private string Result() => ControlFixture.Code(_f.Last("ReserveMembershipResult").Payload);
    private void Retry() { _f.Advance(5); _directory.Maintain(); }
}
