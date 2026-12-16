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
