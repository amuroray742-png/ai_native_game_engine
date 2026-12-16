using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using AiNative.Save.Tools;
using GameClient;
using Xunit;

namespace AiNative.Save.Tests;

public class SavePlanTests
{
    private readonly MemorySaveStore _store = new();

    [Fact]
    public async Task MultiPointPlanAndGameOperationAreAtomicAndReversible()
    {
        var console = new SaveConsole(_store, new ScoreRecipe());
        async Task<JsonElement> Send(object input)
        {
            using var document = JsonDocument.Parse(await console.ExecuteAsync(JsonSerializer.Serialize(input)));
            return document.RootElement.Clone();
        }
        const string profile = "player";
        const string slot = "story";
        var schema = (await Send(new { op = "schema" })).GetProperty("data");
        Assert.Equal("addPoint", schema.GetProperty("operations")[0].GetString());
        Assert.Contains("Int32", schema.ToString());
        var pointA = new { slot, point = "a", field = "score", value = 7 };
        var pointB = new { slot, point = "b", field = "score", value = 12 };
        var increase = new { slot, point = "b", operation = "addPoint" };
        Assert.True((await Send(new { op = "preview", profile, steps = new[] { pointA } })).GetProperty("ok").GetBoolean());
        Assert.Equal(SaveStatus.NotFound, _store.Read(profile).Status);
        var create = await Send(new { op = "construct", profile, steps = new[] { pointA } });
        Guid baseline = create.GetProperty("data").GetProperty("baseline").GetGuid();
        object[] steps = { pointB, increase };
        var preview = (await Send(new { op = "preview", profile, steps })).GetProperty("data");
        Assert.Equal(13, preview.GetProperty("after").GetProperty("best").GetInt32());
        Assert.Equal(2, preview.GetProperty("plan").GetArrayLength());
        Assert.Equal(baseline, _store.Read(profile).CommitId);
        var bad = new object[] { pointB, new { slot, point = "a", field = "best", value = 99 } };
        Assert.Equal("Forbidden", (await Send(new { op = "apply", profile, baseline, steps = bad })).GetProperty("code").GetString());
        Assert.Equal(baseline, _store.Read(profile).CommitId);
        var applied = (await Send(new { op = "apply", profile, baseline, steps })).GetProperty("data");
        Assert.Equal(2, _store.Read(profile).Image!.Revision);
        Assert.Equal("Conflict", (await Send(new { op = "apply", profile, baseline, steps })).GetProperty("code").GetString());
        var diff = await Send(new { op = "diff", profile, slot, point = "a", otherSlot = slot, otherPoint = "b" });
        var changes = diff.GetProperty("data").GetProperty("changes");
        Assert.Equal(1, changes.GetArrayLength());
        Assert.Equal("/score", changes[0].GetProperty("path").GetString());
        Assert.Equal(6, changes[0].GetProperty("delta").GetInt32());
        var undo = await Send(new { op = "undo", profile, baseline = applied.GetProperty("baseline") });
        Assert.True(undo.GetProperty("ok").GetBoolean());
        var inspect = await Send(new { op = "inspect", profile, slot, point = "b" });
        Assert.Equal("NotFound", inspect.GetProperty("code").GetString());
    }

    [Fact]
    public void KeyedDiffIgnoresReorderingAndShowsQuantityChange()
    {
        var left = new Dictionary<string, object> { ["items"] = new { sword = 1, coin = 2 } };
        var right = new Dictionary<string, object> { ["items"] = new { coin = 5, sword = 1 } };
        var diff = Assert.Single(SaveDifference.Compare(left, right));
        Assert.Contains("/items/coin", JsonSerializer.Serialize(diff));
    }

