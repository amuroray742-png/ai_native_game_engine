using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;

namespace AiNative.Save.Storage
{
    internal sealed class SaveManifest
    {
        internal string Hash { get; }
        internal string Previous { get; }
        internal string ProfileId { get; }
        internal Guid CommitId { get; }
        internal Guid ParentId { get; }
        internal long Revision { get; }
        private readonly Dictionary<string, (int Version, string Hash)> _blocks = new();
        internal IEnumerable<string> References => _blocks.Values.Select(v => v.Hash).Prepend(Hash);

        private SaveManifest(string hash, string profile, JsonElement root)
        {
            Hash = hash;
            ProfileId = profile;
            CommitId = root.GetProperty("id").GetGuid();
            ParentId = root.GetProperty("parent").GetGuid();
            Revision = root.GetProperty("revision").GetInt64();
            Previous = root.GetProperty("previous").GetString() ?? throw new InvalidDataException();
            if (Revision < 1 || CommitId == Guid.Empty || CommitId == ParentId ||
                (Revision == 1) != (ParentId == Guid.Empty) || (Revision == 1) != (Previous.Length == 0))
            {
                throw new InvalidDataException("Invalid commit lineage.");
            }
            if (Previous.Length != 0)
            {
                CheckedHash(Previous);
            }
            foreach (JsonProperty member in root.GetProperty("blocks").EnumerateObject())
            {
                string key = member.Value.GetProperty("hash").GetString() ?? throw new InvalidDataException();
                int version = member.Value.GetProperty("version").GetInt32();
                if (version < 1)
                {
                    throw new InvalidDataException("Invalid block version.");
                }
                _blocks.Add(member.Name, (version, CheckedHash(key)));
            }
        }

        // 父链的可信度由清单摘要和提交身份决定。只在读取该代时校验它的正文。
        internal ProfileImage Open(string directory, bool omitTrash = false)
        {
            var blocks = new Dictionary<string, SaveBlock>();
            foreach (var member in _blocks)
            {
                if (omitTrash && member.Key.StartsWith("trash/", StringComparison.Ordinal))
                { continue; }
                blocks.Add(member.Key, new SaveBlock(member.Value.Version, VerifiedBytes(directory, member.Value.Hash)));
            }
            return new ProfileImage(ProfileId, CommitId, ParentId, Revision, blocks);
        }

        // 只在本次独占租约内复用。即使候选删除或替换了某个块，也要验证父代原件。
        internal Dictionary<string, string> VerifyForPublish(string directory, ProfileImage candidate)
        {
            var unchanged = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var member in _blocks)
            {
                var (version, hash) = member.Value;
                byte[] bytes = VerifiedBytes(directory, hash);
                if (candidate.Blocks.TryGetValue(member.Key, out var block) &&
                    block.SameContent(new SaveBlock(version, bytes)))
                {
                    unchanged.Add(member.Key, hash);
                }
            }
            return unchanged;
        }

        internal string[] Trash => _blocks.Keys.Where(k => k.StartsWith("trash/", StringComparison.Ordinal)).ToArray();

        internal ProfileSummary Summary(string directory)
        {
            var metadata = new Dictionary<string, SaveBlock>();
            foreach (var pair in _blocks)
            {
                if (pair.Key == "@display" || (pair.Key.StartsWith("points/", StringComparison.Ordinal) &&
                    pair.Key.IndexOf("/@", StringComparison.Ordinal) >= 0))
                {
                    metadata.Add(pair.Key, new SaveBlock(pair.Value.Version, VerifiedBytes(directory, pair.Value.Hash)));
                }
            }
            return new ProfileSummary(ProfileId, SaveStatus.Success, CommitId, metadata);
        }

        internal static string Digest(byte[] bytes)
        {
            using SHA256 sha = SHA256.Create();
            return BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "");
        }

        // Verification during publication does not need to materialize a second ProfileImage.
        internal static void VerifyFile(string path, string hash)
        {
            using var stream = File.OpenRead(path);
            using SHA256 sha = SHA256.Create();
            if (BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "") != hash)
            { throw new InvalidDataException(); }
        }

        internal void VerifyBlocks(string directory)
        {
            foreach (var block in _blocks.Values)
            { VerifyFile(Path.Combine(directory, block.Hash), block.Hash); }
        }

        internal static string CheckedHash(string key)
        {
            if (key.Length != 64 || !Array.TrueForAll(key.ToCharArray(), Uri.IsHexDigit))
            {
                throw new InvalidDataException();
            }
            return key;
        }

        internal static byte[] Encode(ProfileImage image, string previous, Action<string, byte[]>? write,
            IReadOnlyDictionary<string, string>? unchanged = null, CancellationToken cancellation = default)
        {
            using var stream = new MemoryStream();
            using (var json = new Utf8JsonWriter(stream))
            {
                json.WriteStartObject();
                json.WriteNumber("format", 1);
                json.WriteString("profile", image.ProfileId);
                json.WriteString("id", image.CommitId);
                json.WriteString("parent", image.ParentId);
                json.WriteString("previous", previous);
                json.WriteNumber("revision", image.Revision);
                json.WriteStartObject("blocks");
                foreach (var entry in image.Blocks)
                {
                    cancellation.ThrowIfCancellationRequested();
                    if (unchanged == null || !unchanged.TryGetValue(entry.Key, out string hash))
                    {
                        byte[] bytes = entry.Value.CopyBytes();
                        hash = Digest(bytes);
                        cancellation.ThrowIfCancellationRequested();
                        write?.Invoke(hash, bytes);
                    }
                    json.WriteStartObject(entry.Key);
                    json.WriteString("hash", hash);
                    json.WriteNumber("version", entry.Value.Version);
                    json.WriteEndObject();
                }
                json.WriteEndObject();
                json.WriteEndObject();
            }
            return stream.ToArray();
        }

        internal static SaveManifest Load(string directory, string profile, string hash)
        {
            byte[] content = VerifiedBytes(directory, hash);
            try
            {
                return Decode(profile, hash, content);
            }
            catch (Exception error) when (error is KeyNotFoundException or FormatException or InvalidOperationException or ArgumentException)
            {
                throw new InvalidDataException("Malformed save manifest.", error);
            }
        }

        private static SaveManifest Decode(string profile, string hash, byte[] content)
        {
            using JsonDocument doc = JsonDocument.Parse(content);
            JsonElement root = doc.RootElement;
            if (root.GetProperty("format").GetInt32() != 1)
            {
                throw new NotSupportedException("Unknown save format.");
            }
            if (root.GetProperty("profile").GetString() != profile)
            {
                throw new InvalidDataException();
            }
            return new SaveManifest(hash, profile, root);
        }

        private static byte[] VerifiedBytes(string directory, string hash)
        {
            byte[] bytes = File.ReadAllBytes(Path.Combine(directory, CheckedHash(hash)));
            if (Digest(bytes) != hash)
            {
                throw new InvalidDataException();
            }
            return bytes;
        }
    }
}
