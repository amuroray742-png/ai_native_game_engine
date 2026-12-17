using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AiNative.Save.Storage;
using Xunit;

namespace AiNative.Save.Tests;

public sealed partial class StorageTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "save-test-" + Guid.NewGuid().ToString("N"));
    private static readonly SavePoint Point = new("run", "auto");
    private static readonly SaveModule<int> Score = SaveModule<int>.Json("score", 1, SaveScope.Point, i => true);
    private static readonly SaveRegistry Registry = new(Score);
    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, true);
        }
    }

    // The child pauses while it still owns the file lease. Only the parent kills it.
    public static async Task<int> Main(string[] args)
    {
        if (args.Length == 2 && args[1] == "check-receipt")
        {
            await CheckReceiptInChild(args[0]);
            return 0;
        }
        if (args.Length != 2 || !Enum.TryParse(args[1], out PublishStage stop))
        {
            return 2;
        }
        var store = new FileSaveStore(args[0], stage =>
        {
            if (stage == stop)
            {
                Console.WriteLine("ready");
                Thread.Sleep(TimeSpan.FromSeconds(30));
            }
        });
        ProfileSession writer = (await ProfileSession.OpenProfileAsync(store, Registry, "p")).Session!;
        await writer.CommitAsync(writer.Begin(Point).Set(Score, 8));
        return 1;
    }

    [Theory]
    [InlineData(PublishStage.BeforePublish, 7)]
    [InlineData(PublishStage.Published, 8)]
    public async Task KillWriterAndReopen(PublishStage stop, int expected)
    {
        var store = new FileSaveStore(_root);
        ProfileSession p = (await ProfileSession.CreateProfileAsync(store, Registry, "p")).Session!;
        await p.CommitAsync(p.Begin(Point).Set(Score, 7));
        var start = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            ArgumentList = { typeof(StorageTests).Assembly.Location, _root, stop.ToString() }
        };
        using Process child = Process.Start(start)!;
        try
        {
            Assert.Equal("ready", await child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(20)));
            Assert.Equal(SaveStatus.Unavailable, (await p.CommitAsync(p.Begin(Point).Set(Score, 9))).Status);
        }
        finally
        {
            if (!child.HasExited)
            {
                child.Kill();
            }
            await child.WaitForExitAsync();
        }
        // Windows may signal process exit before releasing the final file handle.
        Guid? interruptedId = null;
        for (int i = 0; i < 100; i++)
        {
            try
            {
                interruptedId = store.PendingCommit("p");
                break;
            }
            catch (IOException) when (i < 99)
            {
                await Task.Delay(20);
            }
        }
        Assert.NotNull(interruptedId);
        ProfileOpen reopened = await ProfileSession.OpenProfileAsync(store, Registry, "p");
        for (int i = 0; i < 100 && reopened.Status == SaveStatus.Unavailable; ++i)
        {
            await Task.Delay(20);
            reopened = await ProfileSession.OpenProfileAsync(store, Registry, "p");
        }
        Assert.Equal(SaveStatus.Success, reopened.Status);
        ProfileSession after = reopened.Session!;
        Assert.Equal(expected, after.Read(Point, Score));
        Assert.Null(store.PendingCommit("p"));
        if (stop == PublishStage.BeforePublish)
        {
            var stale = new ProfileImage("p", interruptedId.Value, after.Image.CommitId, after.Image.Revision + 1, after.Image.Blocks);
            Assert.Equal(SaveStatus.Conflict, store.Publish(stale, Durability.Normal, default).Status);
            Assert.Equal(SaveStatus.NotFound, store.ResolveCommit("p", interruptedId.Value).Status);
        }
        Assert.True((await after.CommitAsync(after.Begin(Point).Set(Score, 10))).Succeeded);
        SaveResult verified = await after.ResolveCommitAsync(interruptedId.Value);
        Assert.Equal(stop == PublishStage.Published ? SaveStatus.Success : SaveStatus.NotFound, verified.Status);
        Assert.Equal(10, after.Read(Point, Score));
    }

    [Theory]
    [InlineData(PublishStage.BlocksWritten, 7)]
    [InlineData(PublishStage.BeforePublish, 7)]
    [InlineData(PublishStage.Published, 8)]
    public async Task ReopenSeesOnlyPublishedData(PublishStage failure, int expected)
    {
        var store = new FileSaveStore(_root);
        ProfileSession first = (await ProfileSession.CreateProfileAsync(store, Registry, "aux")).Session!;
        Assert.True((await first.CommitAsync(first.Begin(Point).Set(Score, 7))).Succeeded);
        var fault = new FileSaveStore(_root, stage =>
        {
            if (stage == failure)
            {
                throw new IOException("interrupted");
            }
        });
        ProfileSession writer = (await ProfileSession.OpenProfileAsync(fault, Registry, "aux")).Session!;
        SaveResult result = await writer.CommitAsync(writer.Begin(Point).Set(Score, 8));
        Assert.Equal(failure == PublishStage.Published ? SaveStatus.OutcomeUnknown : SaveStatus.Unavailable, result.Status);
        ProfileSession restarted = (await ProfileSession.OpenProfileAsync(new FileSaveStore(_root), Registry, "aux")).Session!;
        Assert.Equal(expected, restarted.Read(Point, Score));
        Assert.Equal(failure == PublishStage.Published, restarted.Image.CommitId == result.CommitId);
    }

    [Fact]
    public async Task LowSpaceAndMidWriteDiskFullKeepTheLastCommit()
    {
        var store = new FileSaveStore(_root);
        var session = (await ProfileSession.CreateProfileAsync(store, Registry, "p")).Session!;
        Assert.True((await session.CommitAsync(session.Begin(Point).Set(Score, 7))).Succeeded);
        var full = new FileSaveStore(_root, availableBytes: _ => 0);
        var interrupted = new FileSaveStore(_root, stage =>
        {
            if (stage == PublishStage.BlocksWritten)
            {
                throw new IOException("Disk full", unchecked((int)0x80070070));
            }
        });
        foreach (var fault in new[] { full, interrupted })
        {
            var writer = (await ProfileSession.OpenProfileAsync(fault, Registry, "p")).Session!;
            Assert.Equal(SaveStatus.InsufficientSpace, (await writer.CommitAsync(writer.Begin(Point).Set(Score, 10))).Status);
            Assert.Equal(session.Image.CommitId, store.Read("p").CommitId);
        }
        Assert.True(store.Collect("p") > 0);
        Assert.True((await session.CommitAsync(session.Begin(Point).Set(Score, 8))).Succeeded);
    }

    [Fact]
    public async Task RejectsCompetingWriterAndStrongRequests()
    {
        var store = new FileSaveStore(_root);
        ProfileSession a = (await ProfileSession.CreateProfileAsync(store, Registry, "p")).Session!;
        ProfileSession b = (await ProfileSession.OpenProfileAsync(store, Registry, "p")).Session!;
        Assert.Equal(SaveStatus.UnsupportedDurability, (await a.CommitAsync(a.Begin(Point).Set(Score, 2), durability: Durability.Strong)).Status);
        Assert.True((await a.CommitAsync(a.Begin(Point).Set(Score, 2))).Succeeded);
        Assert.Equal(SaveStatus.Conflict, (await b.CommitAsync(b.Begin(Point).Set(Score, 9))).Status);
        using var lease = File.Open(Path.Combine(_root, "profile-p", "lease"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        Assert.Equal(SaveStatus.Unavailable, (await a.CommitAsync(a.Begin(Point).Set(Score, 3))).Status);
    }

    [Fact]
    public async Task ProtectsThreeGenerationsAndRejectsStaleRollback()
    {
        var store = new FileSaveStore(_root);
        ProfileSession p = (await ProfileSession.CreateProfileAsync(store, Registry, "p")).Session!;
        for (int i = 1; i <= 5; i++)
        {
            Assert.True((await p.CommitAsync(p.Begin(Point).Set(Score, i))).Succeeded);
        }
        Assert.True(store.Collect("p") > 0);
        var options = store.InspectRecovery("p");
        Assert.Equal(new long[] { 6, 5, 4 }, options.Select(o => o.Image.Revision));
        await p.CommitAsync(p.Begin(Point).Set(Score, 6));
        Assert.Equal(SaveStatus.Conflict, store.RestoreConfirmed(options[1]).Status);
        File.Delete(Path.Combine(_root, "profile-p", "head-1"));
        Assert.Equal(SaveStatus.Corrupt, store.Read("p").Status);
        Assert.True(store.RestoreConfirmed(store.InspectRecovery("p")[0]).Succeeded);
        Assert.Equal(5, Score.Decode(store.Read("p").Image!.Blocks[Score.Key(Point)]));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task RepairPrematureV2WithoutOverwritingOrAddingBalances(bool legacy, bool current)
    {
        var store = new FileSaveStore(_root);
        var before = SaveModule<int>.Json("oldbalance", 1, SaveScope.Shared, n => n >= 0);
        var after = SaveModule<int>.Json("balance", 1, SaveScope.Shared, n => n >= 0);
        var old = (await ProfileSession.CreateProfileAsync(store, new SaveRegistry(2, before, after), "p")).Session!;
        var capture = old.Begin(Point);
        if (legacy)
        { capture.Set(before, 50); }
        if (current)
        { capture.Set(after, 37); }
        Assert.True((await old.CommitAsync(capture)).Succeeded);
        var registry = new SaveRegistry(3, after);
        var session = (await ProfileSession.OpenProfileAsync(store, registry, "p")).Session!;
        var plan = new MigrationPlan(3).RestructureProfile(2, d => d.RenameProfileModule(before, after));
        var prepared = await plan.PrepareProfileAsync(session);
        Assert.Equal(old.Image.CommitId, store.Read("p").CommitId);
        if (legacy && current)
        {
            Assert.Equal(SaveStatus.Invalid, prepared.Status);
            Assert.Null(prepared.Candidate);
            Assert.Equal(37, session.Read(Point, after));
            return;
        }
        Assert.True((await session.CommitAsync(prepared.Candidate!.Accept())).Succeeded);
        Assert.Contains(store.InspectRecovery("p"), o => o.Independent && o.Image.CommitId == old.Image.CommitId);
        var reopened = (await ProfileSession.OpenProfileAsync(store, registry, "p")).Session!;
        Assert.False((await plan.PrepareProfileAsync(reopened)).Candidate!.Migrated);
        Assert.DoesNotContain(before.Key(Point), reopened.Image.Blocks.Keys);
        if (legacy || current)
        { Assert.Equal(legacy ? 50 : 37, reopened.Read(Point, after)); }
        else
        { Assert.DoesNotContain(after.Key(Point), reopened.Image.Blocks.Keys); }
    }

    [Fact]
    public async Task IndependentBackupSurvivesBothBrokenHeads()
    {
        var store = new FileSaveStore(_root);
        ProfileSession p = (await ProfileSession.CreateProfileAsync(store, Registry, "p")).Session!;
        await p.CommitAsync(p.Begin(Point).Set(Score, 7));
        var v2 = SaveModule<int>.Json("score", 2, SaveScope.Point, i => true);
        ProfileSession upgraded = (await ProfileSession.OpenProfileAsync(store, new SaveRegistry(v2), "p")).Session!;
        var plan = new MigrationPlan().Upgrade(v2, 1, x => x);
        var load = await plan.PrepareLoadAsync(upgraded, Point);
        Assert.True((await upgraded.CommitAsync(load.Candidate!.Accept())).Succeeded);
        string dir = Path.Combine(_root, "profile-p");
        string hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Score.Encode(7).CopyBytes()));
        File.WriteAllText(Path.Combine(dir, hash), "bad");
        Assert.Equal(SaveStatus.Corrupt, store.Read("p").Status);
        RecoveryOption option = Assert.Single(store.InspectRecovery("p"));
        Assert.True(option.Independent);
        Assert.True(store.RestoreConfirmed(option).Succeeded);
        Assert.Equal(7, Score.Decode(store.Read("p").Image!.Blocks[Score.Key(Point)]));
    }

    [Fact]
    public async Task RecycledPointCanBeRestoredUntilPurge()
    {
        var store = new FileSaveStore(_root);
        ProfileSession p = (await ProfileSession.CreateProfileAsync(store, Registry, "p")).Session!;
        await p.CommitAsync(p.Begin(Point).Set(Score, 7).ContinueHere());
        DateTimeOffset now = DateTimeOffset.UnixEpoch;
        Assert.True((await p.CommitAsync(p.Begin(Point).Recycle(now))).Succeeded);
        Assert.Empty(p.ListPoints());
        Assert.Null(p.ContinuePoint);
        long expires = now.AddDays(7).ToUnixTimeSeconds();
        Assert.True((await p.CommitAsync(p.Begin(Point).RestoreRecycled(expires))).Succeeded);
        Assert.Equal(7, p.Read(Point, Score));
        await p.CommitAsync(p.Begin(Point).Recycle(now).PurgeExpired(now.AddDays(7)));
        Assert.Equal(SaveStatus.Conflict, (await p.CommitAsync(p.Begin(Point).RestoreRecycled(expires))).Status);
    }

    [Fact]
    public async Task RecycledDataKeepsItsOriginalStructure()
    {
        var store = new FileSaveStore(_root);
        ProfileSession p = (await ProfileSession.CreateProfileAsync(store, Registry, "p")).Session!;
        await p.CommitAsync(p.Begin(Point).Set(Score, 7));
        await p.CommitAsync(p.Begin(Point).Recycle(DateTimeOffset.UnixEpoch));
        ProfileSession next = (await ProfileSession.OpenProfileAsync(store, new SaveRegistry(2, Score), "p")).Session!;
        Assert.True((await next.CommitAsync(next.Begin(Point).RestoreRecycled(604800))).Succeeded);
        Assert.Equal(SaveStatus.Incompatible, (await new MigrationPlan(2).PrepareLoadAsync(next, Point)).Status);
    }

    [Fact]
    public async Task NeverRecreatesDamagedProfile()
    {
        var store = new FileSaveStore(_root);
        await ProfileSession.CreateProfileAsync(store, Registry, "p");
        string head = Directory.GetFiles(_root, "head-*", SearchOption.AllDirectories).Single();
        File.WriteAllText(head, "invalid");
        Assert.Equal(SaveStatus.Corrupt, (await ProfileSession.CreateProfileAsync(store, Registry, "p")).Status);
        File.Delete(head);
        Assert.Equal(SaveStatus.Corrupt, (await ProfileSession.CreateProfileAsync(store, Registry, "p")).Status);
    }
}
