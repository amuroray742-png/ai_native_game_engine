using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using AiNative.Save.Storage;
using Xunit;

namespace AiNative.Save.Tests;

public sealed class QueueTests
{
    private static readonly SaveModule<int> Score = SaveModule<int>.Json("score", 1, SaveScope.Point, n => n >= 0);
    private static readonly SavePoint Point = new("run", "a");

    [Fact]
    public async Task LostReceiptBlocksWritesUntilVerified()
    {
        string dir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        try
        {
            bool lose = false;
            var store = new FileSaveStore(dir, stage =>
            {
                if (lose && stage == PublishStage.Published)
                {
                    throw new IOException();
                }
            });
            ProfileSession p = (await ProfileSession.CreateProfileAsync(store, new SaveRegistry(Score), "p")).Session!;
            lose = true;
            p.MarkChanged(Point, Score);
            SaveResult receipt = await p.CommitAsync(p.Begin(Point).Set(Score, 7));
            Assert.Equal(SaveStatus.OutcomeUnknown, receipt.Status);
            Assert.Equal(SaveStatus.OutcomeUnknown, await p.FlushAsync());
            Assert.Equal(SaveStatus.Busy, (await p.CommitAsync(p.Begin(Point).Set(Score, 9))).Status);
            Assert.True((await p.ResolveCommitAsync(receipt.CommitId)).Succeeded);
            Assert.Equal(7, p.Read(Point, Score));
            Assert.Equal(SaveStatus.Success, await p.CloseAsync());
            Assert.Empty(p.DirtyKeys);
            Assert.False(p.RequestAutoSave(p.Begin(Point)).Accepted);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task UnpublishedReceiptSurvivesAnotherSuccess()
    {
        var store = new MemorySaveStore();
        var session = (await ProfileSession.CreateProfileAsync(store, new SaveRegistry(Score), "p")).Session!;
        store.BeforePublish = _ => SaveStatus.OutcomeUnknown;
        var pending = await session.CommitAsync(session.Begin(Point).Set(Score, 1));
        Assert.Equal(SaveStatus.NotFound, (await session.ResolveCommitAsync(pending.CommitId)).Status);
        store.BeforePublish = null;
        var other = new SavePoint("run", "other");
        Assert.True((await session.CommitAsync(session.Begin(other).Set(Score, 2))).Succeeded);
        Assert.Equal(SaveStatus.NotFound, await session.FlushAsync());
        Assert.True(session.IsDirty(Point, Score));
        Assert.True((await session.CommitAsync(session.Begin(Point).Set(Score, 1))).Succeeded);
        Assert.Equal(SaveStatus.Success, await session.FlushAsync());
    }

    [Fact]
    public async Task AnUnrelatedSuccessCannotHideUnmarkedFailures()
    {
        var store = new MemorySaveStore();
        var session = (await ProfileSession.CreateProfileAsync(store, new SaveRegistry(Score), "p")).Session!;
        store.BeforePublish = _ => SaveStatus.InsufficientSpace;
        Assert.Equal(SaveStatus.InsufficientSpace, (await session.CommitAsync(session.Begin(Point).Set(Score, 7))).Status);
        store.BeforePublish = null;
        var other = new SavePoint("run", "other");
        Assert.True((await session.CommitAsync(session.Begin(other).Set(Score, 12))).Succeeded);
        Assert.Equal(SaveStatus.InsufficientSpace, await session.FlushAsync());
        Assert.Equal(SaveStatus.InsufficientSpace, await session.CloseAsync());
        Assert.True(session.IsDirty(Point, Score));
        Assert.True((await session.CommitAsync(session.Begin(Point).Set(Score, 8))).Succeeded);
        Assert.Equal(SaveStatus.Success, await session.CloseAsync());
    }

    [Fact]
    public async Task ExplicitDiscardLeavesOtherFailedTargetsVisible()
    {
        var store = new MemorySaveStore();
        var shared = SaveModule<int>.Json("best", 1, SaveScope.Shared, i => i >= 0);
        var session = (await ProfileSession.CreateProfileAsync(store, new SaveRegistry(Score, shared), "p")).Session!;
        store.BeforePublish = _ => SaveStatus.InsufficientSpace;
        var other = new SavePoint("run", "other");
        await session.CommitAsync(session.Begin(other).Set(Score, 9));
        await session.CommitAsync(session.Begin(Point).Set(Score, 7).Set(shared, 9).ContinueHere());
        await session.FlushAsync();
        Assert.True(session.DiscardFailed(Point));
        Assert.Equal(Score.Key(other), Assert.Single(session.DirtyKeys));
        Assert.True(session.DiscardFailed(other));
        Assert.Equal(SaveStatus.Success, await session.FlushAsync());
    }

    [Fact]
    public async Task CheckStoreBeforeInstallingAndKeepOldSessionIfInstallationFails()
    {
        var store = new MemorySaveStore();
        var registry = new SaveRegistry(Score);
        var first = (await ProfileSession.CreateProfileAsync(store, registry, "p")).Session!;
        await first.CommitAsync(first.Begin(Point).Set(Score, 7));
        var loaded = (await new MigrationPlan().PrepareLoadAsync(first, Point)).Candidate!;
        var other = (await ProfileSession.OpenProfileAsync(store, registry, "p")).Session!;
        await other.CommitAsync(other.Begin(Point).Set(Score, 8));
        Assert.False(await loaded.IsCurrentAsync());
        Assert.False(loaded.IsCurrent);
        Assert.Equal(SaveStatus.Conflict, await other.CloseAsync(
            beforeClose: () => throw new InvalidOperationException(), validateReplacement: () => first.IsCurrentAsync()));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            other.CloseAsync(beforeClose: () => throw new InvalidOperationException()));
        Assert.True((await other.CommitAsync(other.Begin(Point).Set(Score, 9))).Succeeded);
    }

    [Fact]
    public async Task CoalescesWaitingAutosOnlyAndRejectsOverflow()
    {
        var store = new MemorySaveStore();
        ProfileSession p = (await ProfileSession.CreateProfileAsync(store, new SaveRegistry(Score), "p")).Session!;
        using var release = new ManualResetEventSlim();
        var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        store.BeforePublish = _ =>
        {
            if (started.TrySetResult(true))
            {
                release.Wait(TimeSpan.FromSeconds(10));
                return SaveStatus.InsufficientSpace;
            }
            return SaveStatus.Success;
        };
        SaveChange Capture(int n) => p.Begin(Point).Set(Score, n);
        Task<SaveResult> manual = p.CommitAsync(Capture(1));
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        SaveRequest a = p.RequestAutoSave(Capture(2));
        SaveRequest b = p.RequestAutoSave(Capture(3));
        Assert.Equal(SaveStatus.Merged, (await a.Completion).Status);
        Assert.Equal(b.Id, (await a.Completion).CommitId);
        Assert.Equal(SaveStatus.Cancelled, (await p.CommitAsync(Capture(4), new CancellationToken(true))).Status);
        for (int i = 0; i < 15; i++)
        {
            Assert.True(p.RequestAutoSave(Capture(i).ContinueHere()).Accepted);
        }
        Assert.False(p.RequestAutoSave(Capture(4)).Accepted);
        release.Set();
        Assert.Equal(SaveStatus.InsufficientSpace, (await manual).Status);
        Assert.True((await b.Completion).Succeeded);
        Assert.Equal(SaveStatus.Conflict, await p.FlushAsync());
        Assert.Equal(3, p.Read(Point, Score));
        Assert.Equal(15, p.ConsecutiveFailures);
    }
}
