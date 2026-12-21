using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using AiNative.Save.Storage;
using Xunit;

namespace AiNative.Save.Tests;

public sealed partial class StorageTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReplacingAHeadWithAnOpenReaderPreservesOneReceipt(bool persistent)
    {
        int attempts = 0;
        bool hold = false;
        FileStream? reader = null;
        Thread? release = null;
        var store = new FileSaveStore(_root, stage =>
        {
            if (!hold || stage != PublishStage.BeforePublish)
            { return; }
            attempts++;
            reader = File.Open(Path.Combine(_root, "profile-p", "head-1"), FileMode.Open, FileAccess.Read, FileShare.Read);
            if (!persistent)
            {
                release = new Thread(() => { Thread.Sleep(25); reader.Dispose(); });
                release.Start();
            }
        });
        var session = (await ProfileSession.CreateProfileAsync(store, Registry, "p")).Session!;
        Assert.True((await session.CommitAsync(session.Begin(Point).Set(Score, 7))).Succeeded);
        Guid baseline = session.Image.CommitId;
        hold = true;
        SaveResult result;
        try
        { result = await session.CommitAsync(session.Begin(Point).Set(Score, 8)); }
        finally
        {
            release?.Join();
            reader?.Dispose();
        }
        Assert.Equal(1, attempts);
        if (OperatingSystem.IsWindows() && persistent)
        {
            Assert.Equal(SaveStatus.OutcomeUnknown, result.Status);
            Assert.Equal(SaveStatus.NotFound, (await session.ResolveCommitAsync(result.CommitId)).Status);
            Assert.Equal(baseline, store.Read("p").CommitId);
        }
        else
        {
            Assert.Equal(SaveStatus.Success, result.Status);
            Assert.Equal(result.CommitId, store.Read("p").CommitId);
            Assert.Equal(3, session.Image.Revision);
        }
        Assert.Null(store.PendingCommit("p"));
    }

    [Fact]
    public async Task VerifiedNonPublicationRetainsDirtyProgressAndAllowsRetryOrExplicitDiscard()
    {
        var store = new MemorySaveStore();
        var session = (await ProfileSession.CreateProfileAsync(store, Registry, "p")).Session!;
        var other = (await ProfileSession.OpenProfileAsync(store, Registry, "p")).Session!;
        session.MarkChanged(Point, Score);
        store.BeforePublish = _ => SaveStatus.OutcomeUnknown;
        SaveResult failed = await session.CommitAsync(session.Begin(Point).Set(Score, 7));
        Assert.Equal(SaveStatus.OutcomeUnknown, failed.Status);
        store.BeforePublish = null;
        Assert.Equal(SaveStatus.Busy, (await other.CommitAsync(other.Begin(Point).Set(Score, 9))).Status);
        Assert.Equal(SaveStatus.NotFound, (await session.ResolveCommitAsync(failed.CommitId)).Status);
        var stale = new ProfileImage("p", failed.CommitId, session.Image.CommitId, session.Image.Revision + 1, session.Image.Blocks);
        Assert.Equal(SaveStatus.Conflict, store.Publish(stale, Durability.Normal, default).Status);
        Assert.Equal(SaveStatus.NotFound, store.ResolveCommit("p", failed.CommitId).Status);
        Assert.True(session.IsDirty(Point, Score));
        Assert.Null(session.UnresolvedCommit);
        Assert.Equal(SaveStatus.NotFound, await session.FlushAsync());
        Assert.True((await session.CommitAsync(session.Begin(Point).Set(Score, 7))).Succeeded);
        Assert.False(session.IsDirty(Point, Score));
        store.BeforePublish = _ => SaveStatus.OutcomeUnknown;
        SaveResult second = await session.CommitAsync(session.Begin(Point).Set(Score, 8));
        Assert.Equal(SaveStatus.NotFound, (await session.ResolveCommitAsync(second.CommitId)).Status);
        Assert.NotEqual(SaveStatus.OutcomeUnknown, await session.CloseAsync(discardUnsaved: true));
        Assert.Equal(SaveStatus.Closed, (await session.CommitAsync(session.Begin(Point).Set(Score, 9))).Status);
    }

    [Fact]
    public async Task PendingPublicationBlocksOtherProcessesUntilVerifiedAndPreservesProofAfterCollection()
    {
        bool lose = false;
        var store = new FileSaveStore(_root, stage =>
        {
            if (lose && stage == PublishStage.Published)
            {
                throw new IOException("Lost receipt");
            }
        });
        ProfileSession original = await WriteScores(store, 7);
        lose = true;
        SaveResult receipt = await original.CommitAsync(original.Begin(Point).Set(Score, 8));
        Assert.Equal(SaveStatus.OutcomeUnknown, receipt.Status);
        Assert.Equal(receipt.CommitId, store.PendingCommit("p"));
        var start = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false,
            ArgumentList = { typeof(StorageTests).Assembly.Location, _root, "check-receipt" }
        };
        using Process child = Process.Start(start)!;
        await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(0, child.ExitCode);
        Assert.Null(store.PendingCommit("p"));
        Assert.DoesNotContain(store.InspectRecovery("p"), item => item.Image.CommitId == receipt.CommitId);
        Assert.True((await original.ResolveCommitAsync(receipt.CommitId)).Succeeded);
        Assert.Equal(8, original.Read(Point, Score));
        Assert.Equal(13, Score.Decode(store.Read("p").Image!.Blocks[Score.Key(Point)]));
        Assert.Equal(SaveStatus.Conflict, (await original.CommitAsync(original.Begin(Point).Set(Score, 9))).Status);
    }

    private static async Task CheckReceiptInChild(string root)
    {
        var store = new FileSaveStore(root);
        Guid id = store.PendingCommit("p")!.Value;
        var other = (await ProfileSession.OpenProfileAsync(store, Registry, "p")).Session!;
        Assert.Equal(SaveStatus.Busy, (await other.CommitAsync(other.Begin(Point).Set(Score, 10))).Status);
        Assert.Equal(SaveStatus.Busy, store.RestoreConfirmed(store.InspectRecovery("p")[0]).Status);
        Assert.Equal(0, store.Collect("p"));
        Assert.Throws<InvalidOperationException>(() => store.CreateBackup("p"));
        Assert.Equal(SaveStatus.OutcomeUnknown, store.ResolveCommit("p", Guid.NewGuid()).Status);
        Assert.Equal(id, store.PendingCommit("p"));
        Assert.True((await other.ResolveCommitAsync(id)).Succeeded);
        for (int score = 9; score <= 13; score++)
        {
            Assert.True((await other.CommitAsync(other.Begin(Point).Set(Score, score))).Succeeded);
        }
        store.Collect("p");
    }

    [Fact]
    public async Task MissingPublishedBodyKeepsPendingEvidenceAndRefusesWrites()
    {
        var store = new FileSaveStore(_root);
        await WriteScores(store, 7);
        var fault = new FileSaveStore(_root, stage =>
        {
            if (stage == PublishStage.Published)
            {
                throw new IOException();
            }
        });
        var session = (await ProfileSession.OpenProfileAsync(fault, Registry, "p")).Session!;
        SaveResult unknown = await session.CommitAsync(session.Begin(Point).Set(Score, 8));
        File.Delete(Block(8));
        Assert.Equal(SaveStatus.OutcomeUnknown, (await session.ResolveCommitAsync(unknown.CommitId)).Status);
        Assert.Equal(unknown.CommitId, store.PendingCommit("p"));
        Assert.Equal(0, store.Collect("p"));
        Assert.Equal(SaveStatus.Busy, store.RestoreConfirmed(store.InspectRecovery("p")[0]).Status);
    }
}
