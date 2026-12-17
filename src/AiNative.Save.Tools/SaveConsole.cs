using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace AiNative.Save.Tools
{
    public interface ISaveRecipe
    {
        SaveRegistry Registry { get; }
        MigrationPlan Migration { get; }
        SaveSchema Schema { get; }
        IReadOnlyList<string> Operations { get; }
        IReadOnlyDictionary<string, object> Inspect(LoadCandidate data);
        void Set(SaveChange change, ProfileSession session, string field, JsonElement value);
        void Operate(SaveChange change, ProfileSession session, LoadCandidate current, string operation, JsonElement input);
    }

    /// <summary>The host supplies a test-only store. Requests never contain filesystem paths.</summary>
    public sealed class SaveConsole
    {
        private readonly ISaveStore _sandbox;
        private readonly ISaveRecipe _game;
        private readonly Func<LoadCandidate, object>? _start;
        private readonly Dictionary<string, SaveSchema.Field> _fields;
        private ProfileImage? _before;
        private Guid _after;

        public SaveConsole(ISaveStore sandbox, ISaveRecipe game, Func<LoadCandidate, object>? start = null)
        {
            _sandbox = sandbox;
            _game = game;
            _start = start;
            _fields = game.Schema.Modules.SelectMany(m => m.Fields).ToDictionary(f => f.Name);
        }

        public async Task<string> ExecuteAsync(string line)
        {
            try
            {
                if (line.Length > 65536)
                { return Error("TooLarge"); }
                using var document = JsonDocument.Parse(line);
                return await Execute(document.RootElement).ConfigureAwait(false);
            }
            catch (Exception e) when (e is JsonException or ArgumentException or FormatException or InvalidOperationException
                or KeyNotFoundException or OverflowException or IOException or UnauthorizedAccessException)
            { return Error("InvalidRequest"); }
        }

        private static void CheckNames(JsonElement input)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in input.EnumerateObject())
            {
                if (!names.Add(item.Name))
                { throw new JsonException(); }
            }
        }

        private static string Error(string code) => JsonSerializer.Serialize(new { ok = false, code });
        private static string Reply(object data) => JsonSerializer.Serialize(new { ok = true, data });
        private static string Text(JsonElement input, string name) => input.GetProperty(name).GetString() ?? throw new JsonException();

        private Dictionary<string, object> Visible(LoadCandidate data) =>
            _game.Inspect(data).Where(x => _fields.TryGetValue(x.Key, out var field) && field.Access != nameof(FieldAccess.Sensitive)).ToDictionary(x => x.Key, x => x.Value);

        private async Task<string> Execute(JsonElement input)
        {
            CheckNames(input);
            string op = Text(input, "op");
            if (op == "schema")
            {
                var schema = _game.Schema;
                var modules = schema.Modules.Select(m => new
                {
                    m.Id,
                    m.Version,
                    m.Scope,
                    fields = m.Fields.Where(f => f.Access != nameof(FieldAccess.Sensitive))
                }).Where(m => m.fields.Any());
                return Reply(new { schema.StructureVersion, modules, operations = _game.Operations });
            }
            string profile = SaveId.Check(Text(input, "profile"));
            if (op is "status" or "resolve")
            {
                if (_sandbox is not ICommitResolutionStore receipts)
                { return Error("Unsupported"); }
                if (op == "status")
                { return Reply(new { profile, pending = receipts.PendingCommit(profile) }); }
                Guid id = input.GetProperty("commit").GetGuid();
                var receipt = receipts.ResolveCommit(profile, id);
                return Reply(new { profile, commit = id, status = receipt.Status.ToString(), pending = receipts.PendingCommit(profile) });
            }
            var result = _sandbox.Read(profile);
            bool creating = op is "construct" or "preview" or "apply" && result.Status == SaveStatus.NotFound;
            if (op == "construct" && !creating)
            { return Error(result.Succeeded ? "AlreadyExists" : result.Status.ToString()); }
            if (!creating && !result.Succeeded)
            { return Error(result.Status.ToString()); }
            var source = result.Image ?? new ProfileImage(profile, Guid.NewGuid(), Guid.Empty, 1, new Dictionary<string, SaveBlock>());
            var staging = new StagingStore(source);
            ProfileOpen opened = await ProfileSession.OpenProfileAsync(staging, _game.Registry, profile).ConfigureAwait(false);
            if (opened.Session == null)
            { return Error(opened.Status.ToString()); }
            ProfileSession session = opened.Session;
            Guid baseline = result.CommitId;
            if (op == "list")
            { return Reply(new { baseline, points = session.ListPoints().Select(p => new { slot = p.Point.Slot, point = p.Point.Id }) }); }
            if (op == "undo")
            {
                if (_before?.ProfileId != profile || baseline != _after || input.GetProperty("baseline").GetGuid() != baseline)
                { return Error("Conflict"); }
                var restored = source.Next(_before.Blocks, true);
                var undo = _sandbox.Publish(restored, Durability.Normal, CancellationToken.None);
                if (undo.Succeeded)
                { _before = null; }
                return undo.Succeeded ? Reply(new { baseline = undo.CommitId }) : Failure(undo, restored, Array.Empty<JsonElement>());
            }
            if (op == "copy")
            {
                var target = new ProfileImage(SaveId.Check(Text(input, "target")), Guid.NewGuid(), Guid.Empty, 1, source.Blocks);
                var copy = _sandbox.Publish(target, Durability.Normal, CancellationToken.None);
                return copy.Succeeded ? Reply(new { baseline = copy.CommitId }) : Failure(copy, target, Array.Empty<JsonElement>());
            }
            if (op is "construct" or "preview" or "apply")
            {
                if (op == "apply" && input.GetProperty("baseline").GetGuid() != baseline)
                { return Error("Conflict"); }
                return await Edit(input, op, session, result.Image).ConfigureAwait(false);
            }
            var point = new SavePoint(Text(input, "slot"), Text(input, "point"));
            PreparedLoad loaded = await _game.Migration.PrepareLoadAsync(session, point).ConfigureAwait(false);
            if (loaded.Candidate == null)
            { return Error(loaded.Status.ToString()); }
            var current = loaded.Candidate;
            if (op == "start")
            { return _start == null ? Error("NoHost") : Reply(new { baseline, observation = _start(current) }); }
            if (op is "inspect" or "validate")
            { return Reply(new { baseline, migrated = current.Migrated, fields = Visible(current) }); }
            if (op != "diff")
            { return Error("UnknownOperation"); }
            var other = new SavePoint(Text(input, "otherSlot"), Text(input, "otherPoint"));
            var compared = await _game.Migration.PrepareLoadAsync(session, other).ConfigureAwait(false);
            if (compared.Candidate == null)
            { return Error(compared.Status.ToString()); }
            var before = Visible(current);
            var after = Visible(compared.Candidate);
            return Reply(new
            {
                baseline,
                before,
                after,
                changes = SaveDifference.Compare(before, after),
                migrated = current.Migrated || compared.Candidate.Migrated,
                ignored = new[] { "metadata", "unexposed fields" },
                cause = "unknown"
            });
        }

        private async Task<string> Edit(JsonElement input, string op, ProfileSession session, ProfileImage? source)
        {
            bool multi = input.TryGetProperty("steps", out var steps);
            if (multi && (steps.GetArrayLength() is < 1 or > 64 || input.TryGetProperty("field", out _)
                || input.TryGetProperty("operation", out _)))
            { return Error("InvalidRequest"); }
            var edits = multi ? steps.EnumerateArray().ToArray() : new[] { input };
            var differences = new List<object>();
            var before = new Dictionary<string, object>();
            var after = new Dictionary<string, object>();
            bool migrated = false;
            foreach (var edit in edits)
            {
                CheckNames(edit);
                if (multi && edit.EnumerateObject().Any(p => p.Name is not ("slot" or "point" or "field" or "value" or "operation" or "args")))
                { return Error("InvalidRequest"); }
                var point = new SavePoint(Text(edit, "slot"), Text(edit, "point"));
                var current = await _game.Migration.PrepareLoadAsync(session, point).ConfigureAwait(false);
                if (current.Status != SaveStatus.NotFound && current.Candidate == null)
                { return Error(current.Status.ToString()); }
                if (current.Status == SaveStatus.NotFound)
                {
                    // A new point has no point migration to carry its profile upgrade.
                    var profileLoad = await _game.Migration.PrepareProfileAsync(session).ConfigureAwait(false);
                    if (profileLoad.Candidate == null)
                    { return Error(profileLoad.Status.ToString()); }
                    if (profileLoad.Candidate.Migrated)
                    {
                        var upgrade = await session.CommitAsync(profileLoad.Candidate.Accept()).ConfigureAwait(false);
                        if (!upgrade.Succeeded)
                        { return Error(upgrade.Status.ToString()); }
                        migrated = true;
                    }
                }
                before = current.Candidate == null ? new Dictionary<string, object>() : Visible(current.Candidate);
                migrated |= current.Candidate?.Migrated == true;
                SaveChange change = current.Candidate?.Accept() ?? session.Begin(point);
                string? error = ApplyStep(edit, session, change, current.Candidate);
                if (error != null)
                { return Error(error); }
                var prepared = await session.CommitAsync(change.ContinueHere()).ConfigureAwait(false);
                if (!prepared.Succeeded)
                { return Error(prepared.Status.ToString()); }
                var verified = await _game.Migration.PrepareLoadAsync(session, point).ConfigureAwait(false);
                if (verified.Candidate == null)
                { return Error(verified.Status.ToString()); }
                after = Visible(verified.Candidate);
                differences.Add(new { slot = point.Slot, point = point.Id, changes = SaveDifference.Compare(before, after) });
            }
            foreach (var other in session.ListPoints())
            {
                var check = await _game.Migration.PrepareLoadAsync(session, other.Point).ConfigureAwait(false);
                if (check.Candidate == null)
                { return Error(check.Status.ToString()); }
            }
            string profile = session.Image.ProfileId;
            if (op == "preview")
            { return Reply(new { baseline = source?.CommitId ?? Guid.Empty, before, after, migrated, differences, plan = multi ? steps : (JsonElement?)null }); }
            var image = source == null ? new ProfileImage(profile, Guid.NewGuid(), Guid.Empty, 1, session.Image.Blocks)
                : source.Next(session.Image.Blocks, true);
            var saved = _sandbox.Publish(image, Durability.Normal, CancellationToken.None);
            if (!saved.Succeeded)
            { return Failure(saved, image, edits); }
            _before = source;
            _after = saved.CommitId;
            return Reply(new { baseline = saved.CommitId, before, after, migrated, differences });
        }

        private static string Failure(SaveResult result, ProfileImage image, JsonElement[] edits) =>
            JsonSerializer.Serialize(new
            {
                ok = false,
                code = result.Status.ToString(),
                profile = image.ProfileId,
                commit = image.CommitId,
                baseline = image.ParentId,
                targets = edits.Select(e => new { slot = Text(e, "slot"), point = Text(e, "point") })
            });

        private string? ApplyStep(JsonElement input, ProfileSession session, SaveChange change, LoadCandidate? current)
        {
            if (input.TryGetProperty("operation", out var operation))
            {
                string action = operation.GetString() ?? throw new JsonException();
                if (current == null || !_game.Operations.Contains(action) || input.TryGetProperty("field", out _))
                { return "Forbidden"; }
                input.TryGetProperty("args", out var args);
                _game.Operate(change, session, current, action, args);
                return null;
            }
            if (!input.TryGetProperty("field", out var requested))
            { return current?.Migrated == true ? null : "NoChange"; }
            string name = requested.GetString() ?? throw new JsonException();
            if (!_fields.TryGetValue(name, out var field) || field.Access != nameof(FieldAccess.Editable))
            { return "Forbidden"; }
            var value = input.GetProperty("value");
            bool valid = field.Type switch
            {
                "Int32" => value.TryGetInt32(out int i) && i >= field.Min && i <= field.Max,
                "Int64" => value.TryGetInt64(out long l) && l >= field.Min && l <= field.Max,
                "Boolean" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
                "String" => value.ValueKind == JsonValueKind.String,
                _ => false
            };
            if (!valid)
            { return "Range"; }
            _game.Set(change, session, name, value);
            return null;
        }

        private sealed class StagingStore : ISaveStore
        {
            private ProfileImage _image;
            internal StagingStore(ProfileImage image) { _image = image; }
            public SaveResult Read(string profileId) => new SaveResult(_image);
            public SaveResult Publish(ProfileImage candidate, Durability durability, CancellationToken cancellation)
            {
                _image = candidate;
                return new SaveResult(candidate);
            }
        }
    }
}
