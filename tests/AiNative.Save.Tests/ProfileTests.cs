using System;
using System.Linq;
using System.Threading.Tasks;
using Xunit;

namespace AiNative.Save.Tests;

public sealed class ProfileTests
{
    private static readonly SavePoint A = new("run", "manual");
    private static readonly SavePoint B = new("other", "auto");
    private static readonly SaveModule<int> Score = SaveModule<int>.Json("score", 1, SaveScope.Point, i => i >= 0);
    private static readonly SaveModule<int> Unlock = SaveModule<int>.Json("unlock", 1, SaveScope.Shared, i => i >= 0);
    private static readonly SaveRegistry Registry = new(Score, Unlock);

    [Fact]
    public async Task SameProfileIdRequiresTheSameCodecs()
    {
        var session = (await ProfileSession.CreateProfileAsync(new MemorySaveStore(), Registry, "p")).Session!;
        Assert.True(session.Uses(new SaveRegistry(Unlock, Score)));
        Assert.False(session.Uses(new SaveRegistry(2, Score, Unlock)));
        var impostor = SaveModule<int>.Json("score", 1, SaveScope.Point, i => i < 0);
        Assert.False(session.Uses(new SaveRegistry(impostor, Unlock)));
    }

    [Fact]
    public async Task FailureDoesNotPublishRewardsOrSummary()
    {
        var store = new MemorySaveStore();
        Assert.Equal(SaveStatus.NotFound, (await ProfileSession.OpenProfileAsync(store, Registry, "p")).Status);
        ProfileSession session = (await ProfileSession.CreateProfileAsync(store, Registry, "p")).Session!;
        Assert.Equal(SaveStatus.AlreadyExists, (await ProfileSession.CreateProfileAsync(store, Registry, "p")).Status);
        Assert.True((await session.CommitAsync(session.Begin(A).Set(Score, 7).Describe("7"))).Succeeded);
        SaveChange FirstWin() => session.Begin(A).Set(Score, 8).Set(Unlock, 1).Describe("8").ContinueHere();
        store.BeforePublish = _ => SaveStatus.InsufficientSpace;
        Assert.Equal(SaveStatus.InsufficientSpace, (await session.CommitAsync(FirstWin())).Status);
        Assert.Equal(7, session.Read(A, Score));
        Assert.Equal("7", Assert.Single(session.ListPoints()).Text);
        Assert.False(session.Image.Blocks.ContainsKey(Unlock.Key(A)));
        store.BeforePublish = null;
        Assert.True((await session.CommitAsync(FirstWin())).Succeeded);
        Assert.True((await session.CommitAsync(session.Begin(B).Set(Score, 1))).Succeeded);
        Assert.Equal(1, session.Read(B, Unlock));
        Assert.Equal(8, session.Read(A, Score));
        Assert.Equal(2, session.ListPoints().Count);
        Assert.Equal("8", session.ListPoints().Single(x => x.Point.Slot == A.Slot).Text);
        Assert.Equal(A.Id, session.ContinuePoint!.Id);
        ProfileSession other = (await ProfileSession.CreateProfileAsync(store, Registry, "q")).Session!;
        Assert.Equal("@schema", Assert.Single(other.Image.Blocks).Key);
        Assert.Equal(SaveStatus.Invalid, (await other.CommitAsync(FirstWin())).Status);
    }

    [Fact]
    public async Task CaptureDoesNotAcknowledgeLaterChangesOrOverwriteNewerRevision()
    {
        var store = new MemorySaveStore();
        ProfileSession session = (await ProfileSession.CreateProfileAsync(store, Registry, "p")).Session!;
        ProfileSession stale = (await ProfileSession.OpenProfileAsync(store, Registry, "p")).Session!;
        session.MarkChanged(A, Score);
        SaveChange capture = session.Begin(A).Set(Score, 15);
        session.MarkChanged(A, Score);
        Assert.True((await session.CommitAsync(capture)).Succeeded);
        Assert.True(session.IsDirty(A, Score));
        Assert.Equal(SaveStatus.Conflict, (await stale.CommitAsync(stale.Begin(A).Set(Score, 0))).Status);
        Assert.True((await session.CommitAsync(session.Begin(A).Set(Score, 16))).Succeeded);
        Assert.False(session.IsDirty(A, Score));
        session.MarkChanged(A, Score);
        store.BeforePublish = _ => SaveStatus.Unavailable;
        Assert.False((await session.CommitAsync(session.Begin(A).Set(Score, 17))).Succeeded);
        Assert.True(session.IsDirty(A, Score));
        Assert.Equal(16, session.Read(A, Score));
        Assert.Equal(SaveStatus.Unavailable, await session.CloseAsync());
        store.BeforePublish = null;
        Assert.True((await session.CommitAsync(session.Begin(A).Set(Score, 17))).Succeeded);
        Assert.Equal(SaveStatus.Success, await session.CloseAsync());
        Assert.Equal(SaveStatus.Closed, (await session.CommitAsync(session.Begin(A))).Status);
    }

    [Fact]
    public async Task NeverOverwriteDifferentVersionsOrShowStaleSummary()
    {
        var store = new MemorySaveStore();
        ProfileSession session = (await ProfileSession.CreateProfileAsync(store, Registry, "p")).Session!;
        Assert.Equal(SaveStatus.Invalid, (await session.CommitAsync(session.Begin(A).ContinueHere())).Status);
        await session.CommitAsync(session.Begin(A).Set(Score, 1).Describe("1"));
        await session.CommitAsync(session.Begin(A).Set(Score, 2));
        Assert.Empty(Assert.Single(session.ListPoints()).Text);
        var different = SaveModule<int>.Json("score", 2, SaveScope.Point, i => true);
        ProfileSession other = (await ProfileSession.OpenProfileAsync(store, new SaveRegistry(different), "p")).Session!;
        Assert.Equal(SaveStatus.Incompatible, (await other.CommitAsync(other.Begin(A).Set(different, 3))).Status);
        Assert.Equal(session.Image.CommitId, store.Read("p").CommitId);
    }

    public sealed class Progress
    {
        public int Score;
    }

    [Fact]
    public void JsonIncludesPublicFields()
    {
        var module = SaveModule<Progress>.Json("root", 1, SaveScope.Point, p => p.Score >= 0);
        Assert.Equal(7, module.Decode(module.Encode(new Progress { Score = 7 })).Score);
    }

    [Fact]
    public void BytesAndDeclarationsAreIsolated()
    {
        byte[] value = { 1 };
        var block = new SaveBlock(1, value);
        value[0] = 2;
        block.CopyBytes()[0] = 3;
        Assert.Equal(1, block.CopyBytes()[0]);
        Assert.Throws<ArgumentException>(() => new SaveRegistry(Score, Score));
        Assert.Throws<ArgumentException>(() => Score.Encode(-1));
        Assert.Throws<ArgumentException>(() => new SavePoint("../", "p"));
    }
}
