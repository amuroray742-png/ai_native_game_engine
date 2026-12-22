using System.Threading.Tasks;
using GameClient;
using Xunit;

namespace AiNative.Save.Tests;

public sealed class ScoreTemplateTests
{
    [Fact]
    public async Task OrdinaryWritesAndSharedOnlyChangesMustRespectAllScores()
    {
        var store = new MemorySaveStore();
        var session = (await ProfileSession.CreateProfileAsync(store, ScoreProgress.Registry, "p")).Session!;
        var a = new SavePoint("run", "a");
        var change = session.Begin(a).Set(ScoreProgress.Score, 7).Set(ScoreProgress.Best, 1);
        Assert.Equal(SaveStatus.Incompatible, (await session.CommitAsync(change)).Status);
        Assert.True((await session.CommitAsync(ScoreProgress.Capture(session, a, 7))).Succeeded);
        var fresh = (await ScoreProgress.Migration.PrepareLoadAsync(session, a)).Candidate!;
        Assert.False(fresh.Has(ScoreProgress.Grants));
        Assert.DoesNotContain("@awards/legacy-bonus", session.Image.Blocks.Keys);
        var baseline = session.Image.CommitId;
        var lower = session.Begin(new SavePoint("run", "b")).Set(ScoreProgress.Best, 1);
        Assert.Equal(SaveStatus.Incompatible, (await session.CommitAsync(lower)).Status);
        Assert.Equal(baseline, store.Read("p").CommitId);
    }

    [Theory]
    [InlineData(1, "a", "b")]
    [InlineData(2, "b", "a")]
    public async Task OldPointsCreditOneSharedBonusOnlyOnCommit(int version, string first, string other)
    {
        var store = new MemorySaveStore();
        var a = new SavePoint("story", first);
        var b = new SavePoint("story", other);
        var score = version == 1 ? ScoreProgress.Legacy : ScoreProgress.Score;
        var old = new SaveRegistry(version, score, ScoreProgress.Best);
        var source = (await ProfileSession.CreateProfileAsync(store, old, "p")).Session!;
        foreach (var point in new[] { a, b })
        { Assert.True((await source.CommitAsync(source.Begin(point).Set(score, 7).Set(ScoreProgress.Best, 7))).Succeeded); }

        async Task<ProfileSession> Open() =>
            (await ProfileSession.OpenProfileAsync(store, ScoreProgress.Registry, "p")).Session!;
        var session = await Open();
        var profile = (await ScoreProgress.Migration.PrepareProfileAsync(session)).Candidate!;
        Assert.True((await session.CommitAsync(profile.Accept())).Succeeded);
        var preview = (await ScoreProgress.Migration.PrepareLoadAsync(session, a)).Candidate!;
        Assert.Equal(10, preview.Get(ScoreProgress.Coins));
        Assert.Equal(0, (await Open()).Read(a, ScoreProgress.Grants));
        Assert.DoesNotContain("@awards/legacy-bonus", (await Open()).Image.Blocks.Keys);
        foreach (var point in new[] { a, b, a })
        {
            session = await Open();
            var load = (await ScoreProgress.Migration.PrepareLoadAsync(session, point)).Candidate!;
            Assert.True((await session.CommitAsync(load.Accept().ContinueHere())).Succeeded);
            var reopened = await Open();
            Assert.Equal(10, reopened.Read(point, ScoreProgress.Coins));
            Assert.Equal(1, reopened.Read(point, ScoreProgress.Grants));
            Assert.Contains("@awards/legacy-bonus", reopened.Image.Blocks.Keys);
        }
        var baseline = session.Image.CommitId;
        foreach (var change in new[] { session.Begin(a).Set(ScoreProgress.Coins, 20), session.Begin(a).Set(ScoreProgress.Grants, 2) })
        { Assert.Equal(SaveStatus.Incompatible, (await session.CommitAsync(change)).Status); }
        Assert.Equal(baseline, store.Read("p").CommitId);
    }

    [Fact]
    public async Task MigratePlaySaveContinueAndKeepTheOtherManualPoint()
    {
        var store = new MemorySaveStore();
        var a = new SavePoint("story", "a");
        var b = new SavePoint("story", "b");
        var old = new SaveRegistry(ScoreProgress.Legacy, ScoreProgress.Best);
        ProfileSession v1 = (await ProfileSession.CreateProfileAsync(store, old, "person")).Session!;
        await v1.CommitAsync(v1.Begin(a).Set(ScoreProgress.Legacy, 7).Set(ScoreProgress.Best, 7));
        await v1.CommitAsync(v1.Begin(b).Set(ScoreProgress.Legacy, 12).Set(ScoreProgress.Best, 12));
        ProfileSession current = (await ProfileSession.OpenProfileAsync(store, ScoreProgress.Registry, "person")).Session!;
        LoadCandidate loaded = (await ScoreProgress.Migration.PrepareLoadAsync(current, a)).Candidate!;
        Assert.Equal(7, loaded.Get(ScoreProgress.Score));
        Assert.True((await current.CommitAsync(loaded.Accept().ContinueHere())).Succeeded);
        Assert.True((await current.CommitAsync(ScoreProgress.Capture(current, a, 8))).Succeeded);
        ProfileSession restarted = (await ProfileSession.OpenProfileAsync(store, ScoreProgress.Registry, "person")).Session!;
        Assert.Equal(8, restarted.Read(restarted.ContinuePoint!, ScoreProgress.Score));
        Assert.Equal(12, ScoreProgress.Highest(restarted, a));
        Assert.Equal(12, (await ScoreProgress.Migration.PrepareLoadAsync(restarted, b)).Candidate!.Get(ScoreProgress.Score));
        Assert.Equal(7, v1.Read(a, ScoreProgress.Legacy));
    }
}
