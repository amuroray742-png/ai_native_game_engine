using System;
using System.Text;
using AiNative.Save.Tools;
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

    [Fact]
    public async Task RenameDoesNotQualifyFreshProfilesForOldPlayerRewards()
    {
        var store = new MemorySaveStore();
        var registry = new SaveRegistry(2, Score, Wallet);
        var plan = new MigrationPlan(2).KeepPoints(1).RestructureProfile(1,
            d => d.CompensateOnce("v1", x => x.Set(Wallet, 100)));
        var fresh = (await ProfileSession.CreateProfileAsync(store, registry, "new")).Session!;
        Assert.Equal(2, fresh.Image.Blocks["@schema"].Version);
        Assert.True((await fresh.RenameAsync("Player")).Succeeded);
        var reopened = (await ProfileSession.OpenProfileAsync(store, registry, "new")).Session!;
        Assert.False((await plan.PrepareProfileAsync(reopened)).Candidate!.Migrated);
        Assert.False(reopened.Image.Blocks.ContainsKey(Wallet.Key(A)));
        var blocks = new System.Collections.Generic.Dictionary<string, SaveBlock> { ["@display"] = fresh.Image.Blocks["@display"] };
        async Task<ProfileSession> Legacy(string id)
        {
            var image = new ProfileImage(id, Guid.NewGuid(), Guid.Empty, 1, blocks);
            Assert.True(store.Publish(image, Durability.Normal, default).Succeeded);
            return (await ProfileSession.OpenProfileAsync(store, registry, id)).Session!;
        }
        var named = await Legacy("named");
        Assert.False((await plan.PrepareProfileAsync(named)).Candidate!.Migrated);
        Assert.True((await named.CommitAsync(named.Begin(A).Set(Score, 3))).Succeeded);
        blocks[Wallet.Key(A)] = Wallet.Encode(1);
        var old = await Legacy("old");
        var pack = SavePackage.Export(named.Image, "game", "a", "p");
        Assert.Throws<System.IO.InvalidDataException>(() => SavePackage.Preview(pack, "game", store, "old", registry, _ => true));
        Assert.Equal(old.Image.CommitId, store.Read("old").CommitId);
        var candidate = (await plan.PrepareProfileAsync(old)).Candidate!;
        Assert.True(candidate.Migrated);
        Assert.True((await old.CommitAsync(candidate.Accept())).Succeeded);
        Assert.Equal(100, old.Read(A, Wallet));
        Assert.True(SavePackage.Preview(pack, "game", store, "old", registry, _ => true).Apply(true).Succeeded);
        Assert.Equal(100, Wallet.Decode(store.Read("old").Image!.Blocks[Wallet.Key(A)]));
        Assert.False((await plan.PrepareProfileAsync(old)).Candidate!.Migrated);
    }

    private static async Task<MemorySaveStore> Seed()
    {
        var store = new MemorySaveStore();
        ProfileSession first = (await ProfileSession.CreateProfileAsync(store, new SaveRegistry(Old), "p")).Session!;
        await first.CommitAsync(first.Begin(A).Set(Old, 7));
        await first.CommitAsync(first.Begin(B).Set(Old, 12));
        return store;
    }

    [Theory]
    [InlineData(SaveScope.Shared)]
    [InlineData(SaveScope.Preference)]
    public async Task ProfileRenameCannotSkipOrLeaveLegacyData(SaveScope scope)
    {
        var store = new MemorySaveStore();
        var before = SaveModule<int>.Json("oldbalance", 1, scope, n => n >= 0);
        var after = SaveModule<int>.Json("balance", 1, scope, n => n >= 0);
        var old = (await ProfileSession.CreateProfileAsync(store, new SaveRegistry(before), "p")).Session!;
        Assert.True((await old.CommitAsync(old.Begin(A).Set(before, 50))).Succeeded);
        var session = (await ProfileSession.OpenProfileAsync(store, new SaveRegistry(2, after), "p")).Session!;
        foreach (var bad in new[] { new MigrationPlan(2).Restructure(1, _ => { }),
            new MigrationPlan(2).RestructureProfile(1, _ => { }),
            new MigrationPlan(2).RestructureProfile(1, d => d.Set(after, 50)),
            new MigrationPlan(2).RestructureProfile(1, d => d.Remove(before)) })
        {
            Assert.Equal(SaveStatus.Incompatible, (await bad.PrepareProfileAsync(session)).Status);
            Assert.Equal(old.Image.CommitId, store.Read("p").CommitId);
        }
        var plan = new MigrationPlan(2).RestructureProfile(1, d => { d.Set(after, d.Get(before)); d.Remove(before); });
        var candidate = (await plan.PrepareProfileAsync(session)).Candidate!;
        var result = await session.CommitAsync(candidate.Accept());
        Assert.True(result.Image!.RequiresBackup);
        Assert.Equal(50, session.Read(A, after));
        Assert.DoesNotContain(before.Key(A), session.Image.Blocks.Keys);
        Assert.Empty(session.ListPoints());
        Assert.False((await plan.PrepareProfileAsync(session)).Candidate!.Migrated);
    }

    [Theory]
    [InlineData(SaveScope.Point)]
    [InlineData(SaveScope.Shared)]
    [InlineData(SaveScope.Preference)]
    public async Task SameVersionUnknownModuleBlocksTheWholeProfile(SaveScope scope)
    {
        var store = new MemorySaveStore();
        var extra = SaveModule<int>.Json("extra", 1, scope, _ => true);
        var writer = (await ProfileSession.CreateProfileAsync(store, new SaveRegistry(2, Score, extra), "p")).Session!;
        Assert.True((await writer.CommitAsync(writer.Begin(A).Set(Score, 7).Set(extra, 11))).Succeeded);
        var opened = await ProfileSession.OpenProfileAsync(store, new SaveRegistry(2, Score), "p");
        Assert.Equal(SaveStatus.Incompatible, opened.Status);
        Assert.Null(opened.Session);
    }

    [Fact]
    public async Task MissingSchemaAndUnrelatedRewritesCannotBypassProfileUpgrade()
    {
        var store = new MemorySaveStore();
        var old = SaveModule<int>.Json("oldbalance", 1, SaveScope.Shared, n => n >= 0);
        var volume = SaveModule<int>.Json("volume", 1, SaveScope.Preference, n => n >= 0);
        var raw = new ProfileImage("p", Guid.NewGuid(), Guid.Empty, 1,
            new System.Collections.Generic.Dictionary<string, SaveBlock>
            {
                [old.Key(A)] = old.Encode(50),
                [volume.Key(A)] = volume.Encode(7)
            });
        Assert.True(store.Publish(raw, Durability.Normal, default).Succeeded);
        var session = (await ProfileSession.OpenProfileAsync(store, new SaveRegistry(2, Wallet, volume), "p")).Session!;
        Assert.Equal(SaveStatus.Incompatible, (await session.CommitAsync(session.Begin(A).Set(Wallet, 0))).Status);
        var plan = new MigrationPlan(2).RestructureProfile(1, d => { d.Remove(old); d.Set(volume, d.Get(volume)); });
        Assert.Equal(SaveStatus.Incompatible, (await plan.PrepareProfileAsync(session)).Status);
        Assert.Equal(raw.CommitId, store.Read("p").CommitId);
    }

    [Fact]
    public async Task SplitAcrossTwoPointsCompensatesOnceAndRejectsStaleCopies()
    {
        MemorySaveStore store = await Seed();
        ProfileSession current = (await ProfileSession.OpenProfileAsync(store, new SaveRegistry(2, Score, Wallet), "p")).Session!;
        Assert.Equal(SaveStatus.Incompatible, (await new MigrationPlan(2).PrepareProfileAsync(current)).Status);
        var incomplete = new MigrationPlan(2).KeepProfile(1).Restructure(1, d => d.Remove(Old));
        Assert.Equal(SaveStatus.Incompatible, (await incomplete.PrepareLoadAsync(current, A)).Status);
        var plan = new MigrationPlan(2, draft => draft.Get(Score) <= 12).KeepProfile(1).Restructure(1, draft =>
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
        Assert.Equal(SaveStatus.Incompatible, result.Status);
        var upgrade = await new MigrationPlan(2).PrepareProfileAsync(session);
        var saved = await session.CommitAsync(upgrade.Candidate!.Accept());
        Assert.True(saved.Image!.RequiresBackup);
        Assert.True((await session.CommitAsync(session.Begin(new SavePoint("story", "new")).Set(Score, 7))).Succeeded);
    }

    [Fact]
    public async Task PreferenceOnlyProfileCanUpgradeWithoutCreatingAPoint()
    {
        var store = new MemorySaveStore();
        var old = SaveModule<int>.Json("lang", 1, SaveScope.Preference, x => x > 0);
        var next = SaveModule<int>.Json("lang", 2, SaveScope.Preference, x => x > 0);
        var original = (await ProfileSession.CreateProfileAsync(store, new SaveRegistry(old), "p")).Session!;
        await original.CommitAsync(original.Begin(A).Set(old, 1));
        var session = (await ProfileSession.OpenProfileAsync(store, new SaveRegistry(next), "p")).Session!;
        var plan = new MigrationPlan(validateProfile: d => d.Get(next) == 2).Upgrade(next, 1, _ => next.Encode(2).CopyBytes());
        var load = await plan.PrepareProfileAsync(session);
        Assert.Equal(2, load.Candidate!.Get(next));
        Assert.True((await session.CommitAsync(load.Candidate.Accept())).Succeeded);
        Assert.Equal(2, session.Read(A, next));
        Assert.Empty(session.ListPoints());
        Assert.False((await plan.PrepareProfileAsync(session)).Candidate!.Migrated);
    }

    [Fact]
    public async Task SharedConversionRunsOnceAcrossOldPoints()
    {
        var store = await Seed();
        var old = (await ProfileSession.OpenProfileAsync(store, new SaveRegistry(Old, Wallet), "p")).Session!;
        await old.CommitAsync(old.Begin(A).Set(Wallet, 12));
        var session = (await ProfileSession.OpenProfileAsync(store, new SaveRegistry(2, Old, Wallet), "p")).Session!;
        var unsafePlan = new MigrationPlan(2).KeepProfile(1).Restructure(1, d => d.Set(Wallet, d.Get(Wallet) * 10));
        Assert.Equal(SaveStatus.Invalid, (await unsafePlan.PrepareLoadAsync(session, A)).Status);
        var plan = new MigrationPlan(2).RestructureProfile(1, d => d.Set(Wallet, d.Get(Wallet) * 10))
            .KeepPoints(1);
        foreach (var point in new[] { A, B })
        {
            var load = await plan.PrepareLoadAsync(session, point);
            Assert.Equal(120, load.Candidate!.Get(Wallet));
            Assert.True((await session.CommitAsync(load.Candidate.Accept())).Succeeded);
        }
        Assert.Equal(120, session.Read(B, Wallet));
    }

    [Fact]
    public async Task RestoringOldDataCannotMixInNewFields()
    {
        var store = await Seed();
        var old = (await ProfileSession.OpenProfileAsync(store, new SaveRegistry(Old), "p")).Session!;
        await old.CommitAsync(old.Begin(A).Recycle(DateTimeOffset.UnixEpoch));
        var current = (await ProfileSession.OpenProfileAsync(store, new SaveRegistry(2, Score), "p")).Session!;
        var mixed = current.Begin(A).RestoreRecycled(604800).Set(Score, 8).ContinueHere();
        Assert.Equal(SaveStatus.Invalid, (await current.CommitAsync(mixed)).Status);
        Assert.True((await current.CommitAsync(current.Begin(A).RestoreRecycled(604800))).Succeeded);
        var plan = new MigrationPlan(2).Restructure(1, d => { d.Set(Score, d.Get(Old)); d.Remove(Old); });
        var candidate = (await plan.PrepareLoadAsync(current, A)).Candidate!;
        Assert.Equal(7, candidate.Get(Score));
        Assert.True((await current.CommitAsync(candidate.Accept().Set(Score, 8))).Succeeded);
        Assert.Equal(8, (await plan.PrepareLoadAsync(current, A)).Candidate!.Get(Score));
    }

    [Fact]
    public async Task VerifyActualAwardAndBalanceTogetherAfterLastEdit()
    {
        var store = await Seed();
        var session = (await ProfileSession.OpenProfileAsync(store, new SaveRegistry(2, Old, Wallet), "p")).Session!;
        var plan = new MigrationPlan(2, d => d.Get(Wallet) == 22).KeepProfile(1)
            .Restructure(1, d => d.CompensateOnce("gift", w => w.Set(Wallet, 22)));
        var candidate = (await plan.PrepareLoadAsync(session, A)).Candidate!;
        var invalid = await session.CommitAsync(candidate.Accept().Set(Wallet, 12));
        Assert.Equal(SaveStatus.Incompatible, invalid.Status);
        Assert.DoesNotContain("@awards/gift", store.Read("p").Image!.Blocks.Keys);
        Assert.True((await session.CommitAsync(candidate.Accept())).Succeeded);
        Assert.Equal(22, session.Read(A, Wallet));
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
