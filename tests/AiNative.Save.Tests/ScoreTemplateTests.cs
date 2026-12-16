using System.Threading.Tasks;
using GameClient;
using Xunit;

namespace AiNative.Save.Tests;

public sealed class ScoreTemplateTests
{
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
