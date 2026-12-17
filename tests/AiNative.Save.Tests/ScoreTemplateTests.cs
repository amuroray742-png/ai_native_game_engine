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
        var baseline = session.Image.CommitId;
        var lower = session.Begin(new SavePoint("run", "b")).Set(ScoreProgress.Best, 1);
        Assert.Equal(SaveStatus.Incompatible, (await session.CommitAsync(lower)).Status);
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
        ProfileSession v2 = (await ProfileSession.OpenProfileAsync(store, ScoreProgress.Registry, "person")).Session!;
        LoadCandidate loaded = (await ScoreProgress.Migration.PrepareLoadAsync(v2, a)).Candidate!;
        Assert.Equal(7, loaded.Get(ScoreProgress.Score));
        Assert.True((await v2.CommitAsync(loaded.Accept().ContinueHere())).Succeeded);
        Assert.True((await v2.CommitAsync(ScoreProgress.Capture(v2, a, 8))).Succeeded);
        ProfileSession restarted = (await ProfileSession.OpenProfileAsync(store, ScoreProgress.Registry, "person")).Session!;
        Assert.Equal(8, restarted.Read(restarted.ContinuePoint!, ScoreProgress.Score));
        Assert.Equal(12, ScoreProgress.Highest(restarted, a));
        Assert.Equal(12, (await ScoreProgress.Migration.PrepareLoadAsync(restarted, b)).Candidate!.Get(ScoreProgress.Score));
        Assert.Equal(7, v1.Read(a, ScoreProgress.Legacy));
    }
}
