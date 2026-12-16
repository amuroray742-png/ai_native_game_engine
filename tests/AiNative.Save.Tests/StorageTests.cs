using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AiNative.Save.Storage;
using Xunit;

namespace AiNative.Save.Tests;

public sealed class StorageTests : IDisposable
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
        ProfileOpen reopened = await ProfileSession.OpenProfileAsync(store, Registry, "p");
        for (int i = 0; i < 100 && reopened.Status == SaveStatus.Unavailable; ++i)
        {
            await Task.Delay(20);
            reopened = await ProfileSession.OpenProfileAsync(store, Registry, "p");
        }
        Assert.Equal(SaveStatus.Success, reopened.Status);
        ProfileSession after = reopened.Session!;
        Assert.Equal(expected, after.Read(Point, Score));
        Assert.True((await after.CommitAsync(after.Begin(Point).Set(Score, 10))).Succeeded);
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
