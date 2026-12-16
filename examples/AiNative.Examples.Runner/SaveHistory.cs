using System;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AiNative.Hosting;
using AiNative.Save;
using AiNative.Save.Storage;
using ClickGame;
using GameClient;

namespace AiNative.Examples.Runner
{
    // The verifier starts a separate runner for each operation. Never accept a player path.
    internal static class SaveHistory
    {
        private static readonly SavePoint A = new("story", "a");
        private static readonly SavePoint B = new("story", "b");

        private sealed class PausingWriter : ISaveStore
        {
            private Guid _candidate;
            private readonly FileSaveStore _store;

            internal PausingWriter(string root, PublishStage stop)
            {
                _store = new FileSaveStore(root, stage =>
                {
                    if (stage != stop)
                    { return; }
                    Console.WriteLine(JsonSerializer.Serialize(new { stage = stage.ToString(), id = _candidate }));
                    Console.Out.Flush();
                    Thread.Sleep(TimeSpan.FromSeconds(60));
                });
            }

            public SaveResult Read(string profileId) => _store.Read(profileId);

            public SaveResult Publish(ProfileImage candidate, Durability durability, CancellationToken cancellation)
            {
                _candidate = candidate.CommitId;
                return _store.Publish(candidate, durability, cancellation);
            }
        }

        public static async Task<int> Run(string[] args)
        {
            bool retry = args.Length == 4 && args[2] == "retry";
            if (!retry && (args.Length != 3 || args[2] is not ("load" or "save" or "inspect" or "BeforePublish" or "Published")))
            { return 2; }
            string root = Path.Combine("TestResults", "save-history", SaveId.Check(args[1]));
            ISaveStore store = Enum.TryParse(args[2], out PublishStage stop)
                ? new PausingWriter(root, stop) : new FileSaveStore(root);
            bool apply = args[2] != "inspect";
            if (retry)
            {
                Guid interrupted = Guid.Parse(args[3]);
                var files = (FileSaveStore)store;
                // Opening the save for inspection can already have reconciled the receipt.
                if (files.PendingCommit("player") is Guid pending && pending != interrupted)
                { throw new InvalidDataException("Unexpected pending commit."); }
                SaveResult resolved = files.ResolveCommit("player", interrupted);
                if (resolved.CommitId != interrupted || resolved.Status is not (SaveStatus.Success or SaveStatus.NotFound))
                { throw new InvalidDataException("Unresolved commit: " + resolved.Status); }
                apply = resolved.Status == SaveStatus.NotFound;
            }
            var opened = await ProfileSession.OpenProfileAsync(store, ScoreProgress.Registry, "player");
            ProfileSession session = opened.Session ?? throw new InvalidDataException(opened.Status.ToString());
            var current = await Load(session, A);
            if (args[2] == "load")
            {
                if (!current.Migrated)
                { throw new InvalidDataException("Expected a V1 save point."); }
                await Commit(session, current.Accept().ContinueHere());
            }
            else if (apply)
            {
                if (current.Migrated || session.ContinuePoint?.Prefix != A.Prefix)
                { throw new InvalidDataException("Expected the migrated A baseline."); }
                var config = JsonData.Write(w =>
                {
                    w.WriteStartObject();
                    w.WriteNumber("initialScore", current.Get(ScoreProgress.Score));
                    w.WriteEndObject();
                });
                using var game = new ScoreModule().Create(config, 0);
                game.Submit(JsonData.Parse("{\"type\":\"Click\"}"u8.ToArray()));
                game.Advance();
                await Commit(session, ScoreProgress.Capture(session, A, game.CaptureGameState().GetInt32()));
            }
            LoadCandidate a = await Load(session, A);
            LoadCandidate b = await Load(session, B);
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                id = session.Image.CommitId,
                parent = session.Image.ParentId,
                revision = session.Image.Revision,
                score = a.Get(ScoreProgress.Score),
                best = a.Get(ScoreProgress.Best),
                other = b.Get(ScoreProgress.Score),
                slot = session.ContinuePoint?.Slot,
                point = session.ContinuePoint?.Id
            }));
            return 0;
        }

        private static async Task<LoadCandidate> Load(ProfileSession session, SavePoint point)
        {
            var result = await ScoreProgress.Migration.PrepareLoadAsync(session, point);
            return result.Candidate ?? throw new InvalidDataException(point.Prefix + result.Status);
        }

        private static async Task Commit(ProfileSession session, SaveChange change)
        {
            var receipt = await session.CommitAsync(change);
            if (!receipt.Succeeded)
            { throw new IOException(receipt.Status.ToString()); }
        }
    }
}
