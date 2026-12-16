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
        IReadOnlyDictionary<string, SaveFieldAttribute> Fields { get; }
        IReadOnlyDictionary<string, int> Inspect(LoadCandidate data);
        void Set(SaveChange change, ProfileSession session, string field, int value);
    }

    /// <summary>The host supplies a test-only store. Requests never contain filesystem paths.</summary>
    public sealed class SaveConsole
    {
        private readonly ISaveStore _sandbox;
        private readonly ISaveRecipe _game;
        private readonly Func<LoadCandidate, object>? _start;
        private ProfileImage? _before;
        private Guid _after;
        public SaveConsole(ISaveStore sandbox, ISaveRecipe game, Func<LoadCandidate, object>? start = null)
        {
            _sandbox = sandbox;
            _game = game;
            _start = start;
        }

        public async Task<string> ExecuteAsync(string line)
        {
            try
            {
                if (line.Length > 65536)
                { return Error("TooLarge"); }
                using var document = JsonDocument.Parse(line);
                var names = new HashSet<string>(StringComparer.Ordinal);
                foreach (var item in document.RootElement.EnumerateObject())
                {
                    if (!names.Add(item.Name))
                    { return Error("InvalidRequest"); }
                }
                return await Execute(document.RootElement).ConfigureAwait(false);
            }
            catch (Exception e) when (e is JsonException or ArgumentException or FormatException or InvalidOperationException
                or KeyNotFoundException or OverflowException or IOException or UnauthorizedAccessException)
            { return Error("InvalidRequest"); }
        }

        private static string Error(string code) => JsonSerializer.Serialize(new { ok = false, code });
        private static string Reply(object data) => JsonSerializer.Serialize(new { ok = true, data });
        private static string Text(JsonElement input, string name) => input.GetProperty(name).GetString() ?? throw new JsonException();

        private Dictionary<string, int> Visible(LoadCandidate data) =>
            _game.Inspect(data).Where(x => _game.Fields.TryGetValue(x.Key, out var field) && field.Access != FieldAccess.Sensitive)
                .ToDictionary(x => x.Key, x => x.Value);

        private async Task<string> Execute(JsonElement input)
        {
            string op = Text(input, "op");
            if (op == "schema")
            {
                return Reply(_game.Fields.Values.Where(x => x.Access != FieldAccess.Sensitive)
                    .Select(x => new { x.Name, access = x.Access.ToString(), x.Min, x.Max, x.Description, x.Reference }));
            }
            string profile = SaveId.Check(Text(input, "profile"));
            var result = _sandbox.Read(profile);
            bool creating = op == "construct" && result.Status == SaveStatus.NotFound;
            if (op == "construct" && !creating)
            { return Error(result.Succeeded ? "AlreadyExists" : result.Status.ToString()); }
            if (!creating && !result.Succeeded)
            { return Error(result.Status.ToString()); }
            var source = result.Image ?? new ProfileImage(profile, Guid.NewGuid(), Guid.Empty, 1, new Dictionary<string, SaveBlock>());
            var staging = new StagingStore(source);
            var opened = await ProfileSession.OpenProfileAsync(staging, _game.Registry, profile).ConfigureAwait(false);
            if (!(opened.Session is ProfileSession session))
            {
                return Error(opened.Status.ToString());
            }
            Guid baseline = result.CommitId;
            if (op == "list")
            {
                return Reply(new { baseline, points = session.ListPoints().Select(p => new { slot = p.Point.Slot, point = p.Point.Id }) });
            }
            if (op == "undo")
            {
                if (_before?.ProfileId != profile || baseline != _after || input.GetProperty("baseline").GetGuid() != baseline)
                { return Error("Conflict"); }
                var undo = _sandbox.Publish(source.Next(_before.Blocks, true), Durability.Normal, CancellationToken.None);
                if (undo.Succeeded)
                { _before = null; }
                return undo.Succeeded ? Reply(new { baseline = undo.CommitId }) : Error(undo.Status.ToString());
            }
            if (op == "copy")
            {
                var target = new ProfileImage(SaveId.Check(Text(input, "target")), Guid.NewGuid(), Guid.Empty, 1, source.Blocks);
                var copy = _sandbox.Publish(target, Durability.Normal, CancellationToken.None);
                return copy.Succeeded ? Reply(new { baseline = copy.CommitId }) : Error(copy.Status.ToString());
            }
            var point = new SavePoint(Text(input, "slot"), Text(input, "point"));
            LoadCandidate? current = null;
            if (!creating)
            {
                PreparedLoad loaded = await _game.Migration.PrepareLoadAsync(session, point).ConfigureAwait(false);
                if (loaded.Candidate == null)
                { return Error(loaded.Status.ToString()); }
                current = loaded.Candidate;
                if (op == "start")
                {
                    return _start == null ? Error("NoHost") : Reply(new { baseline, observation = _start(current) });
                }
                if (op is "inspect" or "validate")
                {
                    return Reply(new { baseline, migrated = current.Migrated, fields = Visible(current) });
                }
                if (op == "diff")
                {
                    var other = new SavePoint(Text(input, "otherSlot"), Text(input, "otherPoint"));
                    var compared = await _game.Migration.PrepareLoadAsync(session, other).ConfigureAwait(false);
                    if (compared.Candidate == null)
                    { return Error(compared.Status.ToString()); }
                    return Reply(new { baseline, before = Visible(current), after = Visible(compared.Candidate), cause = "unknown" });
                }
            }
            if (op is not ("construct" or "preview" or "apply"))
            { return Error("UnknownOperation"); }
            if (op == "apply" && input.GetProperty("baseline").GetGuid() != baseline)
            { return Error("Conflict"); }
            var change = current?.Accept() ?? session.Begin(point);
            if (input.TryGetProperty("field", out var requested))
            {
                string name = requested.GetString() ?? throw new JsonException();
                if (!_game.Fields.TryGetValue(name, out var field) || field.Access != FieldAccess.Editable)
                { return Error("Forbidden"); }
                int value = input.GetProperty("value").GetInt32();
                if (value < field.Min || value > field.Max)
                { return Error("Range"); }
                _game.Set(change, session, name, value);
            }
            else if (current?.Migrated != true)
            { return Error("NoChange"); }
            var prepared = await session.CommitAsync(change.ContinueHere()).ConfigureAwait(false);
            if (!prepared.Succeeded)
            { return Error(prepared.Status.ToString()); }
            var verified = await _game.Migration.PrepareLoadAsync(session, point).ConfigureAwait(false);
            if (verified.Candidate == null)
            { return Error(verified.Status.ToString()); }
            var after = Visible(verified.Candidate);
            var before = current == null ? new Dictionary<string, int>() : Visible(current);
            foreach (var other in session.ListPoints())
            {
                var check = await _game.Migration.PrepareLoadAsync(session, other.Point).ConfigureAwait(false);
                if (check.Candidate == null)
                { return Error(check.Status.ToString()); }
            }
            if (op == "preview")
            { return Reply(new { baseline, before, after, migrated = current!.Migrated }); }
            var image = creating ? new ProfileImage(profile, Guid.NewGuid(), Guid.Empty, 1, session.Image.Blocks)
                : source.Next(session.Image.Blocks, true);
            var saved = _sandbox.Publish(image, Durability.Normal, CancellationToken.None);
            if (!saved.Succeeded)
            { return Error(saved.Status.ToString()); }
            _before = result.Image;
            _after = saved.CommitId;
            return Reply(new { baseline = saved.CommitId, before, after });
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
