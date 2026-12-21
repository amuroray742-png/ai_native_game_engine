using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace AiNative.Save.Tools
{
    public sealed class ImportPreview
    {
        private readonly ISaveStore _store;
        public ProfileImage Candidate { get; }
        public bool ReplacesExisting => Candidate.RequiresBackup;

        internal ImportPreview(ISaveStore store, ProfileImage image)
        {
            _store = store;
            Candidate = image;
        }

        // The store must protect a replacement under the same write lease as publication.
        public SaveResult Apply(bool confirmReplacement = false) =>
            ReplacesExisting && !confirmReplacement ? new SaveResult(SaveStatus.Conflict) :
            _store.Publish(Candidate, Durability.Normal, CancellationToken.None);
    }

    public static class SavePackage
    {
        private const int MaxBytes = 32 * 1024 * 1024;

        public static string Diagnostics(ProfileImage image) =>
            JsonSerializer.Serialize(new { image.Revision, Blocks = image.Blocks.Count, Bytes = image.Blocks.Values.Sum(x => (long)x.Size) });

        private static string Hash(byte[] data)
        {
            using var sha = SHA256.Create();
            return Convert.ToBase64String(sha.ComputeHash(data));
        }

        // Upgrade a private copy. Visiting one point can change shared state used by another.
        public static async Task<byte[]> ExportCurrentAsync(ProfileImage source, string game, SaveRegistry registry,
            MigrationPlan migration, string? slot = null, string? point = null)
        {
            var sandbox = new MemorySaveStore();
            var copy = new ProfileImage(source.ProfileId, Guid.NewGuid(), Guid.Empty, 1, source.Blocks);
            SaveResult seeded = sandbox.Publish(copy, Durability.Normal, CancellationToken.None);
            if (!seeded.Succeeded)
            { throw new InvalidDataException(seeded.Status.ToString()); }
            var opened = await ProfileSession.OpenProfileAsync(sandbox, registry, source.ProfileId).ConfigureAwait(false);
            ProfileSession session = opened.Session ?? throw new InvalidDataException(opened.Status.ToString());
            var points = session.ListPoints().OrderBy(p => p.Point.Prefix, StringComparer.Ordinal).ToArray();
            Task<PreparedLoad> Prepare(PointSummary? entry) =>
                entry == null ? migration.PrepareProfileAsync(session) : migration.PrepareLoadAsync(session, entry.Point);
            // A profile with preferences or shared progress may have no points at all.
            PointSummary?[] scopes = points.Length == 0 ? new PointSummary?[] { null } : points;
            foreach (PointSummary? entry in scopes)
            {
                var check = await Prepare(entry).ConfigureAwait(false);
                if (check.Candidate == null)
                { throw new InvalidDataException(entry?.Point.Prefix + check.Status); }
                if (check.Candidate.Migrated)
                {
                    var result = await session.CommitAsync(check.Candidate.Accept()).ConfigureAwait(false);
                    if (!result.Succeeded)
                    { throw new InvalidDataException(entry?.Point.Prefix + result.Status); }
                }
            }
            foreach (PointSummary? entry in scopes)
            {
                var final = await Prepare(entry).ConfigureAwait(false);
                if (final.Candidate == null || final.Candidate.Migrated)
                { throw new InvalidDataException("Unstable migration at " + (entry?.Point.Prefix ?? "profile")); }
            }
            return Export(session.Image, game, slot, point);
        }

        public static byte[] Export(ProfileImage image, string game, string? slot = null, string? point = null)
        {
            if (slot == null && point != null)
            { throw new ArgumentException(nameof(slot)); }
            string prefix = slot == null ? "" : "points/" + SaveId.Check(slot) + "/" + (point == null ? "" : SaveId.Check(point) + "/");
            var summaries = image.Blocks.Keys.Where(k => k.StartsWith("points/", StringComparison.Ordinal) &&
                k.StartsWith(prefix, StringComparison.Ordinal) && k.EndsWith("/@summary", StringComparison.Ordinal)).ToArray();
            if (summaries.Length == 0 && (prefix.Length != 0 ||
                !image.Blocks.Keys.Any(k => k.StartsWith("preference/", StringComparison.Ordinal) || k.StartsWith("shared/", StringComparison.Ordinal))))
            { throw new InvalidDataException("No content in requested scope."); }
            foreach (string summary in summaries)
            {
                CheckSummary(image.Blocks[summary]);
                string key = summary.Substring(0, summary.Length - "@summary".Length) + "@structure";
                if (!image.Blocks.TryGetValue(key, out var structure) || !image.Blocks.TryGetValue("@schema", out var schema)
                    || structure.Version != schema.Version)
                { throw new InvalidDataException("Use ExportCurrentAsync to migrate " + key); }
            }
            using var stream = new MemoryStream();
            using (var w = new Utf8JsonWriter(stream))
            {
                w.WriteStartObject();
                w.WriteNumber("format", 1);
                w.WriteString("game", SaveId.Check(game));
                w.WriteString("prefix", prefix);
                w.WriteStartObject("blocks");
                foreach (var pair in image.Blocks.OrderBy(x => x.Key, StringComparer.Ordinal))
                {
                    if (!pair.Key.StartsWith(prefix, StringComparison.Ordinal) || pair.Key.StartsWith("trash/", StringComparison.Ordinal))
                    { continue; }
                    w.WriteStartObject(pair.Key);
                    w.WriteNumber("version", pair.Value.Version);
                    w.WriteBase64String("data", pair.Value.CopyBytes());
                    w.WriteEndObject();
                }
                w.WriteEndObject();
                w.WriteEndObject();
            }
            byte[] body = stream.ToArray();
            byte[] package = JsonSerializer.SerializeToUtf8Bytes(new { digest = Hash(body), body });
            if (package.Length > MaxBytes)
            { throw new InvalidDataException("Package size"); }
            return package;
        }

        // Accept only registered, current-version data. The game checks references and cross-module rules.
        public static ImportPreview Preview(byte[] package, string game, ISaveStore store, string target,
            SaveRegistry registry, Predicate<ProfileImage> validate)
        {
            string prefix;
            Dictionary<string, SaveBlock> imported;
            try
            {
                (prefix, imported) = ReadPackage(package, game, registry);
            }
            catch (Exception error) when (error is JsonException or FormatException or KeyNotFoundException or
                InvalidOperationException or ArgumentException or OverflowException)
            {
                throw new InvalidDataException("Malformed save package.", error);
            }
            SaveResult existing = store.Read(SaveId.Check(target));
            if (!existing.Succeeded && existing.Status != SaveStatus.NotFound)
            { throw new IOException(existing.Status.ToString()); }
            var previous = existing.Image;
            if (previous != null && !registry.CanOpen(previous))
            { throw new InvalidDataException("Newer target profile"); }
            var blocks = new Dictionary<string, SaveBlock>(imported);
            if (prefix.Length > 0 && previous != null)
            {
                if (!registry.HasCurrentProfileStructure(previous))
                { throw new InvalidDataException("Migrate the target profile before partial import"); }
                foreach (var pair in previous.Blocks)
                {
                    if (!pair.Key.StartsWith(prefix, StringComparison.Ordinal))
                    { blocks.Add(pair.Key, pair.Value); }
                }
            }
            if (blocks.TryGetValue("@schema", out var version) && version.Version != registry.StructureVersion)
            { throw new InvalidDataException("Structure"); }
            blocks["@schema"] = new SaveBlock(registry.StructureVersion, Array.Empty<byte>());
            if (blocks.TryGetValue("@continue", out var cursor))
            {
                string position = Encoding.UTF8.GetString(cursor.CopyBytes());
                if (prefix.Length > 0 && position.StartsWith(prefix, StringComparison.Ordinal) && !blocks.ContainsKey(position + "@summary"))
                { blocks.Remove("@continue"); }
                else if (!position.StartsWith("points/", StringComparison.Ordinal) || !blocks.ContainsKey(position + "@summary"))
                { throw new InvalidDataException("Invalid continue point"); }
            }
            var candidate = previous?.Next(blocks, true) ?? new ProfileImage(target, Guid.NewGuid(), Guid.Empty, 1, blocks);
            if (!registry.ValidSubmission(candidate) || !validate(candidate))
            { throw new InvalidDataException("Game validation failed"); }
            return new ImportPreview(store, candidate);
        }

        private static (string Prefix, Dictionary<string, SaveBlock> Blocks) ReadPackage(
            byte[] package, string game, SaveRegistry registry)
        {
            if (package.Length > MaxBytes)
            { throw new InvalidDataException("Package size"); }
            using var envelope = JsonDocument.Parse(package);
            var root = envelope.RootElement;
            byte[] bytes = root.GetProperty("body").GetBytesFromBase64();
            if (Hash(bytes) != root.GetProperty("digest").GetString())
            { throw new InvalidDataException("Checksum"); }
            using var data = JsonDocument.Parse(bytes);
            var content = data.RootElement;
            if (content.GetProperty("format").GetInt32() != 1 || content.GetProperty("game").GetString() != SaveId.Check(game))
            { throw new InvalidDataException("Wrong game or version"); }
            string prefix = content.GetProperty("prefix").GetString() ?? throw new InvalidDataException();
            if (prefix.Length != 0)
            {
                string[] parts = prefix.Split('/');
                if (parts.Length is < 3 or > 4 || parts[0] != "points" || parts[parts.Length - 1] != "")
                { throw new InvalidDataException("Scope"); }
                SaveId.Check(parts[1]);
                if (parts.Length == 4)
                { SaveId.Check(parts[2]); }
            }
            var imported = new Dictionary<string, SaveBlock>(StringComparer.Ordinal);
            var points = new HashSet<string>(StringComparer.Ordinal);
            var modules = registry.Modules.ToDictionary(m => m.Id);
            foreach (var property in content.GetProperty("blocks").EnumerateObject())
            {
                string key = property.Name;
                if (!key.StartsWith(prefix, StringComparison.Ordinal))
                { throw new InvalidDataException("Outside scope"); }
                var block = new SaveBlock(property.Value.GetProperty("version").GetInt32(),
                    property.Value.GetProperty("data").GetBytesFromBase64());
                Validate(key, block, registry.StructureVersion, modules, points);
                imported.Add(key, block);
            }
            if (points.Count == 0 && (prefix.Length > 0 || !imported.Keys.Any(k =>
                k.StartsWith("preference/", StringComparison.Ordinal) || k.StartsWith("shared/", StringComparison.Ordinal))))
            { throw new InvalidDataException("Empty package"); }
            if (points.Any(p => !imported.ContainsKey(p + "@summary") ||
                !imported.ContainsKey(p + "@structure") || !modules.Values.Any(m => m.Scope == SaveScope.Point && imported.ContainsKey(p + m.Id))))
            { throw new InvalidDataException("Incomplete point"); }
            return (prefix, imported);
        }

        private static void CheckSummary(SaveBlock value)
        {
            if (value.Version != 1)
            { throw new InvalidDataException("Unsupported point summary version"); }
            if (value.Size > PointSummary.MaxUtf8Bytes)
            { throw new InvalidDataException("Point summary exceeds the UTF-8 byte limit."); }
            try
            { new UTF8Encoding(false, true).GetCharCount(value.CopyBytes()); }
            catch (DecoderFallbackException error) { throw new InvalidDataException("Invalid UTF-8 point summary.", error); }
        }

        private static void Validate(string key, SaveBlock value, int version, Dictionary<string, SaveModule> modules, HashSet<string> points)
        {
            string[] parts = key.Split('/');
            if (key == "@schema" && value.Version == version && value.Size == 0)
            { return; }
            if (key == "@display" && value.Version == 1 && value.Size is > 0 and <= 1024)
            {
                string name = new UTF8Encoding(false, true).GetString(value.CopyBytes());
                if (!string.IsNullOrWhiteSpace(name) && !name.Any(char.IsControl))
                { return; }
            }
            if (key == "@continue" && value.Version == 1)
            { return; }
            if (parts.Length == 2 && parts[0] == "@awards" && value.Version == 1 && value.Size == 0)
            { SaveId.Check(parts[1]); return; }
            if (parts.Length == 4 && parts[0] == "points")
            {
                var point = new SavePoint(parts[1], parts[2]);
                points.Add(point.Prefix);
                if (parts[3] == "@summary")
                { CheckSummary(value); return; }
                if (parts[3] is "@created" or "@updated" && value.Version == 1 && value.Size <= 16 &&
                    long.TryParse(Encoding.ASCII.GetString(value.CopyBytes()), NumberStyles.None, CultureInfo.InvariantCulture, out long time)
                    && time <= DateTimeOffset.MaxValue.ToUnixTimeMilliseconds())
                { return; }
                if (parts[3] == "@structure" && value.Version == version && value.Size == 0)
                { return; }
                if (modules.TryGetValue(parts[3], out var data) && data.Scope == SaveScope.Point)
                { data.Validate(value); return; }
            }
            if (parts.Length == 2 && modules.TryGetValue(parts[1], out var shared) &&
                shared.Scope != SaveScope.Point && shared.Key(new SavePoint("unused", "unused")) == key)
            { shared.Validate(value); return; }
            throw new InvalidDataException("Unexpected block");
        }
    }
}
