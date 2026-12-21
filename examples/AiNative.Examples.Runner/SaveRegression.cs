using System;
using System.Collections.Generic;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AiNative.Hosting;
using AiNative.Save;
using AiNative.Save.Tools;
using ClickGame;
using GameClient;

namespace AiNative.Examples.Runner
{
    internal static class SaveRegression
    {
        public static int Run(string[] args)
        {
            if (args.Length > 2 || args.Length == 2 && !uint.TryParse(args[1], out _))
            { return 2; }
            int count = 0;
            bool success = true;
            string? line;
            while ((line = Console.ReadLine()) != null)
            {
                count++;
                success &= RunOne(line);
            }
            if (args.Length == 2)
            {
                uint seed = uint.Parse(args[1], System.Globalization.CultureInfo.InvariantCulture);
                int[][] values = { new[] { 1, 2 }, new[] { 0, 7, 12, int.MaxValue }, new[] { 0, 12, int.MaxValue } };
                foreach (var row in SaveBatch.Combinations(values, item => item[1] <= item[2], true))
                {
                    success &= RunOne(JsonSerializer.Serialize(new
                    {
                        id = "pair-" + ++count,
                        source = "Constructed",
                        version = row[0],
                        score = row[1],
                        best = row[2],
                        expected = row[1],
                        rule = "feasible pair coverage",
                        seed
                    }));
                }
                foreach (int n in SaveBatch.Mutations(seed, 32, 100000))
                {
                    bool invalid = n % 2 != 0;
                    success &= RunOne(JsonSerializer.Serialize(new
                    {
                        id = "mutation-" + ++count,
                        source = invalid ? "Invalid" : "Constructed",
                        version = 1,
                        score = n,
                        best = invalid ? n - 1 : n + 1,
                        expected = invalid ? (int?)null : n,
                        rule = invalid ? "best below score" : "seeded boundary neighbor",
                        seed
                    }));
                }
            }
            return count > 0 && success ? 0 : 1;
        }

        private static bool RunOne(string line)
        {
            try
            {
                using var input = JsonDocument.Parse(line);
                var row = input.RootElement;
                int? expected = row.GetProperty("expected").ValueKind == JsonValueKind.Null ? null : row.GetProperty("expected").GetInt32();
                SampleSource source = Enum.Parse<SampleSource>(row.GetProperty("source").GetString()!);
                if (!Enum.IsDefined(source) || (source == SampleSource.Invalid) != (expected == null))
                { throw new JsonException(); }
                var (status, observed, best, unchanged) = Observe(row, source).GetAwaiter().GetResult();
                var rejected = row.TryGetProperty("status", out var code) && code.GetString() == "Invalid"
                    ? SaveStatus.Invalid : SaveStatus.Incompatible;
                bool ok = unchanged && (expected == null ? status == rejected :
                    status == SaveStatus.Success && expected == observed && best == row.GetProperty("best").GetInt32());
                Console.WriteLine(JsonSerializer.Serialize(new { ok, sample = row, status = status.ToString(), observed, best, unchanged }));
                return ok;
            }
            catch (Exception error)
            {
                Console.WriteLine(JsonSerializer.Serialize(new { ok = false, input = line, error = error.GetType().Name }));
                return false;
            }
        }

        private static async Task<(SaveStatus, int?, int?, bool)> Observe(JsonElement row, SampleSource source)
        {
            var point = new SavePoint("story", "a");
            var store = new MemorySaveStore();
            int version = row.GetProperty("version").GetInt32();
            int score = row.GetProperty("score").GetInt32();
            int best = row.GetProperty("best").GetInt32();
            if (source == SampleSource.Gameplay)
            {
                int clicks = row.GetProperty("clicks").GetInt32();
                if (clicks is < 1 or > 10000 || version != ScoreProgress.Registry.StructureVersion || score != 0)
                { throw new JsonException(); }
                using var game = new ScoreModule().Create(JsonData.Parse("{\"initialScore\":0}"u8.ToArray()), 0);
                var click = JsonData.Parse("{\"type\":\"Click\"}"u8.ToArray());
                for (int i = 0; i < clicks; i++)
                { game.Submit(click); game.Advance(); }
                var live = (await ProfileSession.CreateProfileAsync(store, ScoreProgress.Registry, "test")).Session!;
                var commit = await live.CommitAsync(ScoreProgress.Capture(live, point, game.CaptureGameState().GetInt32()));
                if (!commit.Succeeded)
                { throw new InvalidOperationException(); }
            }
            else
            {
                // Historical bytes and expectations are independent of today's encoder and migration.
                static SaveBlock Number(int n) => new(1, Encoding.UTF8.GetBytes(n.ToString(System.Globalization.CultureInfo.InvariantCulture)));
                var blocks = new Dictionary<string, SaveBlock>
                {
                    ["@schema"] = new SaveBlock(version, Array.Empty<byte>()),
                    ["points/story/a/@structure"] = new SaveBlock(version, Array.Empty<byte>()),
                    ["points/story/a/@summary"] = new SaveBlock(1, Array.Empty<byte>()),
                    [version == 1 ? "points/story/a/points" : "points/story/a/score"] = Number(score),
                    ["shared/best"] = Number(best)
                };
                store.Publish(new ProfileImage("test", Guid.NewGuid(), Guid.Empty, 1, blocks), Durability.Normal, CancellationToken.None);
            }
            Guid original = store.Read("test").CommitId;
            var opened = await ProfileSession.OpenProfileAsync(store, ScoreProgress.Registry, "test");
            if (opened.Session is not ProfileSession session)
            {
                return (opened.Status, null, null, store.Read("test").CommitId == original);
            }
            Guid baseline = session.Image.CommitId;
            var result = await ScoreProgress.Migration.PrepareLoadAsync(session, point);
            return (result.Status, result.Candidate?.Get(ScoreProgress.Score), result.Candidate?.Get(ScoreProgress.Best),
                baseline == store.Read("test").CommitId);
        }
    }
}
