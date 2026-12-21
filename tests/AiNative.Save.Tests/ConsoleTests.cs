using System;
using System.Text.Json;
using System.Threading.Tasks;
using AiNative.Save.Tools;
using GameClient;
using Xunit;

namespace AiNative.Save.Tests
{
    public class ConsoleTests
    {
        [Fact]
        public async Task ResolveLostResponseAfterToolRestartWithoutReplayingAction()
        {
            string root = System.IO.Directory.CreateTempSubdirectory().FullName;
            try
            {
                var files = new Storage.FileSaveStore(root, stage =>
                {
                    if (stage == Storage.PublishStage.Published)
                    { throw new System.IO.IOException(); }
                });
                var tools = new SaveConsole(files, new ScoreRecipe());
                async Task<JsonElement> Send(object input) => JsonSerializer.Deserialize<JsonElement>(
                    await tools.ExecuteAsync(JsonSerializer.Serialize(input)));
                var result = await Send(new { op = "construct", profile = "p", slot = "s", point = "a", field = "score", value = 8 });
                Assert.Equal("OutcomeUnknown", result.GetProperty("code").GetString());
                Assert.Equal("a", result.GetProperty("targets")[0].GetProperty("point").GetString());
                Guid commit = result.GetProperty("commit").GetGuid();
                tools = new SaveConsole(new Storage.FileSaveStore(root), new ScoreRecipe());
                Assert.Equal(commit, (await Send(new { op = "status", profile = "p" })).GetProperty("data").GetProperty("pending").GetGuid());
                Assert.Equal(commit, files.PendingCommit("p"));
                for (int i = 0; i < 2; i++)
                {
                    var resolved = await Send(new { op = "resolve", profile = "p", commit });
                    Assert.Equal("Success", resolved.GetProperty("data").GetProperty("status").GetString());
                }
                Assert.Null(files.PendingCommit("p"));
                Assert.Equal(commit, files.Read("p").CommitId);
                tools = new SaveConsole(files, new ScoreRecipe());
                var copy = await Send(new { op = "copy", profile = "p", target = "copy" });
                Assert.Equal("copy", copy.GetProperty("profile").GetString());
                commit = copy.GetProperty("commit").GetGuid();
                Assert.Equal(commit, files.PendingCommit("copy"));
                await Send(new { op = "resolve", profile = "copy", commit });
                Assert.Null(files.PendingCommit("copy"));
            }
            finally { System.IO.Directory.Delete(root, true); }
        }

        [Fact]
        public async Task PreviewAndApplyBothRejectAnotherIncompatiblePoint()
        {
            var store = new MemorySaveStore();
            var tools = new SaveConsole(store, new ScoreRecipe());
            var session = (await ProfileSession.CreateProfileAsync(store, new SaveRegistry(2, ScoreProgress.Score, ScoreProgress.Best), "player")).Session!;
            Assert.True((await session.CommitAsync(ScoreProgress.Capture(session, new SavePoint("s", "a"), 7))).Succeeded);
            Assert.True((await session.CommitAsync(session.Begin(new SavePoint("s", "b")).Set(ScoreProgress.Score, 99))).Succeeded);
            Guid baseline = session.Image.CommitId;
            var current = (await ProfileSession.OpenProfileAsync(store, ScoreProgress.Registry, "player")).Session!;
            Assert.Equal(SaveStatus.Incompatible, (await ScoreProgress.Migration.PrepareProfileAsync(current)).Status);
            var point = await ScoreProgress.Migration.PrepareLoadAsync(current, new SavePoint("s", "a"));
            Assert.Equal(SaveStatus.Incompatible, point.Status);
            Assert.Null(point.Candidate);
            Assert.Equal(baseline, current.Image.CommitId);
            foreach (string op in new[] { "preview", "apply" })
            {
                string command = JsonSerializer.Serialize(new { op, profile = "player", slot = "s", point = "a", field = "score", value = 8, baseline });
                Assert.Contains("Incompatible", await tools.ExecuteAsync(command));
                Assert.Equal(baseline, store.Read("player").CommitId);
            }
            Assert.Contains("InvalidRequest", await tools.ExecuteAsync("{\"op\":\"preview\",\"op\":\"schema\"}"));
        }

        [Fact]
        public async Task JsonLinesAreStagedGatedAndReversible()
        {
            var store = new MemorySaveStore();
            var tools = new SaveConsole(store, new ScoreRecipe(), data => data.Get(ScoreProgress.Score));
            async Task<JsonElement> Send(string op, int value = 7, string field = "score", Guid baseline = default)
            {
                string line = JsonSerializer.Serialize(new { op, profile = "player", slot = "story", point = "a", field, value, baseline });
                using var response = JsonDocument.Parse(await tools.ExecuteAsync(line));
                return response.RootElement.Clone();
            }
            Assert.Equal("NotFound", (await Send("inspect")).GetProperty("code").GetString());
            var created = (await Send("construct")).GetProperty("data");
            Guid original = created.GetProperty("baseline").GetGuid();
            Assert.Equal(7, (await Send("start")).GetProperty("data").GetProperty("observation").GetInt32());
            foreach (string field in new[] { "coins", "grants" })
            { Assert.Equal("Forbidden", (await Send("preview", 1, field)).GetProperty("code").GetString()); }
            Assert.Equal("Forbidden", (await Send("preview", 10, "best")).GetProperty("code").GetString());
            Assert.Equal("Forbidden", (await Send("preview", 10, "password")).GetProperty("code").GetString());
            Assert.Equal("Range", (await Send("preview", -1)).GetProperty("code").GetString());
            var preview = (await Send("preview", 21)).GetProperty("data");
            Assert.Equal(21, preview.GetProperty("after").GetProperty("best").GetInt32());
            Assert.Equal(original, store.Read("player").CommitId);
            var applied = (await Send("apply", 21, baseline: original)).GetProperty("data");
            Assert.Equal(preview.GetProperty("after").ToString(), applied.GetProperty("after").ToString());
            Assert.Equal("Conflict", (await Send("apply", 5, baseline: original)).GetProperty("code").GetString());
            Assert.True((await Send("undo", baseline: applied.GetProperty("baseline").GetGuid())).GetProperty("ok").GetBoolean());
            Assert.Equal(7, (await Send("start")).GetProperty("data").GetProperty("observation").GetInt32());
            Assert.Contains("InvalidRequest", await tools.ExecuteAsync("{"));
        }
    }
}
