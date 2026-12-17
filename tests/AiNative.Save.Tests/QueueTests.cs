using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using AiNative.Save.Storage;
using GameClient;
using Xunit;

namespace AiNative.Save.Tests;

public sealed class QueueTests
{
    private static readonly SaveModule<int> Score = SaveModule<int>.Json("score", 1, SaveScope.Point, n => n >= 0);
    private static readonly SavePoint Point = new("run", "a");

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ConfirmingSevenCannotAcknowledgeEight(bool resolveFirst, bool mark)
    {
        string dir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        using var release = new ManualResetEventSlim();
        var published = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            bool lose = false;
            var store = new FileSaveStore(dir, stage =>
            {
                if (lose && stage == PublishStage.Published)
                {
                    published.SetResult(true);
                    release.Wait(TimeSpan.FromSeconds(10));
                    throw new IOException();
                }
            });
            var registry = ScoreProgress.Registry;
            var session = (await ProfileSession.CreateProfileAsync(store, registry, "p")).Session!;
            lose = true;
            SaveRequest Submit(int score)
            {
                if (mark)
                { session.MarkChanged(Point, ScoreProgress.Score); }
                return session.RequestAutoSave(ScoreProgress.Capture(session, Point, score));
            }
            var seven = Submit(7);
            await published.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var eight = Submit(8);
            Assert.True(eight.Accepted);
            // Queue resolution behind the first writer, or wait for the second request to fail first.
            var resolve = resolveFirst ? session.ResolveCommitAsync(seven.Id) : null;
            release.Set();
            Assert.Equal(SaveStatus.OutcomeUnknown, (await seven.Completion).Status);
            var failure = (await eight.Completion).Status;
            Assert.Equal(resolveFirst ? SaveStatus.Conflict : SaveStatus.Busy, failure);
            Assert.True((await (resolve ?? session.ResolveCommitAsync(seven.Id))).Succeeded);
            Assert.Equal(7, session.Read(Point, ScoreProgress.Score));
            Assert.Equal(failure, await session.FlushAsync());
            Assert.Equal(failure, session.LastStatus);
            Assert.Equal(1, session.ConsecutiveFailures);
            Assert.True(session.IsDirty(Point, ScoreProgress.Score));
            Assert.Contains("@continue", session.DirtyKeys);
            Assert.Equal(failure, await session.CloseAsync());
            lose = false;
            if (mark)
            {
                Assert.True(session.DiscardFailed(Point));
            }
            else
            {
                Assert.True((await Submit(8).Completion).Succeeded);
            }
            Assert.Equal(SaveStatus.Success, await session.CloseAsync());
            var reopened = (await ProfileSession.OpenProfileAsync(store, registry, "p")).Session!;
            Assert.Equal(mark ? 7 : 8, reopened.Read(Point, ScoreProgress.Score));
        }
        finally
        {
            release.Set();
            Directory.Delete(dir, true);
        }
    }

    [Theory]
    [InlineData(SaveStatus.Success)]
    [InlineData(SaveStatus.InsufficientSpace)]
    [InlineData(SaveStatus.OutcomeUnknown)]
    public async Task ProtectiveSaveAndSelectingAnotherPointSettleTheOriginalFailure(SaveStatus position)
    {
        var store = new MemorySaveStore();
        var session = (await ProfileSession.CreateProfileAsync(store, ScoreProgress.Registry, "p")).Session!;
        var other = new SavePoint("run", "b");
        Assert.True((await session.CommitAsync(ScoreProgress.Capture(session, other, 12))).Succeeded);
        store.BeforePublish = _ => SaveStatus.InsufficientSpace;
        Assert.Equal(SaveStatus.InsufficientSpace, (await session.CommitAsync(ScoreProgress.Capture(session, Point, 8))).Status);
        store.BeforePublish = null;
        Assert.True((await session.CommitAsync(ScoreProgress.Capture(session, Point, 8, updateContinue: false))).Succeeded);
        Assert.Equal("@continue", Assert.Single(session.DirtyKeys));
        var load = (await ScoreProgress.Migration.PrepareLoadAsync(session, other)).Candidate!;
        store.BeforePublish = _ => position;
        var receipt = await session.CommitAsync(load.Accept().ContinueHere());
        Assert.Equal(position, receipt.Status);
        Assert.Equal(position, await session.FlushAsync());
        if (position == SaveStatus.OutcomeUnknown)
        {
            Assert.Equal(position, await session.SkipPositionAsync(other));
            Assert.Equal(SaveStatus.NotFound, (await session.ResolveCommitAsync(receipt.CommitId)).Status);
            store.BeforePublish = null;
            Assert.True((await session.CommitAsync(load.Accept().ContinueHere())).Succeeded);
        }
        if (position == SaveStatus.InsufficientSpace)
        {
            Assert.Equal(SaveStatus.Success, await session.SkipPositionAsync(other));
        }
        Assert.Equal(SaveStatus.Success, await session.CloseAsync());
        var reopened = (await ProfileSession.OpenProfileAsync(store, ScoreProgress.Registry, "p")).Session!;
        Assert.Equal(8, reopened.Read(Point, ScoreProgress.Score));
        Assert.Equal(12, reopened.Read(other, ScoreProgress.Score));
        Assert.Equal(other.Prefix, reopened.ContinuePoint!.Prefix);
    }

    [Fact]
    public async Task SkipAfterExternalChangeBeforeTheNewPositionWasQueued()
    {
        var store = new MemorySaveStore();
        var registry = ScoreProgress.Registry;
        var owner = (await ProfileSession.CreateProfileAsync(store, registry, "p")).Session!;
        var other = new SavePoint("run", "b");
        await owner.CommitAsync(ScoreProgress.Capture(owner, other, 12));
        store.BeforePublish = _ => SaveStatus.InsufficientSpace;
        await owner.CommitAsync(ScoreProgress.Capture(owner, Point, 8));
        store.BeforePublish = null;
        await owner.CommitAsync(ScoreProgress.Capture(owner, Point, 8, updateContinue: false));
        var selected = (await ScoreProgress.Migration.PrepareLoadAsync(owner, other)).Candidate!;
        var external = (await ProfileSession.OpenProfileAsync(store, registry, "p")).Session!;
        await external.CommitAsync(ScoreProgress.Capture(external, Point, 13));
        Assert.False(await selected.IsCurrentAsync());
        Assert.Equal(SaveStatus.InsufficientSpace, await owner.FlushAsync());
        Assert.Equal(SaveStatus.Success, await owner.SkipPositionAsync(other));
        Assert.Equal(13, owner.Read(Point, ScoreProgress.Score));
        Assert.Equal(Point.Prefix, owner.ContinuePoint!.Prefix);
        Assert.Equal(SaveStatus.Success, await owner.CloseAsync());
    }

    [Theory]
    [InlineData("changed", SaveStatus.Busy)]
    [InlineData("original", SaveStatus.Success)]
    public async Task ExplicitSkipCannotDiscardAnEditedSummary(string text, SaveStatus expected)
    {
        var store = new MemorySaveStore();
        var session = (await ProfileSession.CreateProfileAsync(store, new SaveRegistry(Score), "p")).Session!;
        await session.CommitAsync(session.Begin(Point).Set(Score, 7).Describe("original"));
        store.BeforePublish = _ => SaveStatus.InsufficientSpace;
        await session.CommitAsync(session.Begin(Point).Describe(text).ContinueHere());
        Assert.Equal(SaveStatus.InsufficientSpace, await session.FlushAsync());
        Assert.Equal(expected, await session.SkipPositionAsync(Point));
        if (expected == SaveStatus.Busy)
        {
            Assert.Contains(Point.Prefix + "@summary", session.DirtyKeys);
            store.BeforePublish = null;
            Assert.True((await session.CommitAsync(session.Begin(Point).ContinueHere())).Succeeded);
            Assert.Equal(SaveStatus.InsufficientSpace, await session.FlushAsync());
            Assert.True((await session.CommitAsync(session.Begin(Point).Describe(text))).Succeeded);
        }
        Assert.Equal(SaveStatus.Success, await session.CloseAsync());
        Assert.Equal(text, Assert.Single(session.ListPoints()).Text);
    }

    [Fact]
    public async Task MigrationAtAnotherPointDoesNotCompleteTheFailedTransaction()
    {
        var store = new MemorySaveStore();
        var other = new SavePoint("run", "b");
        var old = new SaveRegistry(ScoreProgress.Legacy, ScoreProgress.Best);
        var first = (await ProfileSession.CreateProfileAsync(store, old, "p")).Session!;
        foreach (var point in new[] { Point, other })
        {
            Assert.True((await first.CommitAsync(first.Begin(point).Set(ScoreProgress.Legacy, 7).Set(ScoreProgress.Best, 9))).Succeeded);
        }
        var session = (await ProfileSession.OpenProfileAsync(store, ScoreProgress.Registry, "p")).Session!;
        var plan = ScoreProgress.Migration;
        Assert.True((await session.CommitAsync((await plan.PrepareProfileAsync(session)).Candidate!.Accept())).Succeeded);
        async Task<SaveStatus> Migrate(SavePoint point) =>
            (await session.CommitAsync((await plan.PrepareLoadAsync(session, point)).Candidate!.Accept().ContinueHere())).Status;
        store.BeforePublish = _ => SaveStatus.InsufficientSpace;
        Assert.Equal(SaveStatus.InsufficientSpace, await Migrate(Point));
        await session.FlushAsync();
        Assert.Equal(SaveStatus.Busy, await session.SkipPositionAsync(Point));
        store.BeforePublish = null;
        Assert.Equal(SaveStatus.Success, await Migrate(other));
        Assert.True(session.Image.Blocks.ContainsKey(ScoreProgress.Legacy.Key(Point)));
        Assert.Equal(SaveStatus.InsufficientSpace, await session.CloseAsync());
        Assert.Contains(Point.Prefix + "@migration", session.DirtyKeys);
        Assert.Equal(SaveStatus.Success, await Migrate(Point));
        Assert.Equal(SaveStatus.Success, await session.CloseAsync());
    }

    [Fact]
    public async Task PartialWritesAndPurgeDoNotAcknowledgeAnEntireTransaction()
    {
        var store = new MemorySaveStore();
        var p = (await ProfileSession.CreateProfileAsync(store, ScoreProgress.Registry, "p")).Session!;
        store.BeforePublish = _ => SaveStatus.InsufficientSpace;
        p.MarkChanged(Point, ScoreProgress.Score);
        await p.CommitAsync(ScoreProgress.Capture(p, Point, 7));
        store.BeforePublish = null;
        Assert.True((await p.CommitAsync(p.Begin(Point).Set(ScoreProgress.Best, 7))).Succeeded);
        Assert.True((await p.CommitAsync(p.Begin(Point).Set(ScoreProgress.Score, 7).ContinueHere())).Succeeded);
        Assert.Equal(SaveStatus.InsufficientSpace, await p.FlushAsync());
        p.MarkChanged(Point, ScoreProgress.Score);
        Assert.True(p.DiscardFailed(Point));
        Assert.Equal(SaveStatus.Busy, await p.FlushAsync());
        Assert.True((await p.CommitAsync(ScoreProgress.Capture(p, Point, 8))).Succeeded);
        store.BeforePublish = _ => SaveStatus.InsufficientSpace;
        var now = DateTimeOffset.UtcNow;
        await p.CommitAsync(p.Begin(Point).Recycle(now));
        store.BeforePublish = null;
        Assert.True((await p.CommitAsync(p.Begin(Point).PurgeExpired(now))).Succeeded);
        Assert.Equal(SaveStatus.InsufficientSpace, await p.CloseAsync());
        Assert.True((await p.CommitAsync(p.Begin(Point).Recycle(now))).Succeeded);
        Assert.Equal(SaveStatus.Success, await p.CloseAsync());
    }

    [Fact]
    public async Task DiscardingAPointDoesNotDiscardProfileChangesAndNormalDoesNotConfirmStrong()
    {
        var store = new MemorySaveStore();
        var p = (await ProfileSession.CreateProfileAsync(store, new SaveRegistry(Score), "p")).Session!;
        var point = new SavePoint("profile", "name");
        store.BeforePublish = _ => SaveStatus.InsufficientSpace;
        await p.RenameAsync("new");
        await p.CommitAsync(p.Begin(point).Set(Score, 2));
        await p.FlushAsync();
        Assert.True(p.DiscardFailed(point));
        Assert.Equal("@display", Assert.Single(p.DirtyKeys));
        store.BeforePublish = null;
        Assert.True((await p.RenameAsync("new")).Succeeded);
        await p.CommitAsync(p.Begin(point).Set(Score, 2), durability: Durability.Strong);
        Assert.True((await p.CommitAsync(p.Begin(point).Set(Score, 3))).Succeeded);
        Assert.Equal(SaveStatus.UnsupportedDurability, await p.CloseAsync());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExplicitSkipAdoptsLatestBaselineWithoutReplayingTheLoadedPoint(bool samePoint)
    {
        var store = new MemorySaveStore();
        var registry = new SaveRegistry(Score);
        var owner = (await ProfileSession.CreateProfileAsync(store, registry, "p")).Session!;
        await owner.CommitAsync(owner.Begin(Point).Set(Score, 7));
        var loaded = (await new MigrationPlan().PrepareLoadAsync(owner, Point)).Candidate!;
        var other = (await ProfileSession.OpenProfileAsync(store, registry, "p")).Session!;
        var target = samePoint ? Point : new SavePoint("run", "b");
        await other.CommitAsync(other.Begin(target).Set(Score, 12).ContinueHere());
        Assert.Equal(SaveStatus.Conflict, (await owner.CommitAsync(loaded.Accept().ContinueHere())).Status);
        await owner.FlushAsync();
        Assert.Equal(SaveStatus.Success, await owner.SkipPositionAsync(Point));
        Assert.Equal(other.Image.CommitId, owner.Image.CommitId);
        Assert.Equal(12, owner.Read(target, Score));
        Assert.True((await owner.CommitAsync(owner.Begin(new SavePoint("run", "c")).Set(Score, 8))).Succeeded);
        Assert.Equal(target.Prefix, owner.ContinuePoint!.Prefix);
        store.BeforePublish = _ => SaveStatus.InsufficientSpace;
        await owner.CommitAsync(owner.Begin(Point).Set(Score, 13).ContinueHere());
        await owner.FlushAsync();
        Assert.Equal(SaveStatus.Busy, await owner.SkipPositionAsync(Point));
        Assert.Equal(SaveStatus.InsufficientSpace, await owner.FlushAsync());
    }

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
