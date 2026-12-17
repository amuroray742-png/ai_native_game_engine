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
        Assert.Contains(current.ListPoints(), entry => entry.Point.Id == "a" && entry.Text == "7");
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

    [Fact]
    public async Task AddPointToV1WithoutFirstOpeningAnExistingPoint()
    {
        var original = (await ProfileSession.CreateProfileAsync(_store,
            new SaveRegistry(ScoreProgress.Legacy, ScoreProgress.Best), "player")).Session!;
        foreach (string id in new[] { "a", "b" })
        {
            Assert.True((await original.CommitAsync(original.Begin(new SavePoint("story", id))
                .Set(ScoreProgress.Legacy, id == "a" ? 7 : 12).Set(ScoreProgress.Best, 12))).Succeeded);
        }
        Guid baseline = original.Image.CommitId;
        var tools = new SaveConsole(_store, new ScoreRecipe());
        async Task<JsonElement> Send(string op, int value) => JsonSerializer.Deserialize<JsonElement>(
            await tools.ExecuteAsync(JsonSerializer.Serialize(new { op, profile = "player", baseline, slot = "story", point = "c", field = "score", value })));
        Assert.False((await Send("apply", -1)).GetProperty("ok").GetBoolean());
        var preview = (await Send("preview", 5)).GetProperty("data");
        Assert.True(preview.GetProperty("migrated").GetBoolean());
        Assert.Equal(baseline, _store.Read("player").CommitId);
        var applied = (await Send("apply", 5)).GetProperty("data");
        Assert.Equal(preview.GetProperty("after").ToString(), applied.GetProperty("after").ToString());
        var current = (await ProfileSession.OpenProfileAsync(_store, ScoreProgress.Registry, "player")).Session!;
        Assert.Equal(baseline, current.Image.ParentId);
        foreach (var (id, score) in new[] { ("a", 7), ("b", 12), ("c", 5) })
        {
            var data = (await ScoreProgress.Migration.PrepareLoadAsync(current, new SavePoint("story", id))).Candidate!;
            Assert.Equal(score, data.Get(ScoreProgress.Score));
            Assert.Equal(12, data.Get(ScoreProgress.Best));
        }
    }

    [Fact]
    public void ArrayObjectsIgnoreKeyOrderButRetainIndicesAndDeltas()
    {
        var left = new Dictionary<string, object> { ["a/b"] = new[] { new { id = 1, count = 2 } } };
        var right = new Dictionary<string, object> { ["a/b"] = new[] { new { count = 2, id = 1 } } };
        Assert.Empty(SaveDifference.Compare(left, right));
        right["a/b"] = new[] { new { count = 5, id = 1 }, new { count = 6, id = 2 } };
        var diff = JsonSerializer.SerializeToElement(SaveDifference.Compare(left, right));
        Assert.Equal(2, diff.GetArrayLength());
        Assert.Equal("/a~1b/0/count", diff[0].GetProperty("path").GetString());
        Assert.Equal(3, diff[0].GetProperty("delta").GetInt32());
        Assert.Equal("added", diff[1].GetProperty("kind").GetString());
        Assert.Contains("removed", JsonSerializer.Serialize(SaveDifference.Compare(right, left)));
    }

    [Fact]
    public async Task SummaryBudgetIsSharedByCaptureExportAndImport()
    {
        var registry = ScoreProgress.Registry;
        var source = (await ProfileSession.CreateProfileAsync(_store, registry, "p")).Session!;
        var a = new SavePoint("story", "a");
        foreach (string suffix in new[] { "", "a" })
        {
            string text = new string('分', 1365) + suffix;
            Assert.True((await source.CommitAsync(ScoreProgress.Capture(source, a, 7).Describe(text))).Succeeded);
            var package = SavePackage.Export(source.Image, "game");
            var copy = SavePackage.Preview(package, "game", _store, "copy" + suffix, registry, _ => true);
            Assert.True(copy.Apply().Succeeded);
            Assert.Equal(package, SavePackage.Export(copy.Candidate, "game"));
        }
        var change = ScoreProgress.Capture(source, a, 8);
        Assert.Throws<ArgumentException>(() => change.Describe(new string('x', 4097)));
        Assert.Throws<ArgumentException>(() => change.Describe(new string('分', 1366)));
        foreach (var oversized in new[] { new byte[4097], new byte[] { 0xff } })
        {
            const string key = "points/story/a/@summary";
            var invalid = new Dictionary<string, SaveBlock>(source.Image.Blocks) { [key] = new SaveBlock(1, oversized) };
            Assert.Contains("UTF-8", Assert.Throws<InvalidDataException>(() => SavePackage.Export(source.Image.Next(invalid), "game")).Message);
            byte[] body = JsonSerializer.SerializeToUtf8Bytes(new
            {
                format = 1,
                game = "game",
                prefix = "",
                blocks = new Dictionary<string, object> { [key] = new { version = 1, data = oversized } }
            });
            string digest = Convert.ToBase64String(System.Security.Cryptography.SHA256.HashData(body));
            byte[] legacy = JsonSerializer.SerializeToUtf8Bytes(new { body, digest });
            Assert.Contains("UTF-8", Assert.Throws<InvalidDataException>(() => SavePackage.Preview(legacy, "game", _store, "p", registry, _ => true)).Message);
        }
        Assert.Equal(source.Image.CommitId, _store.Read("p").CommitId);
    }
}
