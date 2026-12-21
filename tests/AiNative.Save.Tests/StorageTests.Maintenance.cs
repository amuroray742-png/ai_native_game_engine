using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using AiNative.Save.Storage;
using Xunit;

namespace AiNative.Save.Tests;

public sealed partial class StorageTests
{
    [Fact]
    public async Task HundredCommitsAutomaticallyKeepExactlyThreeRevisionsAndCountWritesBeyondLiveBytes()
    {
        var store = new FileSaveStore(_root);
        await WriteScores(store, Enumerable.Range(1, 100).ToArray());
        Assert.Equal(SaveStatus.Success, store.LastMaintenanceStatus);
        Assert.Equal(new long[] { 101, 100, 99 }, store.InspectRecovery("p").Select(x => x.Image.Revision));
        Assert.False(File.Exists(Block(97)));
        foreach (int value in new[] { 98, 99, 100 })
        {
            Assert.True(File.Exists(Block(value)));
        }
        // Three manifests plus exactly their distinct payloads, including shared timestamps.
        int referenced = store.InspectRecovery("p").SelectMany(option => option.Image.Blocks.Values)
            .Select(block => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(block.CopyBytes())))
            .Distinct().Count();
        Assert.Equal(3 + referenced, Directory.EnumerateFiles(Folder).Count(f => Path.GetFileName(f).Length == 64));
        Assert.True(store.WrittenBytes > Directory.EnumerateFiles(Folder).Sum(path => new FileInfo(path).Length));
        Assert.Equal(0, store.Collect("p"));
    }

    [Fact]
    public async Task IntervalDoesNotExposeAFourthGenerationAndPressureReclaimsBeforeRetry()
    {
        bool pressure = false;
        var store = new FileSaveStore(_root, availableBytes: _ => pressure && File.Exists(Block(1)) ? 0 : long.MaxValue,
            policy: new StoragePolicy(maintenanceInterval: 20));
        ProfileSession session = await WriteScores(store, 1, 2, 3, 4);
        Assert.True(File.Exists(Block(1)));
        Assert.Equal(new long[] { 5, 4, 3 }, store.InspectRecovery("p").Select(x => x.Image.Revision));
        pressure = true;
        Assert.True((await session.CommitAsync(session.Begin(Point).Set(Score, 5))).Succeeded);
        Assert.Equal(SaveStatus.Success, store.LastMaintenanceStatus);
        Assert.False(File.Exists(Block(1)));
        Assert.Equal(5, session.Read(Point, Score));
    }

    [Fact]
    public async Task BackupAndProfileBudgetsRejectGrowthWithoutDroppingTheOriginal()
    {
        var store = new FileSaveStore(_root);
        ProfileSession current = await WriteScores(store, 7);
        var limited = new FileSaveStore(_root, policy: new StoragePolicy(backupBytes: 0));
        Assert.Throws<IOException>(() => limited.CreateBackup("p"));
        ProfileImage upgrade = current.Image.Next(current.Image.Blocks, backup: true);
        Assert.Equal(SaveStatus.InsufficientSpace, limited.Publish(upgrade, Durability.Normal, default).Status);
        Assert.Empty(Directory.EnumerateDirectories(Folder, "backup-*"));
        store.CreateBackup("p");
        Assert.True(limited.Publish(upgrade, Durability.Normal, default).Succeeded);
        var limitedProfile = new FileSaveStore(_root, policy: new StoragePolicy(maximumBytes: 1));
        var reserved = new FileSaveStore(_root, availableBytes: _ => 10000, policy: new StoragePolicy(reserveBytes: 9999));
        foreach (FileSaveStore constrained in new[] { limitedProfile, reserved })
        {
            Assert.Equal(SaveStatus.InsufficientSpace,
                constrained.Publish(upgrade.Next(upgrade.Blocks), Durability.Normal, default).Status);
            RecoveryOption option = Assert.Single(constrained.InspectRecovery("p"), x => x.Independent);
            Assert.Equal(SaveStatus.InsufficientSpace, constrained.RestoreConfirmed(option).Status);
            Assert.Equal(upgrade.CommitId, constrained.Read("p").CommitId);
            Assert.Empty(Directory.EnumerateDirectories(Folder, "damage-*"));
        }
    }

    [Fact]
    public async Task ExpiredBackupRotationPreservesPromotedUpgradeSourcesAndOtherPoints()
    {
        DateTimeOffset now = DateTimeOffset.UnixEpoch;
        var store = new FileSaveStore(_root, policy: new StoragePolicy(1, backupRetention: TimeSpan.FromDays(1)),
            utcNow: () => now);
        ProfileSession session = await WriteScores(store, 1);
        var manual = new SavePoint("run", "manual");
        Assert.True((await session.CommitAsync(session.Begin(manual).Set(Score, 12))).Succeeded);
        store.CreateBackup("p");
        Assert.True((await session.CommitAsync(session.Begin(Point).Set(Score, 2))).Succeeded);
        store.CreateBackup("p");
        Guid protectedId = session.Image.CommitId;
        ProfileImage upgrade = session.Image.Next(session.Image.Blocks, backup: true);
        Assert.True(store.Publish(upgrade, Durability.Normal, default).Succeeded);
        Assert.Equal(2, Directory.GetDirectories(Folder, "backup-*").Length);
        now = now.AddDays(1);
        ProfileSession reopened = (await ProfileSession.OpenProfileAsync(store, Registry, "p")).Session!;
        Assert.True((await reopened.CommitAsync(reopened.Begin(Point).Set(Score, 3))).Succeeded);
        RecoveryOption retained = Assert.Single(store.InspectRecovery("p"), x => x.Independent);
        Assert.Equal(protectedId, retained.Image.CommitId);
        Assert.Equal(12, reopened.Read(manual, Score));
        Assert.Equal(3, reopened.Read(Point, Score));
    }

    [Fact]
    public async Task CollectionPreservesLiveObjectsWithCaseInsensitiveNames()
    {
        var store = new FileSaveStore(_root);
        await WriteScores(store, 7, 8, 9);
        string original = Block(9);
        string lower = Path.Combine(Folder, Path.GetFileName(original).ToLowerInvariant());
        File.Move(original, original + ".temp");
        File.Move(original + ".temp", lower);
        if (!File.Exists(original))
        {
            // On case-sensitive volumes the original reference really is missing.
            Assert.Equal(SaveStatus.Corrupt, store.Read("p").Status);
            Assert.ThrowsAny<IOException>(() => store.Collect("p"));
            Assert.True(File.Exists(lower));
            return;
        }
        Assert.True(store.Read("p").Succeeded);
        store.Collect("p");
        var read = store.Read("p");
        Assert.Equal(SaveStatus.Success, read.Status);
        Assert.Equal(9, Score.Decode(read.Image!.Blocks[Score.Key(Point)]));
    }

    [Fact]
    public async Task RepeatedBackupExtendsExpiryAndNeverShortensPermanentProtection()
    {
        DateTimeOffset now = DateTimeOffset.UnixEpoch;
        var store = new FileSaveStore(_root, policy: new StoragePolicy(backupRetention: TimeSpan.FromDays(1)),
            utcNow: () => now);
        await WriteScores(store, 7);
        store.CreateBackup("p");
        now = now.AddDays(2);
        store.CreateBackup("p");
        store.Collect("p");
        Assert.Single(store.InspectRecovery("p"), option => option.Independent);
        now = now.AddDays(1);
        store.Collect("p");
        Assert.DoesNotContain(store.InspectRecovery("p"), option => option.Independent);
        store.CreateBackup("p");
        new FileSaveStore(_root).CreateBackup("p");
        store.CreateBackup("p");
        now = now.AddDays(2);
        store.Collect("p");
        Assert.Single(store.InspectRecovery("p"), option => option.Independent);
    }

    [Fact]
    public async Task HeldLeaseOrDamagedEvidenceProtectsObjectsAndDoesNotUndoANewCommit()
    {
        var store = new FileSaveStore(_root, policy: new StoragePolicy(1));
        ProfileSession session = await WriteScores(store, 1, 2, 3);
        using (var lease = File.Open(Path.Combine(Folder, "lease"), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Assert.Throws<IOException>(() => store.Collect("p"));
            Assert.Equal(SaveStatus.Unavailable, store.LastMaintenanceStatus);
            Assert.True(File.Exists(Block(1)));
        }
        File.WriteAllText(Block(2), "bad");
        SaveResult result = await session.CommitAsync(session.Begin(Point).Set(Score, 4));
        Assert.True(result.Succeeded);
        Assert.Equal(SaveStatus.Corrupt, store.LastMaintenanceStatus);
        Assert.True(File.Exists(Block(1)));
        Assert.Equal(result.CommitId, store.Read("p").CommitId);
        Assert.True((await session.CommitAsync(session.Begin(Point).Set(Score, 5))).Succeeded);
        Assert.Equal(SaveStatus.Success, store.LastMaintenanceStatus);
        Assert.False(File.Exists(Block(1)));
    }

    [Fact]
    public void MaintenanceRechecksSharedContentAfterPublicationAndOnEveryCollection()
    {
        bool damage = false;
        var store = new FileSaveStore(_root, stage =>
        {
            if (damage && stage == PublishStage.Published)
            { File.WriteAllText(Block(7), "bad"); }
        }, policy: new StoragePolicy(1));
        var first = new ProfileImage("p", Guid.NewGuid(), Guid.Empty, 1, new Dictionary<string, SaveBlock>
        {
            ["shared/a"] = Score.Encode(7),
            ["shared/b"] = Score.Encode(7)
        });
        Assert.True(store.Publish(first, Durability.Normal, default).Succeeded);
        string orphan = Path.Combine(Folder, Guid.NewGuid().ToString("N") + ".tmp");
        File.WriteAllText(orphan, "interrupted");
        damage = true;
        var next = first.Next(first.Blocks);
        Assert.True(store.Publish(next, Durability.Normal, default).Succeeded);
        Assert.Equal(SaveStatus.Corrupt, store.LastMaintenanceStatus);
        Assert.True(File.Exists(orphan));

        File.WriteAllBytes(Block(7), Score.Encode(7).CopyBytes());
        Assert.True(store.Collect("p") > 0);
        Assert.False(File.Exists(orphan));
        Assert.Equal(next.CommitId, store.Read("p").CommitId);
        File.WriteAllText(Block(7), "bad again");
        Assert.Throws<InvalidDataException>(() => store.Collect("p"));
        Assert.Equal(SaveStatus.Corrupt, store.LastMaintenanceStatus);
    }

    [Fact]
    public async Task FormerManifestRemainsVerifiedAsPayloadAfterLeavingHistory()
    {
        var store = new FileSaveStore(_root, policy: new StoragePolicy(1));
        var session = await WriteScores(store, 7);
        string hash = File.ReadAllText(Path.Combine(Folder, "head-0"))[..64];
        string path = Path.Combine(Folder, hash);
        byte[] payload = File.ReadAllBytes(path);
        var blocks = new Dictionary<string, SaveBlock> { ["shared/data"] = new SaveBlock(1, payload) };
        var image = session.Image;
        for (int i = 0; i < 3; i++)
        {
            image = image.Next(blocks);
            Assert.True(store.Publish(image, Durability.Normal, default).Succeeded);
            Assert.Equal(SaveStatus.Success, store.LastMaintenanceStatus);
        }

        Assert.False(File.Exists(Block(7)));
        Assert.Equal(payload, store.Read("p").Image!.Blocks["shared/data"].CopyBytes());
        File.WriteAllText(path, "bad");
        Assert.Throws<InvalidDataException>(() => store.Collect("p"));
        Assert.Equal(SaveStatus.Corrupt, store.LastMaintenanceStatus);
    }

    [Fact]
    public void CaseVariantOfAlreadyVerifiedHashCannotBypassValidation()
    {
        var store = new FileSaveStore(_root);
        var image = new ProfileImage("p", Guid.NewGuid(), Guid.Empty, 1, new Dictionary<string, SaveBlock>
        {
            ["shared/a"] = Score.Encode(7),
            ["shared/b"] = Score.Encode(7)
        });
        Assert.True(store.Publish(image, Durability.Normal, default).Succeeded);

        // Only the second reference differs. The manifest and head themselves have valid digests.
        string head = Path.Combine(Folder, "head-1");
        string original = Path.Combine(Folder, File.ReadAllText(head)[..64]);
        var manifest = JsonNode.Parse(File.ReadAllBytes(original))!;
        manifest["blocks"]!["shared/b"]!["hash"] = Path.GetFileName(Block(7)).ToLowerInvariant();
        byte[] changed = Encoding.UTF8.GetBytes(manifest.ToJsonString());
        string hash = Convert.ToHexString(SHA256.HashData(changed));
        File.WriteAllBytes(Path.Combine(Folder, hash), changed);
        File.WriteAllText(head, hash + Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(hash))));

        Assert.Equal(SaveStatus.Corrupt, store.Read("p").Status);
        Exception? error = Record.Exception(() => store.Collect("p"));
        Assert.True(error is InvalidDataException or FileNotFoundException);
        Assert.Equal(SaveStatus.Corrupt, store.LastMaintenanceStatus);
        Assert.True(File.Exists(original));
    }

    [Fact]
    public async Task PendingCommitProtectsExpiredBackupsAndUnpublishedCandidates()
    {
        bool lost = false;
        DateTimeOffset now = DateTimeOffset.UnixEpoch;
        var store = new FileSaveStore(_root, stage =>
        {
            if (lost && stage == PublishStage.Published)
            {
                throw new IOException("Lost receipt");
            }
        }, policy: new StoragePolicy(1, backupRetention: TimeSpan.FromDays(1)), utcNow: () => now);
        ProfileSession session = await WriteScores(store, 7);
        store.CreateBackup("p");
        string obsolete = Path.Combine(Folder, Guid.NewGuid().ToString("N") + ".tmp");
        File.WriteAllText(obsolete, "interrupted");
        now = now.AddDays(2);
        lost = true;
        SaveResult receipt = await session.CommitAsync(session.Begin(Point).Set(Score, 8));
        Assert.Equal(SaveStatus.OutcomeUnknown, receipt.Status);
        Assert.Equal(0, store.Collect("p"));
        Assert.Equal(SaveStatus.Busy, store.LastMaintenanceStatus);
        Assert.True(File.Exists(obsolete));
        Assert.Single(Directory.GetDirectories(Folder, "backup-*"));
        Assert.True((await session.ResolveCommitAsync(receipt.CommitId)).Succeeded);
        Assert.True(store.Collect("p") > 0);
        Assert.False(File.Exists(obsolete));
        Assert.Empty(Directory.GetDirectories(Folder, "backup-*"));
    }
}
