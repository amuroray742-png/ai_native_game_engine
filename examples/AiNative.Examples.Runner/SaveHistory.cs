using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AiNative.Hosting;
using AiNative.Save;
using AiNative.Save.Storage;
using AiNative.Save.Tools;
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
            private readonly string _root;
            private readonly Guid? _retry;
            private readonly FileSaveStore _store;

            internal PausingWriter(string root, PublishStage? stop, Guid? retry = null)
            {
                _root = root;
                _retry = retry;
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
                Guid operation = _retry ?? _candidate;
                if (!_retry.HasValue)
                {
                    File.WriteAllBytes(Intent(_root, operation), candidate.ParentId.ToByteArray());
                }
                var blocks = new System.Collections.Generic.Dictionary<string, SaveBlock>(candidate.Blocks)
                {
                    [Receipt(operation)] = new SaveBlock(1, candidate.ParentId.ToByteArray())
                };
                var recorded = new ProfileImage(candidate.ProfileId, candidate.CommitId, candidate.ParentId, candidate.Revision, blocks);
                return _store.Publish(recorded, durability, cancellation);
            }
        }

        // This isolated scenario has a single action (add one to A). Its ID survives a new publication attempt.
        private static string Intent(string root, Guid id) => Path.Combine(root, "add-" + id.ToString("N"));
        private static string Receipt(Guid id) => "@history/add-" + id.ToString("N");

        public static async Task<int> Run(string[] args)
        {
            bool retry = args.Length == 4 && args[2] is "retry" or "retry-published";
            if (!retry && (args.Length != 3 || args[2] is not ("load" or "save" or "roundtrip" or "inspect" or "BeforePublish" or "Published")))
            { return 2; }
            string root = Path.Combine("TestResults", "save-history", SaveId.Check(args[1]));
            var files = new FileSaveStore(root);
            Guid? operation = retry ? Guid.Parse(args[3]) : null;
            PublishStage? pause = args[2] == "retry-published" ? PublishStage.Published :
                Enum.TryParse(args[2], out PublishStage stop) ? stop : null;
            ISaveStore store = pause.HasValue || retry ? new PausingWriter(root, pause, operation) : files;
            bool apply = args[2] != "inspect";
            if (retry && files.PendingCommit("player") is Guid pending)
            {
                SaveResult result = files.ResolveCommit("player", pending);
                if (!result.Succeeded && result.Status != SaveStatus.NotFound)
                { throw new InvalidDataException("Unresolved commit: " + result.Status); }
            }
            var opened = await ProfileSession.OpenProfileAsync(store, ScoreProgress.Registry, "player");
            ProfileSession session = opened.Session ?? throw new InvalidDataException(opened.Status.ToString());
            if (operation is Guid id)
            {
                Guid baseline = new Guid(File.ReadAllBytes(Intent(root, id)));
                if (session.Image.Blocks.TryGetValue(Receipt(id), out var marker))
                {
                    if (new Guid(marker.CopyBytes()) != baseline)
                    { throw new InvalidDataException("Wrong operation baseline."); }
                    apply = false;
                }
                else if (session.Image.CommitId != baseline || files.ResolveCommit("player", id).Status != SaveStatus.NotFound)
                { throw new InvalidDataException("Retry requires the original unpublished baseline."); }
            }
            var current = await Load(session, A);
            if (args[2] == "load")
            {
                if (!current.Migrated)
                { throw new InvalidDataException("Expected a V1 save point."); }
                await Commit(session, current.Accept().ContinueHere());
            }
            else if (args[2] == "roundtrip")
            {
                var registry = ScoreProgress.Registry;
                byte[] package = await SavePackage.ExportCurrentAsync(session.Image, "basic", registry, ScoreProgress.Migration);
                var copy = new FileSaveStore(root + "-copy");
                var result = SavePackage.Preview(package, "basic", copy, "player", registry, _ => true).Apply();
                if (!result.Succeeded)
                { throw new InvalidDataException(result.Status.ToString()); }
                session = (await ProfileSession.OpenProfileAsync(copy, registry, "player")).Session!;
                if (!package.AsSpan().SequenceEqual(SavePackage.Export(session.Image, "basic")))
                { throw new InvalidDataException("Package changed after import."); }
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
                summaries = session.ListPoints().ToDictionary(p => p.Point.Id, p => p.Text),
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