    [Fact]
    public async Task ScopedImportRejectsAFutureModuleInAnotherPoint()
    {
        var old = SaveModule<int>.Json("score", 1, SaveScope.Point, x => x >= 0);
        var future = SaveModule<int>.Json("score", 2, SaveScope.Point, x => x >= 0);
        var registry = new SaveRegistry(old);
        var source = (await ProfileSession.CreateProfileAsync(_store, registry, "source")).Session!;
        var target = (await ProfileSession.CreateProfileAsync(_store, new SaveRegistry(future), "target")).Session!;
        Assert.True((await source.CommitAsync(source.Begin(new SavePoint("story", "a")).Set(old, 1))).Succeeded);
        Assert.True((await target.CommitAsync(target.Begin(new SavePoint("story", "b")).Set(future, 2))).Succeeded);
        byte[] pack = SavePackage.Export(source.Image, "game", "story", "a");
        Assert.Throws<InvalidDataException>(() => SavePackage.Preview(pack, "game", _store, "target", registry, _ => true));
        Assert.Equal(target.Image.CommitId, _store.Read("target").CommitId);
    }

    [Fact]
    public async Task PreferenceOnlyExportMigratesWithoutAddingAPoint()
    {
        var old = SaveModule<int>.Json("language", 1, SaveScope.Preference, x => x > 0);
        var next = SaveModule<int>.Json("language", 2, SaveScope.Preference, x => x > 0);
        var registry = new SaveRegistry(next);
        var source = (await ProfileSession.CreateProfileAsync(_store, new SaveRegistry(old), "source")).Session!;
        var scope = new SavePoint("unused", "unused");
        Assert.True((await source.CommitAsync(source.Begin(scope).Set(old, 1))).Succeeded);
        var plan = new MigrationPlan().Upgrade(next, 1, _ => next.Encode(2).CopyBytes());
        byte[] pack = await SavePackage.ExportCurrentAsync(source.Image, "game", registry, plan);
        Assert.True(SavePackage.Preview(pack, "game", _store, "copy", registry, _ => true).Apply().Succeeded);
        var copy = (await ProfileSession.OpenProfileAsync(_store, registry, "copy")).Session!;
        Assert.Empty(copy.ListPoints());
        Assert.Equal(2, copy.Read(scope, next));
        Assert.Equal(1, source.Read(scope, old));
        Assert.Equal(source.Image.CommitId, _store.Read("source").CommitId);
    }

    [Fact]
    public async Task MixedHistoryRoundTripsFromAnIsolatedCopy()
    {
        var first = new SavePoint("story", "a");
        var second = new SavePoint("story", "b");
        var old = new SaveRegistry(ScoreProgress.Legacy, ScoreProgress.Best);
        var original = (await ProfileSession.CreateProfileAsync(_store, old, "p")).Session!;
        foreach (var point in new[] { first, second })
        {
            Assert.True((await original.CommitAsync(original.Begin(point)
                .Set(ScoreProgress.Legacy, point == first ? 7 : 12).Set(ScoreProgress.Best, 12))).Succeeded);
        }
        var registry = ScoreProgress.Registry;
        var current = (await ProfileSession.OpenProfileAsync(_store, registry, "p")).Session!;
        var load = await ScoreProgress.Migration.PrepareLoadAsync(current, first);
        Assert.True((await current.CommitAsync(load.Candidate!.Accept().ContinueHere())).Succeeded);
        var image = current.Image;
        Assert.Throws<InvalidDataException>(() => SavePackage.Export(image, "score"));
        byte[] package = await SavePackage.ExportCurrentAsync(image, "score", registry, ScoreProgress.Migration);
        var preview = SavePackage.Preview(package, "score", _store, "copy", registry, _ => true);
        Assert.True(preview.Apply().Succeeded);
        var copy = (await ProfileSession.OpenProfileAsync(_store, registry, "copy")).Session!;
        Assert.Equal(7, copy.Read(first, ScoreProgress.Score));
        Assert.Equal(12, copy.Read(second, ScoreProgress.Score));
        Assert.Equal(12, copy.Read(first, ScoreProgress.Best));
        Assert.Equal("a", copy.ContinuePoint!.Id);
        Assert.Equal(image.CommitId, _store.Read("p").CommitId);
        Assert.Contains(ScoreProgress.Legacy.Key(second), image.Blocks.Keys);
    }
}
