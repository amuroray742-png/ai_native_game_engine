using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using AiNative.Save.Storage;
using Xunit;

namespace AiNative.Save.Tests;

public sealed partial class StorageTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void IncrementalPublishChecksDroppedAndReusedBlocks(bool afterWrites)
    {
        var store = new FileSaveStore(_root);
        var first = new ProfileImage("p", Guid.NewGuid(), Guid.Empty, 1, new Dictionary<string, SaveBlock>
        {
            ["shared/kept"] = Score.Encode(7),
            ["shared/dropped"] = Score.Encode(8)
        });
        Assert.True(store.Publish(first, Durability.Normal, default).Succeeded);
        var candidate = first.Next(new Dictionary<string, SaveBlock>
        {
            ["shared/kept"] = Score.Encode(7),
            ["shared/new"] = Score.Encode(9)
        });

        // The old generation must be intact even if the candidate drops its damaged block.
        if (!afterWrites)
        {
            File.WriteAllBytes(Block(8), Score.Encode(6).CopyBytes());
        }
        bool reachedWrites = false;
        var writer = new FileSaveStore(_root, stage =>
        {
            if (stage == PublishStage.BlocksWritten)
            {
                reachedWrites = true;
                File.WriteAllBytes(Block(7), Score.Encode(6).CopyBytes());
            }
        });
        Assert.Equal(SaveStatus.Corrupt, writer.Publish(candidate, Durability.Normal, default).Status);
        Assert.Equal(afterWrites, reachedWrites);
        Assert.False(File.Exists(Path.Combine(Folder, "head-0")));
        Assert.Null(store.PendingCommit("p"));
    }

    [Fact]
    public void IncrementalPublishHonorsCancellationWhenEveryBlockIsReused()
    {
        var store = new FileSaveStore(_root);
        var first = new ProfileImage("p", Guid.NewGuid(), Guid.Empty, 1,
            new Dictionary<string, SaveBlock> { ["shared/score"] = Score.Encode(7) });
        Assert.True(store.Publish(first, Durability.Normal, default).Succeeded);

        using var cancellation = new CancellationTokenSource();
        var writer = new FileSaveStore(_root, stage => Assert.Fail($"Unexpected stage {stage}"), availableBytes: _ =>
        {
            cancellation.Cancel();
            return long.MaxValue;
        });
        var candidate = first.Next(first.Blocks);
        var result = writer.Publish(candidate, Durability.Normal, cancellation.Token);
        Assert.Equal(SaveStatus.Cancelled, result.Status);
        Assert.Equal(candidate.CommitId, result.CommitId);
        Assert.Equal(first.CommitId, store.Read("p").CommitId);
        Assert.Null(store.PendingCommit("p"));
        Assert.Equal(0, writer.WrittenBytes);
    }

    [Fact]
    public void IncrementalPublishPreservesIndependentKeysVersionsAndSpaceAccounting()
    {
        var store = new FileSaveStore(_root);
        var shared = Score.Encode(7);
        var first = new ProfileImage("p", Guid.NewGuid(), Guid.Empty, 1, new Dictionary<string, SaveBlock>
        {
            ["shared/a"] = shared,
            ["shared/b"] = shared,
            ["shared/c"] = shared
        });
        Assert.True(store.Publish(first, Durability.Normal, default).Succeeded);
        var blocks = new Dictionary<string, SaveBlock>
        {
            ["shared/a"] = Score.Encode(7),
            ["shared/b"] = Score.Encode(8),
            ["shared/c"] = new SaveBlock(2, shared.CopyBytes())
        };
        var next = first.Next(blocks);
        long budget = 4096 + blocks.Keys.Sum(k => 256 + 6 * k.Length) + blocks["shared/b"].Size;
        var limited = new FileSaveStore(_root, availableBytes: _ => budget);
        Assert.Equal(SaveStatus.InsufficientSpace, limited.Publish(next, Durability.Normal, default).Status);
        Assert.Equal(first.CommitId, store.Read("p").CommitId);
        budget += blocks["shared/c"].Size;
        Assert.True(limited.Publish(next, Durability.Normal, default).Succeeded);
        ProfileImage loaded = store.Read("p").Image!;
        Assert.Equal(next.CommitId, loaded.CommitId);
        foreach (var block in blocks)
        {
            Assert.True(loaded.Blocks[block.Key].SameContent(block.Value));
        }
    }
}
