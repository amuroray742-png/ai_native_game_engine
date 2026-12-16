using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;

namespace AiNative.Save.Storage
{
    internal sealed class SaveManifest
    {
        internal string Hash { get; }
        internal string Previous { get; }
        internal ProfileImage Image { get; }
        internal IReadOnlyList<string> References { get; }

        private SaveManifest(string hash, string previous, ProfileImage image, List<string> references)
        {
            Hash = hash;
            Previous = previous;
            Image = image;
            References = references;
        }

        internal static string Digest(byte[] bytes)
        {
            using SHA256 sha = SHA256.Create();
            return BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "");
        }

        internal static string CheckedHash(string key)
        {
            if (key.Length != 64 || !Array.TrueForAll(key.ToCharArray(), Uri.IsHexDigit))
            {
                throw new InvalidDataException();
            }
            return key;
        }

        internal static byte[] Encode(ProfileImage image, string previous, Action<string, byte[]> write)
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
                    byte[] bytes = entry.Value.CopyBytes();
                    string hash = Digest(bytes);
                    write(hash, bytes);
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
                return Decode(directory, profile, hash, content);
            }
            catch (Exception error) when (error is KeyNotFoundException or FormatException or InvalidOperationException or ArgumentException)
            {
                throw new InvalidDataException("Malformed save manifest.", error);
            }
        }

        private static SaveManifest Decode(string directory, string profile, string hash, byte[] content)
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
            var blocks = new Dictionary<string, SaveBlock>();
            var references = new List<string> { hash };
            foreach (JsonProperty member in root.GetProperty("blocks").EnumerateObject())
            {
                string key = member.Value.GetProperty("hash").GetString() ?? throw new InvalidDataException();
                references.Add(key);
                blocks.Add(member.Name, new SaveBlock(member.Value.GetProperty("version").GetInt32(), VerifiedBytes(directory, key)));
            }
            var image = new ProfileImage(profile, root.GetProperty("id").GetGuid(), root.GetProperty("parent").GetGuid(),
                root.GetProperty("revision").GetInt64(), blocks);
            string previous = root.GetProperty("previous").GetString() ?? throw new InvalidDataException();
            return new SaveManifest(hash, previous.Length == 0 ? previous : CheckedHash(previous), image, references);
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
