using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AiNative.Server.Game;
using AiNative.Server.Protocol.Messages;
using AiNative.Server.Protocol.Serialization;
using AiNative.Server.Tests.Integration;
using AiNative.Server.Tests.Protocol;
using Xunit;

namespace AiNative.Server.Tests.Game;

public sealed class WorkerRecoveryTests
{
    private sealed class RecoveryClock : TimeProvider, ITimer
    {
        private Action _fire = null!;
        internal TimeSpan Now { get; set; }
        internal TimeSpan Due { get; private set; } = Timeout.InfiniteTimeSpan;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Now.Ticks;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            _fire = () => callback(state);
            Change(dueTime, period);
            return this;
        }

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            Assert.Equal(Timeout.InfiniteTimeSpan, period);
            Due = dueTime;
            return true;
        }

        internal void Fire()
        {
            Assert.NotEqual(Timeout.InfiniteTimeSpan, Due);
            Due = Timeout.InfiniteTimeSpan;
            _fire();
        }

        public void Dispose() => Due = Timeout.InfiniteTimeSpan;
        public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
    }

    [Fact]
    public async Task EarlyTimerWakeStillExpiresAtOriginalRecoveryDeadline()
    {
        var f = new ControlFixture();
        var clock = new RecoveryClock();
        int expirations = 0;
        var session = new GameWorkerSession(new Worker(), f.Lobby, f.Send,
            f.Deployment.Services.Single(s => s.ServiceId == f.Worker.ServiceId), () => expirations++, f.Worker, f.Epoch, 4096, clock);
        try
        {
            await session.SuspendAsync();
            Assert.Equal(TimeSpan.FromSeconds(15), clock.Due);
            clock.Now = TimeSpan.FromSeconds(15) - TimeSpan.FromTicks(1);
            clock.Fire();
            Assert.Equal(0, expirations);
            Assert.Equal(TimeSpan.FromMilliseconds(1), clock.Due);
            clock.Now = TimeSpan.FromSeconds(15);
            clock.Fire();
            Assert.Equal(1, expirations);
            Assert.Equal(Timeout.InfiniteTimeSpan, clock.Due);
        }
        finally { await session.StopAsync(CancellationToken.None); }
    }

    private sealed class Worker : IGameWorkerService
    {
        internal readonly List<bool> Changes = new();
        internal Task ResumePropagation = Task.CompletedTask;
        public Task RetirementRequested => Task.Delay(Timeout.Infinite);
        public Task SetControlAvailableAsync(bool available) { Changes.Add(available); return available ? ResumePropagation : Task.CompletedTask; }
        public Task<WorkerInventory> InventoryAsync() => Task.FromResult(new WorkerInventory(Array.Empty<WorkerRoomEntry>(), false));
        public Task HandleAsync(ServerMessage message, CancellationToken token) => throw new NotSupportedException();
        public Task PeerDisconnectedAsync(ServerPeer peer, CancellationToken token) => Task.CompletedTask;
        public Task DrainRoomsAsync(CancellationToken token) => Task.CompletedTask;
        public Task StopAsync(CancellationToken token) => Task.CompletedTask;
    }

    [Fact]
    public async Task SecondDisconnectStartsDeadlineWhilePreviousResumeIsStillPublishing()
    {
        var f = new ControlFixture();
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var game = new Worker { ResumePropagation = blocked.Task };
        var session = new GameWorkerSession(game, f.Lobby, f.Send,
            f.Deployment.Services.Single(s => s.ServiceId == f.Worker.ServiceId), () => { }, f.Worker, f.Epoch, 4096, f);
        bool ready = false;
        try
        {
            await session.SuspendAsync();
            await session.OfferInventoryAsync();
            Guid id = f.Last("ReconcileWorker").Id;
            Task Answer(string type)
            {
                var json = System.Text.Json.JsonSerializer.SerializeToElement(new { code = "Ok" });
                var bytes = ServerCodec.Encode(TestWire.Body(type, json), id, f.Lobby, f.Worker, f.Epoch, f.Epoch);
                Assert.True(ServerCodec.TryDecode(bytes, new(f.Worker, f.Lobby, f.Epoch), out var msg, out _));
                return session.DeliverAsync(msg!, () => ready = true, CancellationToken.None);
            }
            await Answer("ReconcileWorkerResult");
            Task publishing = Answer("WorkerResumeResult");
            Assert.False(publishing.IsCompleted);
            Task secondPause = session.SuspendAsync();
            f.Advance(15);
            await Assert.ThrowsAsync<IOException>(session.OfferInventoryAsync);
            blocked.SetResult();
            await Task.WhenAll(publishing, secondPause);
            Assert.False(ready);
            Assert.Equal(new[] { false, true, false }, game.Changes);
        }
        finally { blocked.TrySetResult(); await session.StopAsync(CancellationToken.None); }
    }

    [Theory]
    [InlineData(14, true)]
    [InlineData(15, false)]
    public async Task DroppedFinalAckPreservesFirstDeadlineAcrossReconnect(int seconds, bool canResume)
    {
        var f = new ControlFixture();
        var game = new Worker();
        var session = new GameWorkerSession(game, f.Lobby, f.Send,
            f.Deployment.Services.Single(s => s.ServiceId == f.Worker.ServiceId), () => { }, f.Worker, f.Epoch, 4096, f);
        try
        {
            await session.SuspendAsync();
            await session.OfferInventoryAsync();
            Guid previous = f.Last("ReconcileWorker").Id;
            await Answer("ReconcileWorkerResult", previous);
            Assert.Equal(previous, f.Last("WorkerResumed").Id);
            await session.SuspendAsync();
            await session.OfferInventoryAsync();
            Guid current = f.Last("ReconcileWorker").Id;
            Assert.NotEqual(previous, current);
            await Assert.ThrowsAsync<IOException>(() => Answer("WorkerResumeResult", previous));
            await Assert.ThrowsAsync<IOException>(() => Answer("WorkerResumeResult", current));
            await Answer("ReconcileWorkerResult", current);
            Assert.Equal(new[] { false }, game.Changes);
            f.Advance(seconds);
            if (canResume)
            { await Answer("WorkerResumeResult", current); }
            else
            { await Assert.ThrowsAsync<IOException>(() => Answer("WorkerResumeResult", current)); }
            Assert.Equal(canResume ? new[] { false, true } : new[] { false }, game.Changes);
        }
        finally { await session.StopAsync(CancellationToken.None); }

        Task Answer(string type, Guid operation)
        {
            var json = System.Text.Json.JsonSerializer.SerializeToElement(new { code = "Ok" });
            byte[] bytes = ServerCodec.Encode(TestWire.Body(type, json), operation, f.Lobby, f.Worker, f.Epoch, f.Epoch);
            Assert.True(ServerCodec.TryDecode(bytes, new(f.Worker, f.Lobby, f.Epoch), out var message, out _));
            return session.DeliverAsync(message!, () => { }, CancellationToken.None);
        }
    }
}
