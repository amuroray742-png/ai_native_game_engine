using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Threading.Tasks;
using AiNative.Save.Storage;
using Xunit;

namespace AiNative.Save.Tests;

public sealed class CatalogTests
{
    [Theory]
    [InlineData("points/@summary")]
    [InlineData("points/!/a/@summary")]
    public void InvalidSummaryIsIsolatedAsDataCorruption(string key)
    {
        var score = SaveModule<int>.Json("score", 1, SaveScope.Point, n => n >= 0);
        var metadata = new Dictionary<string, SaveBlock> { [key] = score.Encode(1) };
        Assert.Throws<InvalidDataException>(() => new ProfileSummary("p", SaveStatus.Success, Guid.NewGuid(), metadata));
    }

    [Fact]
    public async Task ListSummariesWithoutBodyAndRotateAndRecycleOnlyOneSlot()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var store = new FileSaveStore(root.FullName);
            var score = SaveModule<int>.Json("score", 1, SaveScope.Point, n => n >= 0);
            var profile = (await ProfileSession.CreateProfileAsync(store, new SaveRegistry(score), "p")).Session!;
            Assert.True((await profile.RenameAsync("玩家一")).Succeeded);
            var first = profile.NewSlot();
            var second = profile.NewSlot();
            Assert.NotEqual(first.Id, second.Id);
            Assert.NotEqual(first.SessionId, profile.SelectSlot(first.Id).SessionId);
            var manual = first.Point("manual");
            await profile.CommitAsync(profile.Begin(manual).Set(score, 9261).Describe("chapter"));
            for (int i = 0; i < 5; i++)
            {
                var auto = second.NextAuto();
                Assert.True((await profile.CommitAsync(profile.Begin(auto).Set(score, i).ContinueHere())).Succeeded);
            }
            Assert.Equal(3, second.Points.Count);
            var oldest = second.NextAuto();
            var protectedCopy = second.NextAuto(protect: oldest, preserveContinue: true);
            Assert.NotEqual(oldest.Id, protectedCopy.Id);
            Assert.NotEqual(profile.ContinuePoint!.Id, protectedCopy.Id);
            Assert.True((await second.RecycleAsync(DateTimeOffset.UtcNow)).Succeeded);
            Assert.Null(profile.ContinuePoint);
            Assert.Equal(9261, profile.Read(manual, score));
            string key = Convert.ToHexString(SHA256.HashData(score.Encode(9261).CopyBytes()));
            File.Delete(Path.Combine(root.FullName, "profile-p", key));
            var summary = Assert.Single(await store.ListProfilesAsync());
            Assert.Equal("玩家一", summary.DisplayName);
            var point = Assert.Single(summary.Points);
            Assert.Equal("chapter", point.Text);
            Assert.NotNull(point.CreatedUtc);
            Assert.Equal(point.CreatedUtc, point.UpdatedUtc);
            Assert.Equal(SaveStatus.Corrupt, store.Read("p").Status);
        }
        finally { root.Delete(true); }
    }
}
