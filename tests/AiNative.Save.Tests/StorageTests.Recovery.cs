using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading.Tasks;
using AiNative.Save.Storage;
using Xunit;

namespace AiNative.Save.Tests;

public sealed partial class StorageTests
{
    [Theory]
    [InlineData(null)]
    [InlineData(PublishStage.BothHeadsInstalled)]
    [InlineData(PublishStage.Published)]
    public async Task RestoreSeparatesDamagedProofFromLiveCollection(PublishStage? loseRestore)
    {
        PublishStage? lose = null;
        var store = new FileSaveStore(_root, stage =>
        {
            if (lose == stage)
            { throw new IOException(); }
        });
        var session = await WriteScores(store, 7);
        var good = session.Image.CommitId;
        lose = PublishStage.Published;
        var lost = await session.CommitAsync(session.Begin(Point).Set(Score, 8));
        Assert.Equal(SaveStatus.OutcomeUnknown, lost.Status);
        Assert.True((await session.ResolveCommitAsync(lost.CommitId)).Succeeded);
        string proof = Path.Combine(Folder, "verified");
        byte[] verified = File.ReadAllBytes(proof);
        File.WriteAllText(Block(8), "bad");
        var option = store.InspectRecovery("p").First(o => o.Image.CommitId == good);
        lose = loseRestore;
        var result = store.RestoreConfirmed(option);
        if (loseRestore.HasValue)
        {
            Assert.Equal(SaveStatus.OutcomeUnknown, result.Status);
            Assert.Equal(0, store.Collect("p"));
            result = store.ResolveCommit("p", result.CommitId);
        }
        Assert.True(result.Succeeded);
        string archived = Path.Combine(Directory.GetDirectories(Folder, "damage-*").Single(), "verified-" + lost.CommitId.ToString("N"));
        Assert.Equal(verified, File.ReadAllBytes(archived));
        var limited = new FileSaveStore(_root, policy: new StoragePolicy(maximumBytes: 24000));
        var next = (await ProfileSession.OpenProfileAsync(limited, Registry, "p")).Session!;
        Assert.Equal(7, next.Read(Point, Score));
        for (int n = 9; n <= 50; n++)
        {
            Assert.True((await next.CommitAsync(next.Begin(Point).Set(Score, n))).Succeeded);
            if (n == 20)
            { Assert.True(limited.Collect("p") >= 0); }
        }
        Assert.Equal(SaveStatus.Success, limited.LastMaintenanceStatus);
        Assert.Equal(50, (await ProfileSession.OpenProfileAsync(limited, Registry, "p")).Session!.Read(Point, Score));
        Assert.Equal(SaveStatus.OutcomeUnknown, limited.ResolveCommit("p", lost.CommitId).Status);
        var reused = new ProfileImage("p", lost.CommitId, next.Image.CommitId, next.Image.Revision + 1, next.Image.Blocks);
        Assert.Equal(SaveStatus.Conflict, limited.Publish(reused, Durability.Normal, default).Status);
        Assert.Equal(verified, File.ReadAllBytes(archived));
        File.WriteAllText(archived, "damaged archive");
        Assert.True((await next.CommitAsync(next.Begin(Point).Set(Score, 51))).Succeeded);
        Assert.Equal(SaveStatus.OutcomeUnknown, limited.ResolveCommit("p", lost.CommitId).Status);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void InterruptedCreationCanChangeItsPayloadWithoutRemovingUnrelatedFiles(bool collect)
    {
        var policy = new StoragePolicy(maximumBytes: 1572864);
        var first = new FileSaveStore(_root, stage =>
        {
            if (stage == PublishStage.BlocksWritten)
            { throw new IOException(); }
        }, policy: policy);
        var data = new byte[1048576];
        ProfileImage Payload() => new("p", Guid.NewGuid(), Guid.Empty, 1,
            new System.Collections.Generic.Dictionary<string, SaveBlock> { ["shared/data"] = new SaveBlock(1, data) });
        Assert.Equal(SaveStatus.Unavailable, first.Publish(Payload(), Durability.Normal, default).Status);
        var other = Path.Combine(Folder, new string('A', 64));
        File.WriteAllText(other, "unrelated");
        var store = new FileSaveStore(_root, policy: policy);
        if (collect)
        { Assert.True(store.Collect("p") >= data.Length); }
        data[0] = 1;
        var changed = Payload();
        Assert.True(store.Publish(changed, Durability.Normal, default).Succeeded);
        Assert.Equal(changed.CommitId, store.Read("p").CommitId);
        Assert.Equal("unrelated", File.ReadAllText(other));
    }

    [Fact]
    public void RejectedLargerRetryAndAnotherInterruptionKeepTheOriginalReferenceList()
    {
        var policy = new StoragePolicy(maximumBytes: 1572864);
        var fault = new FileSaveStore(_root, stage =>
        {
            if (stage == PublishStage.BlocksWritten)
            { throw new IOException(); }
        }, policy: policy);
        var store = new FileSaveStore(_root, policy: policy);
        var data = new byte[1048576];
        var blocks = new System.Collections.Generic.Dictionary<string, SaveBlock> { ["shared/a"] = new SaveBlock(1, data) };
        ProfileImage Image() => new("p", Guid.NewGuid(), Guid.Empty, 1, blocks);
        Assert.Equal(SaveStatus.Unavailable, fault.Publish(Image(), Durability.Normal, default).Status);
        data[0] = 1;
        blocks["shared/b"] = new SaveBlock(1, data);
        Assert.Equal(SaveStatus.InsufficientSpace, store.Publish(Image(), Durability.Normal, default).Status);
        blocks.Remove("shared/a");
        Assert.Equal(SaveStatus.Unavailable, fault.Publish(Image(), Durability.Normal, default).Status);
        Assert.True(store.Publish(Image(), Durability.Normal, default).Succeeded);
        Assert.Equal(data, store.Read("p").Image!.Blocks["shared/b"].CopyBytes());
    }

    [Fact]
    public async Task RestoreReusesExistingBlocksButStillBudgetsAnIndependentBackup()
    {
        var files = new FileSaveStore(_root);
        var big = new SaveModule<byte[]>("large", 1, SaveScope.Point, b => b, b => b, b => b.Length == 1048576);
        var session = (await ProfileSession.CreateProfileAsync(files, new SaveRegistry(big), "p")).Session!;
        var data = new byte[1048576];
        Assert.True((await session.CommitAsync(session.Begin(Point).Set(big, data))).Succeeded);
        var old = session.Image.CommitId;
        data[0] = 1;
        Assert.True((await session.CommitAsync(session.Begin(Point).Set(big, data))).Succeeded);
        var target = files.InspectRecovery("p").Single(o => o.Image.CommitId == old);
        var shortfall = new FileSaveStore(_root, policy: new StoragePolicy(maximumBytes: 3000000));
        Assert.Equal(SaveStatus.InsufficientSpace, shortfall.RestoreConfirmed(target).Status);
        var limited = new FileSaveStore(_root, policy: new StoragePolicy(maximumBytes: 3670016));
        Assert.True(limited.RestoreConfirmed(target).Succeeded);
        Assert.Equal(0, limited.Read("p").Image!.Blocks[big.Key(Point)].CopyBytes()[0]);
        Assert.Contains(limited.InspectRecovery("p"), o => o.Independent && o.Image.CommitId == session.Image.CommitId);
    }

    private string Folder => Path.Combine(_root, "profile-p");

    [Theory]
    [InlineData(PublishStage.BlocksWritten)]
    [InlineData(PublishStage.BeforePublish)]
    public async Task InterruptedFirstCreationCanBeRetriedWithoutAdoptingAnUnpublishedCandidate(PublishStage stop)
    {
        var fault = new FileSaveStore(_root, stage =>
        {
            if (stage == stop)
            {
                throw new IOException();
            }
        });
        Assert.Equal(SaveStatus.Unavailable, (await ProfileSession.CreateProfileAsync(fault, Registry, "p")).Status);
        var store = new FileSaveStore(_root);
        Assert.Equal(SaveStatus.NotFound, store.Read("p").Status);
        Assert.Empty(store.InspectRecovery("p"));
        Assert.Equal(SaveStatus.Success, (await ProfileSession.CreateProfileAsync(store, Registry, "p")).Status);
        Assert.False(File.Exists(Path.Combine(Folder, "creating")));
        File.Delete(Path.Combine(Folder, "head-1"));
        Assert.Equal(SaveStatus.Corrupt, store.Read("p").Status);
    }

    private async Task<ProfileSession> WriteScores(FileSaveStore store, params int[] scores)
    {
        ProfileSession session = (await ProfileSession.CreateProfileAsync(store, Registry, "p")).Session!;
        foreach (int score in scores)
        {
            Assert.True((await session.CommitAsync(session.Begin(Point).Set(Score, score))).Succeeded);
        }
        return session;
    }

    private string Block(int score) =>
        Path.Combine(Folder, Convert.ToHexString(SHA256.HashData(Score.Encode(score).CopyBytes())));

    [Fact]
    public void InterruptedFirstMegabyteReusesVerifiedBlocksUnderOriginalBudget()
    {
        var policy = new StoragePolicy(maximumBytes: 1572864);
        var first = new FileSaveStore(_root, stage =>
        {
            if (stage == PublishStage.BlocksWritten)
            { throw new IOException(); }
        }, policy: policy);
        var raw = new ProfileImage("p", Guid.NewGuid(), Guid.Empty, 1,
            new System.Collections.Generic.Dictionary<string, SaveBlock> { ["shared/data"] = new SaveBlock(1, new byte[1048576]) });
        Assert.Equal(SaveStatus.Unavailable, first.Publish(raw, Durability.Normal, default).Status);
        var store = new FileSaveStore(_root, policy: policy);
        Assert.Equal(SaveStatus.NotFound, store.Read("p").Status);
        Assert.True(store.Publish(raw, Durability.Normal, default).Succeeded);
        Assert.Equal(raw.CommitId, store.Read("p").CommitId);
        Assert.True(store.WrittenBytes < 4096);
    }

    [Fact]
    public async Task UnexpectedCaseCannotBypassThePendingReceipt()
    {
        var store = new FileSaveStore(_root);
        var session = await WriteScores(store, 7);
        var failed = new FileSaveStore(_root, stage =>
        {
            if (stage == PublishStage.Published)
            { throw new IOException(); }
        });
        var next = session.Image.Next(session.Image.Blocks);
        Assert.Equal(SaveStatus.OutcomeUnknown, failed.Publish(next, Durability.Normal, default).Status);
        string temporary = Path.Combine(Folder, "moving");
        File.Move(Path.Combine(Folder, "pending"), temporary);
        File.Move(temporary, Path.Combine(Folder, "PENDING"));
        Assert.Throws<InvalidDataException>(() => store.PendingCommit("p"));
        Assert.Equal(SaveStatus.Corrupt, store.Read("p").Status);
        Assert.Equal(SaveStatus.Corrupt, store.Publish(next.Next(next.Blocks), Durability.Normal, default).Status);
        Assert.Throws<InvalidDataException>(() => store.Collect("p"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MisplacedHeadCannotBeOverwritten(bool pair)
    {
        var store = new FileSaveStore(_root);
        var session = await WriteScores(store, pair ? new[] { 7, 8 } : Array.Empty<int>());
        var zero = Path.Combine(Folder, "head-0");
        var one = Path.Combine(Folder, "head-1");
        File.Move(one, one + ".swap");
        if (pair)
        { File.Move(zero, one); }
        File.Move(one + ".swap", zero);
        Assert.Equal(SaveStatus.Corrupt, store.Read("p").Status);
        Assert.Equal(SaveStatus.Corrupt, (await session.CommitAsync(session.Begin(Point).Set(Score, 9))).Status);
    }

    [Fact]
    public async Task DivergentHeadsBlockNormalAccessButBothSourcesCanBeInspected()
    {
        var store = new FileSaveStore(_root);
        var left = await WriteScores(store, 7, 8, 9);
        var other = Path.Combine(_root, "other");
        var right = await WriteScores(new FileSaveStore(other), 11, 22);
        foreach (string file in Directory.GetFiles(Path.Combine(other, "profile-p")))
        {
            string name = Path.GetFileName(file);
            if (name == "head-1" || name.Length == 64)
            { File.Copy(file, Path.Combine(Folder, name), true); }
        }
        Assert.Equal(SaveStatus.Corrupt, store.Read("p").Status);
        Assert.Equal(SaveStatus.Corrupt, (await left.CommitAsync(left.Begin(Point).Set(Score, 10))).Status);
        Assert.Throws<InvalidDataException>(() => store.Collect("p"));
        var sources = store.InspectRecovery("p");
        Assert.Contains(sources, o => o.Image.CommitId == left.Image.CommitId);
        var chosen = sources.Single(o => o.Image.CommitId == right.Image.CommitId);
        Assert.True(store.RestoreConfirmed(chosen).Succeeded);
        Assert.Equal(22, Score.Decode(store.Read("p").Image!.Blocks[Score.Key(Point)]));
    }

    [Theory]
    [InlineData("@continue")]
    [InlineData("@display")]
    [InlineData("@awards/first")]
    [InlineData("points/run/auto/@summary")]
    [InlineData("points/run/auto/@updated")]
    [InlineData("trash/1/points/run/auto/@created")]
    public async Task FutureMetadataCannotBeSilentlyRewritten(string key)
    {
        var store = new FileSaveStore(_root);
        var session = await WriteScores(store, 7);
        var blocks = session.Image.Blocks.ToDictionary(p => p.Key, p => p.Value);
        blocks[key] = new SaveBlock(2, new byte[] { 9 });
        var future = session.Image.Next(blocks);
        Assert.True(store.Publish(future, Durability.Normal, default).Succeeded);
        Assert.Equal(SaveStatus.Incompatible, (await ProfileSession.OpenProfileAsync(store, Registry, "p")).Status);
        Assert.Equal(SaveStatus.Conflict, (await session.CommitAsync(session.Begin(Point).Set(Score, 8))).Status);
        Assert.Equal(future.CommitId, store.Read("p").CommitId);
        var previous = store.InspectRecovery("p").First(o => o.Image.CommitId == session.Image.CommitId);
        Assert.Equal(SaveStatus.Incompatible, (await store.RestoreConfirmedAsync(previous, Registry, new MigrationPlan())).Status);
        Assert.Equal(2, store.Read("p").Image!.Blocks[key].Version);
    }

    [Fact]
    public async Task RecoveryAppliesCurrentGameRulesEvenWhenNothingMigrates()
    {
        var store = new FileSaveStore(_root);
        var session = await WriteScores(store, 12);
        store.CreateBackup("p");
        Assert.True((await session.CommitAsync(session.Begin(Point).Set(Score, 7))).Succeeded);
        var option = store.InspectRecovery("p").Single(x => x.Independent);
        var rules = new SaveRegistry(1, image => !image.Blocks.TryGetValue(Score.Key(Point), out var block) || Score.Decode(block) <= 10, Score);
        var plan = new MigrationPlan();
        Assert.True(rules.CanOpen(option.Image));
        Assert.Equal(SaveStatus.Incompatible, await option.PreviewAsync(rules, plan));
        Assert.Equal(SaveStatus.Incompatible, (await store.RestoreConfirmedAsync(option, rules, plan)).Status);
        Assert.Equal(session.Image.CommitId, store.Read("p").CommitId);
        Assert.Equal(7, Score.Decode(store.Read("p").Image!.Blocks[Score.Key(Point)]));
        Assert.Equal(SaveStatus.Success, await option.PreviewAsync(Registry, plan));
        Assert.True((await session.CommitAsync(session.Begin(Point).Set(Score, 8))).Succeeded);
        Assert.Equal(SaveStatus.Conflict, (await store.RestoreConfirmedAsync(option, Registry, plan)).Status);
    }

    [Fact]
    public async Task PreferVerifiedFirstSaveOverEmptyInitialization()
    {
        var store = new FileSaveStore(_root);
        var session = await WriteScores(store, 7);
        store.CreateBackup("p");
        File.WriteAllText(Path.Combine(Folder, "head-0"), "bad");
        var first = store.InspectRecovery("p")[0];
        Assert.True(first.Independent);
        Assert.Equal(session.Image.CommitId, first.Image.CommitId);
        Assert.Equal("run/auto", Assert.Single(first.Points));
        Assert.Equal(SaveStatus.Incompatible, await first.PreviewAsync(Registry, new MigrationPlan(validate: _ => false)));
        Assert.Equal(SaveStatus.Success, await first.PreviewAsync(Registry, new MigrationPlan()));
        Assert.True((await store.RestoreConfirmedAsync(first, Registry, new MigrationPlan())).Succeeded);
        Assert.Equal(7, Score.Decode(store.Read("p").Image!.Blocks[Score.Key(Point)]));
    }

    [Fact]
    public async Task EmptyInitializationDoesNotMigrateAndPreferencesAreRecoverable()
    {
        var store = new FileSaveStore(_root);
        var pref = SaveModule<int>.Json("lang", 1, SaveScope.Preference, i => i > 0);
        var registry = new SaveRegistry(2, pref);
        var session = (await ProfileSession.CreateProfileAsync(store, registry, "p")).Session!;
        Assert.False((await new MigrationPlan(2).PrepareProfileAsync(session)).Candidate!.Migrated);
        Assert.True((await session.CommitAsync(session.Begin(Point).Set(pref, 1))).Succeeded);
        var candidate = store.InspectRecovery("p")[0];
        Assert.False(candidate.Empty);
        Assert.Single(candidate.Preferences);
        Assert.Empty(candidate.Points);
    }

    [Fact]
    public async Task PreviewSharesCompensationAcrossPointsButNeverWritesTheSource()
    {
        var store = new FileSaveStore(_root);
        var session = await WriteScores(store, 7);
        await session.CommitAsync(session.Begin(new SavePoint("run", "b")).Set(Score, 8));
        var wallet = SaveModule<int>.Json("wallet", 1, SaveScope.Shared, i => i <= 15);
        var plan = new MigrationPlan(2).KeepProfile(1).Restructure(1, d =>
            d.CompensateOnce("gift-" + d.Get(Score), w => w.Set(wallet, w.Has(wallet) ? w.Get(wallet) + 10 : 10)));
        var option = store.InspectRecovery("p")[0];
        Assert.Equal(SaveStatus.Invalid, await option.PreviewAsync(new SaveRegistry(2, Score, wallet), plan));
        Assert.Equal(session.Image.CommitId, store.Read("p").CommitId);
    }

    [Fact]
    public async Task IndependentBackupCanRescueLivePointsWhenBothHeadsAndRecycleDataAreDamaged()
    {
        var store = new FileSaveStore(_root);
        var session = await WriteScores(store, 7);
        var other = new SavePoint("run", "retired");
        await session.CommitAsync(session.Begin(other).Set(Score, 26));
        await session.CommitAsync(session.Begin(other).Recycle(DateTimeOffset.UtcNow));
        store.CreateBackup("p");
        string folder = Directory.GetDirectories(Folder, "backup-*").Single();
        File.WriteAllText(Path.Combine(folder, Path.GetFileName(Block(26))), "bad");
        foreach (string head in Directory.GetFiles(Folder, "head-*"))
        { File.WriteAllText(head, "bad"); }
        var option = Assert.Single(store.InspectRecovery("p"));
        Assert.True(option.Independent && option.CopyOnly);
        Assert.NotEmpty(option.OmittedKeys);
        Assert.All(option.OmittedKeys, key => Assert.StartsWith("trash/", key));
        Assert.Equal(SaveStatus.Incompatible, (await store.RestoreConfirmedAsync(option, Registry, new MigrationPlan())).Status);
        string destination = FileSaveStore.RescuePrefix("p") + Guid.NewGuid().ToString("N");
        Assert.NotEqual(FileSaveStore.RescuePrefix("q"), FileSaveStore.RescuePrefix("p"));
        var reject = new SaveRegistry(1, image => image.ProfileId != destination, Score);
        Assert.Equal(SaveStatus.Incompatible, (await store.RescueConfirmedAsync(option, destination, reject, new MigrationPlan())).Status);
        Assert.True((await store.RescueConfirmedAsync(option, destination, Registry, new MigrationPlan())).Succeeded);
        Assert.Equal(SaveStatus.Conflict, (await store.RescueConfirmedAsync(option, destination, Registry, new MigrationPlan())).Status);
        Assert.Equal(7, (await ProfileSession.OpenProfileAsync(store, Registry, destination)).Session!.Read(Point, Score));
        Assert.Equal(SaveStatus.Corrupt, store.Read("p").Status);
        File.WriteAllText(Path.Combine(folder, Path.GetFileName(Block(7))), "bad");
        Assert.Equal(SaveStatus.Conflict, (await store.RescueConfirmedAsync(option, "stale", Registry, new MigrationPlan())).Status);
        Assert.Empty(store.InspectRecovery("p"));
    }

    [Fact]
    public async Task DamagedTrashAllowsOnlyAnExplicitCopyOfVerifiedLiveData()
    {
        var store = new FileSaveStore(_root);
        var session = await WriteScores(store, 7);
        for (int i = 1; i < 8; i++)
        {
            await session.CommitAsync(session.Begin(new SavePoint("run", "p" + i)).Set(Score, 100 + i));
        }
        await session.CommitAsync(session.Begin(Point).Recycle(DateTimeOffset.UtcNow));
        File.WriteAllText(Block(7), "damaged");
        Assert.Equal(SaveStatus.Corrupt, store.Read("p").Status);
        var option = store.InspectRecovery("p")[0];
        Assert.True(option.CopyOnly);
        Assert.NotEmpty(option.OmittedKeys);
        Assert.Equal(7, option.Points.Count);
        Assert.Equal(SaveStatus.Incompatible, store.RestoreConfirmed(option).Status);
        Assert.Equal(SaveStatus.Incompatible, store.RescueConfirmed(option, "copy", _ => false).Status);
        Assert.True(store.RescueConfirmed(option, "copy", Registry.CanOpen).Succeeded);
        Assert.Equal(SaveStatus.Conflict, store.RescueConfirmed(option, "copy", Registry.CanOpen).Status);
        Assert.Equal(7, (await ProfileSession.OpenProfileAsync(store, Registry, "copy")).Session!.ListPoints().Count);
        Assert.Equal("damaged", File.ReadAllText(Block(7)));
        Assert.Equal(SaveStatus.Corrupt, store.Read("p").Status);
    }

    [Fact]
    public async Task SharedBodyDamageDoesNotHideAnIntactGrandparent()
    {
        var store = new FileSaveStore(_root);
        ProfileSession session = await WriteScores(store, 7, 8, 8);
        store.Collect("p");
        File.WriteAllText(Block(8), "bad");
        Assert.Equal(SaveStatus.Corrupt, store.Read("p").Status);
        Assert.Equal(SaveStatus.Corrupt, (await session.CommitAsync(session.Begin(Point).Set(Score, 9))).Status);
        RecoveryOption previous = Assert.Single(store.InspectRecovery("p"));
        Assert.Equal(2, previous.Image.Revision);
        Assert.Equal(SaveStatus.Incompatible, store.RestoreConfirmed(previous, _ => false).Status);
        Assert.Equal(SaveStatus.Corrupt, store.Read("p").Status);
        Assert.True(store.RestoreConfirmed(previous).Succeeded);
        Assert.Equal(7, Score.Decode(store.Read("p").Image!.Blocks[Score.Key(Point)]));
        Assert.Single(Directory.GetDirectories(Folder, "damage-*"));
    }

    [Fact]
    public async Task DamageToOnlyThePreviousBodyDoesNotPreventUsingTheLatestRevision()
    {
        var store = new FileSaveStore(_root);
        ProfileSession session = await WriteScores(store, 7, 8);
        File.Delete(Block(7));
        Assert.Equal(session.Image.CommitId, store.Read("p").CommitId);
        Assert.Equal(8, Score.Decode(store.Read("p").Image!.Blocks[Score.Key(Point)]));
        Assert.True((await session.CommitAsync(session.Begin(Point).Set(Score, 9))).Succeeded);
        Assert.DoesNotContain(store.InspectRecovery("p"), x => x.Image.Revision == 2);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MatchingBrokenHeadsDoNotAuthorizeCrossRootOrChangedBackupRestore(bool removeHeads)
    {
        var left = new FileSaveStore(Path.Combine(_root, "left"));
        var right = new FileSaveStore(Path.Combine(_root, "right"));
        await WriteScores(left, 7);
        await WriteScores(right, 99);
        left.CreateBackup("p");
        right.CreateBackup("p");
        string target = Path.Combine(_root, "right", "profile-p");
        foreach (string side in new[] { "left", "right" })
        {
            foreach (string head in Directory.GetFiles(Path.Combine(_root, side, "profile-p"), "head-*"))
            {
                if (removeHeads)
                {
                    File.Delete(head);
                }
                else
                {
                    File.WriteAllBytes(head, Array.Empty<byte>());
                }
            }
        }
        RecoveryOption foreign = Assert.Single(left.InspectRecovery("p"));
        Assert.Equal(SaveStatus.Conflict, right.RestoreConfirmed(foreign).Status);
        RecoveryOption local = Assert.Single(right.InspectRecovery("p"));
        Assert.Equal(99, Score.Decode(local.Image.Blocks[Score.Key(Point)]));
        string backup = Directory.GetDirectories(target, "backup-*").Single();
        File.Delete(Path.Combine(backup, "head-0"));
        Assert.Equal(SaveStatus.Conflict, right.RestoreConfirmed(local).Status);
        Assert.Equal(SaveStatus.Corrupt, right.Read("p").Status);
        Assert.Empty(Directory.GetDirectories(target, "damage-*"));
    }
}
