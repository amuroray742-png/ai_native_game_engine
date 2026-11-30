using System;
using System.Linq;
using System.Threading.Tasks;
using AiNative.GridGame.Server;
using AiNative.Server.Game;
using AiNative.Server.Protocol.Messages;
using Xunit;

namespace AiNative.Server.Tests.Game;

public sealed class GridRoomDirectoryTests
{
    private sealed class Clock : TimeProvider
    {
        public override long TimestampFrequency => 1;
        public long Now;
        public override long GetTimestamp() => Now;
        public Action? Fire;
        public bool FailOnDispose;
        public Action? OnTimerDispose;
        public override System.Threading.ITimer CreateTimer(System.Threading.TimerCallback callback, object? state,
            TimeSpan dueTime, TimeSpan period)
        {
            Fire = () => callback(state);
            return new Timer(this);
        }

        private sealed class Timer(Clock owner) : System.Threading.ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;
            public void Dispose()
            {
                owner.OnTimerDispose?.Invoke();
                if (owner.FailOnDispose)
                { throw new InvalidOperationException("Timer shutdown failure."); }
            }
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }

    private readonly Clock _clock = new();

    private GridRoomDirectory Directory(int threads = 1, int rooms = 2, int operations = 10000) =>
        new(Guid.NewGuid(), "worker", Guid.NewGuid(), "grid", "v1", "digest", threads,
            route => GridGameRoom.Create(route, GridRoomFixture.ScenarioConfiguration, 42, _clock),
            _clock, operations, rooms);

    private static Task<GridAllocationResult> Allocate(GridRoomDirectory directory, Guid allocation, Guid room) =>
        directory.AllocateAsync(allocation, room, "grid", "v1", "digest");

    [Fact]
    public async Task AllocationAndMembershipQueriesFenceLateRequestsEvenAfterExpiry()
    {
        await using var directory = Directory();
        Guid allocation = Guid.NewGuid(), room = Guid.NewGuid(), operation = Guid.NewGuid(), player = Guid.NewGuid();
        Assert.Equal("NotAllocated", (await directory.QueryAllocationAsync(allocation)).Code);
        Assert.Equal("NotAllocated", (await Allocate(directory, allocation, room)).Code);
        var active = await Allocate(directory, Guid.NewGuid(), room);
        var route = Assert.IsType<RoomRoute>(active.Route);
        Assert.Equal("NotAdmitted", (await directory.QueryMembershipAsync(operation, player, route)).Code);
        Assert.Equal("NotAdmitted", (await directory.AdmitAsync(operation, player, route)).Code);
        Assert.Equal("OperationConflict", (await directory.AdmitAsync(operation, Guid.NewGuid(), route)).Code);
        _clock.Now += 120;
        Assert.Equal("OperationExpired", (await Allocate(directory, allocation, room)).Code);
        Assert.Equal("OperationExpired", (await directory.AdmitAsync(operation, player, route)).Code);
        Assert.Equal(0, (await directory.AdmitAsync(Guid.NewGuid(), player, route)).Seat);
    }

