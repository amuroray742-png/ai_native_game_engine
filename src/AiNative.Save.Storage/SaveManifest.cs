using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Linq;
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
            // SaveBlock 不可变。同一份正文可能有不同版本，只在本次打开内共享同版本的块。
            var loaded = new Dictionary<(int Version, string Hash), SaveBlock>();
            foreach (var member in _blocks)
            {
                if (omitTrash && member.Key.StartsWith("trash/", StringComparison.Ordinal))
                { continue; }
                if (!loaded.TryGetValue(member.Value, out var block))
                {
                    block = new SaveBlock(member.Value.Version, VerifiedBytes(directory, member.Value.Hash));
                    loaded.Add(member.Value, block);
                }
                blocks.Add(member.Key, block);
            }
            return new ProfileImage(ProfileId, CommitId, ParentId, Revision, blocks);
        }

        // 只在本次独占租约内复用。即使候选删除或替换了某个块，也要验证父代原件。
        internal Dictionary<string, string> VerifyForPublish(string directory, ProfileImage candidate)
        {
            var unchanged = new Dictionary<string, string>(StringComparer.Ordinal);
            // 按组读取，避免同时保留所有父代正文。每个逻辑键仍独立比较。
            foreach (var group in _blocks.GroupBy(m => m.Value))
            {
                var (version, hash) = group.Key;
                string path = Path.Combine(directory, hash);
                using var file = File.OpenRead(path);
                long size = file.Length;
                if (size > int.MaxValue)
                { throw new InvalidDataException(); }
                // 删除、换版本或长度不符时仍校验父代，避免按损坏文件的长度申请内存。
                if (!group.Any(m => candidate.Blocks.TryGetValue(m.Key, out var block) &&
                    block.Version == version && block.Size == size))
                {
                    VerifyStream(file, hash);
                    continue;
                }
                int length = (int)size;
                byte[] bytes = ArrayPool<byte>.Shared.Rent(length);
                try
                {
                    ReadVerified(file, bytes, length, hash);
                    foreach (var member in group)
                    {
                        if (candidate.Blocks.TryGetValue(member.Key, out var block) &&
                            block.SameContent(version, bytes.AsSpan(0, length)))
                        { unchanged.Add(member.Key, hash); }
                    }
                }
                finally
                { ArrayPool<byte>.Shared.Return(bytes, clearArray: true); }
            }
            return unchanged;
        }

        private static void ReadVerified(Stream file, byte[] buffer, int length, string hash)
        {
            int offset = 0;
            while (offset < length)
            {
                int read = file.Read(buffer, offset, length - offset);
                if (read == 0)
                { throw new InvalidDataException(); }
                offset += read;
            }
            // 租用的数组可能更大。只对文件正文计算摘要，并拒绝读取期间追加的字节。
            if (file.ReadByte() != -1 || SaveSha256.Compute(buffer, length) != hash)
            { throw new InvalidDataException(); }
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

        internal static string Digest(byte[] bytes) => SaveSha256.Compute(bytes, bytes.Length);

        // Verification during publication does not need to materialize a second ProfileImage.
        internal static void VerifyFile(string path, string hash)
        {
            using var stream = File.OpenRead(path);
            VerifyStream(stream, hash);
        }

        private static void VerifyStream(Stream stream, string hash)
        {
            if (SaveSha256.Compute(stream) != hash)
            { throw new InvalidDataException(); }
        }

        internal void VerifyBlocks(string directory)
        {
            foreach (string hash in _blocks.Values.Select(block => block.Hash).Distinct(StringComparer.Ordinal))
            { VerifyFile(Path.Combine(directory, hash), hash); }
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
