using System;
using System.Text;
using System.Threading.Tasks;
using Xunit;

namespace AiNative.Save.Tests;

public sealed class MigrationTests
{
    private static readonly SavePoint A = new("a", "p");
    private static readonly SavePoint B = new("b", "p");
    private static readonly SaveModule<int> Old = SaveModule<int>.Json("points", 1, SaveScope.Point, n => n >= 0);
    private static readonly SaveModule<int> Score = SaveModule<int>.Json("score", 1, SaveScope.Point, n => n >= 0);
    private static readonly SaveModule<int> Wallet = SaveModule<int>.Json("wallet", 1, SaveScope.Shared, n => n >= 0);

    private static async Task<MemorySaveStore> Seed()
    {
        var store = new MemorySaveStore();
        ProfileSession first = (await ProfileSession.CreateProfileAsync(store, new SaveRegistry(Old), "p")).Session!;
        await first.CommitAsync(first.Begin(A).Set(Old, 7));
        await first.CommitAsync(first.Begin(B).Set(Old, 12));
        return store;
    }

    [Fact]
    public async Task SplitAcrossTwoPointsCompensatesOnceAndRejectsStaleCopies()
    {
        MemorySaveStore store = await Seed();
        ProfileSession current = (await ProfileSession.OpenProfileAsync(store, new SaveRegistry(2, Score, Wallet), "p")).Session!;
        var incomplete = new MigrationPlan(2).Restructure(1, d => d.Remove(Old));
        Assert.Equal(SaveStatus.Incompatible, (await incomplete.PrepareLoadAsync(current, A)).Status);
        var plan = new MigrationPlan(2, draft => draft.Get(Score) <= 12).Restructure(1, draft =>
        {
            draft.Set(Score, draft.Get(Old));
            draft.Remove(Old);
            draft.CompensateOnce("retired", d => d.Set(Wallet, d.Has(Wallet) ? d.Get(Wallet) + 10 : 10));
        });
        LoadCandidate a = (await plan.PrepareLoadAsync(current, A)).Candidate!;
        LoadCandidate stale = (await plan.PrepareLoadAsync(current, B)).Candidate!;
        Assert.Equal(7, a.Get(Score));
        Assert.True(current.Image.Blocks.ContainsKey(Old.Key(A)));
        Assert.True((await current.CommitAsync(a.Accept())).Succeeded);
        Assert.False(stale.IsCurrent);
        Assert.Equal(SaveStatus.Conflict, (await current.CommitAsync(stale.Accept())).Status);
        LoadCandidate b = (await plan.PrepareLoadAsync(current, B)).Candidate!;
        Assert.Equal(12, b.Get(Score));
        Assert.Equal(10, b.Get(Wallet));
        Assert.True((await current.CommitAsync(b.Accept())).Succeeded);
        Assert.False((await plan.PrepareLoadAsync(current, A)).Candidate!.Migrated);
        var legacy = await ProfileSession.OpenProfileAsync(store, new SaveRegistry(Old, Wallet), "p");
        Assert.Equal(SaveStatus.Incompatible, legacy.Status);
        Assert.Null(legacy.Session);
    }

    [Fact]
    public async Task RejectsNewerPointModuleEvenWhenOnlyWritingSharedProgress()
    {
        var store = new MemorySaveStore();
        var future = SaveModule<int>.Json("score", 2, SaveScope.Point, i => true);
        var writer = (await ProfileSession.CreateProfileAsync(store, new SaveRegistry(future, Wallet), "p")).Session!;
        Assert.True((await writer.CommitAsync(writer.Begin(B).Set(future, 8).Set(Wallet, 12))).Succeeded);
        var opened = await ProfileSession.OpenProfileAsync(store, new SaveRegistry(Score, Wallet), "p");
        Assert.Equal(SaveStatus.Incompatible, opened.Status);
        Assert.Null(opened.Session);
        Assert.Equal(writer.Image.CommitId, store.Read("p").CommitId);
    }

    [Fact]
    public async Task FirstNewPointCannotSkipTheUpgradeBackup()
    {
        var store = await Seed();
        var session = (await ProfileSession.OpenProfileAsync(store, new SaveRegistry(2, Score), "p")).Session!;
        var change = session.Begin(new SavePoint("story", "new")).Set(Score, 7);
        var result = await session.CommitAsync(change);
        Assert.True(result.Succeeded);
        Assert.True(result.Image!.RequiresBackup);
    }

    [Fact]
    public async Task JumpVersionsAndRejectMissingConfigWithoutPublishing()
    {
        MemorySaveStore store = await Seed();
        var target = SaveModule<int>.Json("points", 3, SaveScope.Point, n => n >= 0);
        ProfileSession p = (await ProfileSession.OpenProfileAsync(store, new SaveRegistry(target), "p")).Session!;
        Guid baseline = p.Image.CommitId;
        bool referenceExists = false;
        var plan = new MigrationPlan(validate: _ => referenceExists).Upgrade(target, 1, bytes => bytes);
        Assert.Equal(SaveStatus.Incompatible, (await plan.PrepareLoadAsync(p, A)).Status);
        plan.Upgrade(target, 2, _ => Encoding.UTF8.GetBytes("9"));
        Assert.Throws<ArgumentException>(() => plan.Upgrade(target, 2, x => x));
        Assert.Equal(SaveStatus.Incompatible, (await plan.PrepareLoadAsync(p, A)).Status);
        referenceExists = true;
        Assert.Equal(9, (await plan.PrepareLoadAsync(p, A)).Candidate!.Get(target));
        Assert.Equal(baseline, store.Read("p").CommitId);
    }
}