    [Fact]
    public async Task ConcurrentAllocationReturnsOneStartedRoomAndConflictingBodiesCannotMutateIt()
    {
        await using var directory = Directory();
        Guid allocation = Guid.NewGuid(), room = Guid.NewGuid();
        var replies = await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => Allocate(directory, allocation, room)));
        var route = Assert.IsType<RoomRoute>(Assert.Single(replies.Distinct()).Route);
        Assert.Equal("Ok", (await directory.QueryAllocationAsync(allocation)).Code);
        Assert.Equal("OperationConflict", (await Allocate(directory, allocation, Guid.NewGuid())).Code);
        Guid refused = Guid.NewGuid(), refusedRoom = Guid.NewGuid();
        Assert.Equal("Busy", (await Allocate(directory, refused, refusedRoom)).Code);
        Assert.Equal("NotAllocated", (await directory.QueryAllocationAsync(refused)).Code);
        Assert.Equal("Busy", (await Allocate(directory, refused, refusedRoom)).Code);
        var stale = route with { RoomIncarnation = Guid.NewGuid() };
        Assert.Equal("StaleRoute", (await Assert.ThrowsAsync<RoomAdmissionException>(() => directory.ResolveAsync(stale))).Code);
        Guid operation = Guid.NewGuid(), player = Guid.NewGuid();
        var admitted = await directory.AdmitAsync(operation, player, route);
        Assert.Equal(0, admitted.Seat);
        Assert.Equal(admitted, await directory.QueryMembershipAsync(operation, player, route));
        Assert.Equal(admitted, await directory.AdmitAsync(operation, player, route));
        Assert.Equal("OperationConflict", (await directory.AdmitAsync(operation, Guid.NewGuid(), route)).Code);
        Assert.Equal("AlreadyInRoom", (await directory.AdmitAsync(Guid.NewGuid(), player, route)).Code);
    }

    [Fact]
    public async Task ClosingReleasesThreadRetainsMemberSummaryAndExpiresBodies()
    {
        await using var directory = Directory();
        Guid allocation = Guid.NewGuid(), membership = Guid.NewGuid();
        var player = GridRoomFixture.Player();
        var route = (await Allocate(directory, allocation, Guid.NewGuid())).Route!;
        await directory.AdmitAsync(membership, player.PlayerId, route);
        var room = await directory.ResolveAsync(route);
        await room.BindAsync(player.PlayerId, player.Connection);
        await room.LeaveAsync(player.PlayerId, player.Connection);
        var closed = await directory.ClosedRooms.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(route, closed.Route);
        Assert.Equal("PlayerLeft", closed.Summary.EndReason);
        Assert.True(room.Completion.IsCompletedSuccessfully);
        Assert.Equal(0, (await directory.GetRoomAsync(route, player.PlayerId)).Seat);
        Assert.Equal("NotRoomMember", (await Assert.ThrowsAsync<RoomAdmissionException>(() =>
            directory.GetRoomAsync(route, Guid.NewGuid()))).Code);
        Assert.Equal("RoomLost", (await directory.QueryMembershipAsync(membership, player.PlayerId, route)).Code);
        var second = (await Allocate(directory, Guid.NewGuid(), Guid.NewGuid())).Route!;
        await (await directory.ResolveAsync(second)).StopAsync();
        await directory.ClosedRooms.ReadAsync();
        Assert.Equal("Busy", (await Allocate(directory, Guid.NewGuid(), Guid.NewGuid())).Code);
        _clock.Now = 120;
        Assert.Equal("OperationExpired", (await directory.QueryAllocationAsync(allocation)).Code);
        Assert.Equal("OperationExpired", (await directory.QueryMembershipAsync(membership, player.PlayerId, route)).Code);
        Assert.Equal("Ok", (await Allocate(directory, Guid.NewGuid(), Guid.NewGuid())).Code);
    }
    [Fact]
    public async Task ExpiredRoomSummaryReleasesCapacityButNewAllocationCannotRecreateItsRoomId()
    {
        await using var directory = Directory(rooms: 1);
        Guid allocated = Guid.NewGuid(), roomId = Guid.NewGuid(), retry = Guid.NewGuid();
        var route = (await Allocate(directory, allocated, roomId)).Route!;
        await (await directory.ResolveAsync(route)).StopAsync();
        await directory.ClosedRooms.ReadAsync();
        _clock.Now = 120;
        Assert.Equal("RoomNotFound", (await Assert.ThrowsAsync<RoomAdmissionException>(() => directory.ResolveAsync(route))).Code);
        Assert.Equal("OperationExpired", (await directory.QueryAllocationAsync(allocated)).Code);
        Assert.Equal("Rejected", (await Allocate(directory, retry, roomId)).Code);
        Assert.Equal("Rejected", (await directory.QueryAllocationAsync(retry)).Code);
        _clock.Now = 240;
        Assert.Equal("Rejected", (await Allocate(directory, Guid.NewGuid(), roomId)).Code);
        Assert.Equal("Ok", (await Allocate(directory, Guid.NewGuid(), Guid.NewGuid())).Code);
    }

    [Fact]
    public async Task ThreadSlotStaysReservedWhileOwnerIsDisposing()
    {
        var disposing = new TaskCompletionSource<System.Threading.Thread>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var allowExit = new System.Threading.ManualResetEventSlim();
        _clock.OnTimerDispose = () =>
        {
            disposing.TrySetResult(System.Threading.Thread.CurrentThread);
            if (!allowExit.Wait(TimeSpan.FromSeconds(10)))
            { throw new TimeoutException("Timed out waiting for the test to release the room."); }
        };
        await using var directory = Directory();
        var route = (await Allocate(directory, Guid.NewGuid(), Guid.NewGuid())).Route!;
        var room = await directory.ResolveAsync(route);
        var stopped = room.StopAsync();
        try
        {
            var owner = await disposing.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(owner.IsAlive);
            Assert.False(stopped.IsCompleted);
            Assert.False(directory.ClosedRooms.TryPeek(out _));
            Assert.Equal("Busy", (await Allocate(directory, Guid.NewGuid(), Guid.NewGuid())).Code);
        }
        finally { allowExit.Set(); }
        await stopped.WaitAsync(TimeSpan.FromSeconds(5));
        var closed = await directory.ClosedRooms.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(route, closed.Route);
        Assert.False((await disposing.Task).IsAlive);
        Assert.Equal("Ok", (await Allocate(directory, Guid.NewGuid(), Guid.NewGuid())).Code);
    }

    [Fact]
    public async Task StartupFailureIsFinalForThisAllocationAndReleasesSlot()
    {
        int attempts = 0;
        await using var directory = new GridRoomDirectory(Guid.NewGuid(), "w", Guid.NewGuid(), "grid", "v1", "digest",
            1, route => GridGameRoom.Create(route, ++attempts == 1
                ? System.Text.Json.JsonSerializer.SerializeToElement(new { width = -1 })
                : GridRoomFixture.ScenarioConfiguration, 42, _clock), _clock);
        Guid id = Guid.NewGuid(), room = Guid.NewGuid();
        Assert.Equal("Rejected", (await Allocate(directory, id, room)).Code);
        Assert.Equal("Rejected", (await directory.QueryAllocationAsync(id)).Code);
        Assert.Equal("Rejected", (await Allocate(directory, id, room)).Code);
        Assert.Equal("Ok", (await Allocate(directory, Guid.NewGuid(), room)).Code);
        Assert.Equal(2, attempts);
    }

    [Fact]
    public async Task RetirementBudgetStopsNewOperationsWithoutRevivingExpiredIds()
    {
        await using var directory = Directory(operations: 2);
        Guid first = Guid.NewGuid();
        Assert.Equal("NotAllocated", (await directory.QueryAllocationAsync(first)).Code);
        _clock.Now = 120;
        Assert.Equal("NotAllocated", (await directory.QueryAllocationAsync(Guid.NewGuid())).Code);
        await directory.RetirementRequested.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(directory.IsDraining);
        Assert.Equal("Busy", (await Allocate(directory, Guid.NewGuid(), Guid.NewGuid())).Code);
        Assert.Equal("OperationExpired", (await Allocate(directory, first, Guid.NewGuid())).Code);
    }

    [Fact]
    public async Task ClosedMemberReadUsesFinalBindingAndOwnSequenceHistory()
    {
        await using var directory = Directory();
        var match = new GridRoomFixture();
        var route = (await Allocate(directory, Guid.NewGuid(), Guid.NewGuid())).Route!;
        var room = await directory.ResolveAsync(route);
        foreach (var player in new[] { match.A, match.B })
        { await directory.AdmitAsync(Guid.NewGuid(), player.PlayerId, route); }
        foreach (var player in new[] { match.A, match.B })
        {
            await directory.BindAsync(route, player.PlayerId, player.Connection);
            await room.SynchronizeAsync(player.PlayerId, player.Connection);
        }
        Assert.Equal("Ok", (await room.SubmitAsync(match.Request(match.A, 1, 0, GridRoomFixture.EndTurn, route: route))).Code);
        var replacement = match.A.Connection with { ConnectionGeneration = 2 };
        await directory.BindAsync(route, match.A.PlayerId, replacement);
        await room.SynchronizeAsync(match.A.PlayerId, replacement);
        await room.LeaveAsync(match.B.PlayerId, match.B.Connection);
        var closed = await directory.ClosedRooms.ReadAsync();
        Assert.Equal(new PlayerBinding(match.A.PlayerId, replacement), Assert.Single(closed.Bindings));
        Assert.Equal("StaleConnection", (await Assert.ThrowsAsync<RoomAdmissionException>(() =>
            directory.GetRoomAsync(route, match.A.PlayerId, match.A.Connection))).Code);
        var final = await directory.GetRoomAsync(route, match.A.PlayerId, replacement);
        Assert.Equal(1L, final.LastRequestSequence);
        Assert.Equal("Ok", final.LastCommandResult?.Code);
        Assert.Equal(0L, (await directory.GetRoomAsync(route, match.B.PlayerId, match.B.Connection)).LastRequestSequence);
    }
    [Fact]
    public async Task SlowSecondAdmissionDoesNotBlockOtherRoomsOrLoseConcurrentQuery()
    {
        var slowRoom = Guid.NewGuid();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new System.Threading.ManualResetEventSlim(false);
        await using var directory = new GridRoomDirectory(Guid.NewGuid(), "worker", Guid.NewGuid(),
            "grid", "v1", "digest", 2, route => new GridGameRoom(route, GridRoomFixture.ScenarioConfiguration, config =>
            {
                if (route.RoomId == slowRoom)
                {
                    entered.TrySetResult();
                    release.Wait(TimeSpan.FromSeconds(10));
                }
                return GridRoomFixture.CreateHost(config);
            }, _clock), _clock);
        var first = (await Allocate(directory, Guid.NewGuid(), slowRoom)).Route!;
        var other = (await Allocate(directory, Guid.NewGuid(), Guid.NewGuid())).Route!;
        Guid operation = Guid.NewGuid(), player = Guid.NewGuid();
        await directory.AdmitAsync(Guid.NewGuid(), Guid.NewGuid(), first);
        Task<GridMembershipResult> admit = directory.AdmitAsync(operation, player, first);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var query = directory.QueryMembershipAsync(operation, player, first);
            Assert.Equal("Ok", (await directory.AdmitAsync(Guid.NewGuid(), Guid.NewGuid(), other)
                .WaitAsync(TimeSpan.FromSeconds(2))).Code);
            release.Set();
            Assert.Equal(await admit, await query);
        }
        finally { release.Set(); }
    }

    [Fact]
    public async Task PassiveTimeoutPublishesClosureAndCompletesChannelOnShutdown()
    {
        await using var directory = Directory();
        var route = (await Allocate(directory, Guid.NewGuid(), Guid.NewGuid())).Route!;
        _clock.Now = 300;
        _clock.Fire!();
        var closed = await directory.ClosedRooms.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(route, closed.Route);
        Assert.Equal("WaitingTimeout", closed.Summary.EndReason);
        await directory.StopAsync();
        await directory.ClosedRooms.Completion.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task CleanupFailureStillPublishesFinalRoomSummary()
    {
        await using var directory = Directory();
        var route = (await Allocate(directory, Guid.NewGuid(), Guid.NewGuid())).Route!;
        var room = await directory.ResolveAsync(route);
        _clock.FailOnDispose = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => room.StopAsync());
        var closed = await directory.ClosedRooms.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(route, closed.Route);
        Assert.Equal("SimulationFaulted", closed.Summary.EndReason);
    }
    [Fact]
    public async Task LeaveReplayRequiresRecordedLeavePlayerAndExactConnectionUntilOriginalDeadline()
    {
        await using var directory = Directory();
        var route = (await Allocate(directory, Guid.NewGuid(), Guid.NewGuid())).Route!;
        var match = new GridRoomFixture();
        foreach (var p in new[] { match.A, match.B })
        {
            await directory.AdmitAsync(Guid.NewGuid(), p.PlayerId, route);
            await directory.BindAsync(route, p.PlayerId, p.Connection);
        }
        var result = await directory.LeaveAsync(route, match.A.PlayerId, match.A.Connection);
        await directory.ClosedRooms.ReadAsync();
        _clock.Now = 119;
        Assert.Equal(result.Revision, (await directory.LeaveAsync(route, match.A.PlayerId, match.A.Connection)).Revision);
        Assert.Equal("StaleConnection", (await Assert.ThrowsAsync<RoomAdmissionException>(() =>
            directory.LeaveAsync(route, match.A.PlayerId, match.B.Connection))).Code);
        Assert.Equal("RoomLost", (await Assert.ThrowsAsync<RoomAdmissionException>(() =>
            directory.LeaveAsync(route, match.B.PlayerId, match.B.Connection))).Code);
        Assert.Equal("NotRoomMember", (await Assert.ThrowsAsync<RoomAdmissionException>(() =>
            directory.LeaveAsync(route, Guid.NewGuid(), match.A.Connection))).Code);
        _clock.Now = 120;
        Assert.Equal("RoomNotFound", (await Assert.ThrowsAsync<RoomAdmissionException>(() =>
            directory.LeaveAsync(route, match.A.PlayerId, match.A.Connection))).Code);
    }
    [Fact]
    public async Task FinishedLeaveCanReplayLiveAndItsExpiryDoesNotRestartAtClose()
    {
        await using var directory = Directory();
        var route = (await Allocate(directory, Guid.NewGuid(), Guid.NewGuid())).Route!;
        var room = await directory.ResolveAsync(route);
        var match = new GridRoomFixture();
        foreach (var player in new[] { match.A, match.B })
        { await directory.AdmitAsync(Guid.NewGuid(), player.PlayerId, route); }
        foreach (var player in new[] { match.A, match.B })
        {
            await directory.BindAsync(route, player.PlayerId, player.Connection);
            await room.SynchronizeAsync(player.PlayerId, player.Connection);
        }
        await room.SubmitAsync(match.Request(match.A, 1, 0, GridRoomFixture.MoveRight, route: route));
        await room.SubmitAsync(match.Request(match.A, 2, 1, GridRoomFixture.Attack, route: route));
        var first = await directory.LeaveAsync(route, match.A.PlayerId, match.A.Connection);
        Assert.Equal("Finished", first.Status);
        _clock.Now = 100;
        Assert.Equal(first, await directory.LeaveAsync(route, match.A.PlayerId, match.A.Connection));
        await directory.LeaveAsync(route, match.B.PlayerId, match.B.Connection);
        await directory.ClosedRooms.ReadAsync();
        _clock.Now = 119;
        Assert.Equal(first, await directory.LeaveAsync(route, match.A.PlayerId, match.A.Connection));
        _clock.Now = 120;
        Assert.Equal("RoomLost", (await Assert.ThrowsAsync<RoomAdmissionException>(() =>
            directory.LeaveAsync(route, match.A.PlayerId, match.A.Connection))).Code);
        Assert.Equal("Closed", (await directory.LeaveAsync(route, match.B.PlayerId, match.B.Connection)).Status);
    }
    [Fact]
    public async Task StartingRoomReservesCapacityWithoutBlockingLiveRoomAndShutdownJoinsIt()
    {
        var slow = Guid.NewGuid();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new System.Threading.ManualResetEventSlim(false);
        int created = 0;
        await using var directory = new GridRoomDirectory(Guid.NewGuid(), "worker", Guid.NewGuid(),
            "grid", "v1", "digest", 2, route =>
            {
                System.Threading.Interlocked.Increment(ref created);
                if (route.RoomId == slow)
                {
                    started.TrySetResult();
                    release.Wait(TimeSpan.FromSeconds(10));
                }
                return GridGameRoom.Create(route, GridRoomFixture.ScenarioConfiguration, 42, _clock);
            }, _clock);
        var existing = (await Allocate(directory, Guid.NewGuid(), Guid.NewGuid())).Route!;
        Guid id = Guid.NewGuid();
        var allocation = Task.Run(() => Allocate(directory, id, slow));
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var replay = Allocate(directory, id, slow);
            var query = directory.QueryAllocationAsync(id);
            Assert.Equal("Ok", (await directory.AdmitAsync(Guid.NewGuid(), Guid.NewGuid(), existing)
                .WaitAsync(TimeSpan.FromSeconds(2))).Code);
            Assert.Equal("Busy", (await Allocate(directory, Guid.NewGuid(), Guid.NewGuid())).Code);
            var stopping = directory.StopAsync();
            Assert.False(stopping.IsCompleted);
            release.Set();
            Assert.Equal(await allocation, await query);
            Assert.Equal(await allocation, await replay);
            await stopping.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(2, created);
            Assert.Equal(2, directory.ClosedRooms.Count);
        }
        finally { release.Set(); }
    }
}
