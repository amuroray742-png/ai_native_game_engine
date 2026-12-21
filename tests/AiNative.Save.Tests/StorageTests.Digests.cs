using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using AiNative.Save.Storage;
using Xunit;

namespace AiNative.Save.Tests;

public sealed partial class StorageTests
{
    [Fact]
    public void CompareBlockUsesOnlyTheSuppliedRangeAndRequiresTheSameVersion()
    {
        var block = new SaveBlock(2, new byte[] { 4, 9 });
        var buffer = new byte[] { 0, 4, 9, 0 };
        Assert.True(block.SameContent(2, buffer.AsSpan(1, 2)));
        Assert.False(block.SameContent(1, buffer.AsSpan(1, 2)));
        Assert.False(block.SameContent(2, buffer.AsSpan(1, 1)));
        Assert.False(block.SameContent(2, buffer.AsSpan(1, 3)));
        buffer[2] = 8;
        Assert.False(block.SameContent(2, buffer.AsSpan(1, 2)));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(131073)]
    public void ChangedParentLengthFailsBeforeAnyWrite(int length)
    {
        var first = new ProfileImage("p", Guid.NewGuid(), Guid.Empty, 1,
            new Dictionary<string, SaveBlock> { ["shared/score"] = Score.Encode(789) });
        Assert.True(new FileSaveStore(_root).Publish(first, Durability.Normal, default).Succeeded);
        using (var file = File.OpenWrite(Block(789)))
        { file.SetLength(length); }

        var writer = new FileSaveStore(_root, stage => Assert.Fail($"Unexpected stage {stage}"));
        Assert.Equal(SaveStatus.Corrupt, writer.Publish(first.Next(first.Blocks), Durability.Normal, default).Status);
        Assert.Equal(0, writer.WrittenBytes);
        Assert.False(File.Exists(Path.Combine(Folder, "head-0")));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(65535)]
    [InlineData(65536)]
    [InlineData(65537)]
    [InlineData(262151)]
    public void ContentAddressesMatchStandardSha256AndRecheckTheEntireFile(int length)
    {
        byte[] payload = new byte[length];
        new Random(125).NextBytes(payload);
        string hash = Convert.ToHexString(SHA256.HashData(payload));
        string path = Path.Combine(Folder, hash);
        var first = new ProfileImage("p", Guid.NewGuid(), Guid.Empty, 1, new Dictionary<string, SaveBlock>
        {
            ["shared/a"] = new SaveBlock(1, payload),
            ["shared/b"] = new SaveBlock(1, payload),
            ["shared/c"] = new SaveBlock(2, payload)
        });
        var store = new FileSaveStore(_root);
        Assert.True(store.Publish(first, Durability.Normal, default).Succeeded);
        Assert.Equal(payload, File.ReadAllBytes(path));
        var loaded = store.Read("p").Image!;
        Assert.Same(loaded.Blocks["shared/a"], loaded.Blocks["shared/b"]);
        Assert.NotSame(loaded.Blocks["shared/a"], loaded.Blocks["shared/c"]);
        foreach (var pair in first.Blocks)
        { Assert.True(pair.Value.SameContent(loaded.Blocks[pair.Key])); }

        // Tamper after parent verification. All three keys share the same physical file.
        var writer = new FileSaveStore(_root, stage =>
        {
            if (stage != PublishStage.BlocksWritten)
            { return; }
            if (length == 0)
            { File.WriteAllBytes(path, new byte[] { 1 }); }
            else
            {
                payload[^1] ^= 1;
                File.WriteAllBytes(path, payload);
            }
        });
        Assert.Equal(SaveStatus.Corrupt, writer.Publish(loaded.Next(loaded.Blocks), Durability.Normal, default).Status);
        Assert.False(File.Exists(Path.Combine(Folder, "head-0")));
        Assert.Equal(SaveStatus.Corrupt, store.Read("p").Status);
    }
}
