using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;

namespace AiNative.Config
{
    /// <summary>先解析清单和依赖。宿主按 Groups 读取字节，再用 Bind 构造独立的候选版本。</summary>
    public sealed class ConfigPlan
    {
        private readonly Dictionary<string, string> _hashes = new Dictionary<string, string>(StringComparer.Ordinal);
        public IReadOnlyList<string> Groups { get; }
        public string Version { get; }
        public string Target { get; }
        public int SchemaVersion { get; }

        public ConfigPlan(byte[] manifest, string target, int schemaVersion, params string[] groups)
        {
            using var document = JsonDocument.Parse(manifest);
            JsonElement root = document.RootElement;
            Target = root.GetProperty("target").GetString() ?? "";
            SchemaVersion = root.GetProperty("schemaVersion").GetInt32();
            Version = root.GetProperty("contentVersion").GetString() ?? "";
            using var payload = new MemoryStream();
            using (var writer = new Utf8JsonWriter(payload))
            {
                writer.WriteStartObject();
                var fields = new HashSet<string>();
                foreach (JsonProperty property in root.EnumerateObject())
                {
                    if (!fields.Add(property.Name))
                    { throw new FormatException("Duplicate manifest field."); }
                    if (property.Name != "contentVersion")
                    { property.WriteTo(writer); }
                }
                writer.WriteEndObject();
            }
            if (Target != target || SchemaVersion != schemaVersion || Version != Hash(payload.ToArray()))
            {
                throw new FormatException("Incompatible configuration manifest.");
            }
            var dependencies = new Dictionary<string, string[]>(StringComparer.Ordinal);
            foreach (JsonProperty group in root.GetProperty("groups").EnumerateObject())
            {
                if (group.Name.Length == 0 || group.Name.Any(c => !IsNameCharacter(c)))
                {
                    throw new FormatException("Invalid group name: " + group.Name);
                }
                _hashes.Add(group.Name, group.Value.GetProperty("hash").GetString() ?? "");
                dependencies.Add(group.Name, group.Value.GetProperty("requires").EnumerateArray()
                    .Select(value => value.GetString() ?? "").ToArray());
            }
            var order = new List<string>();
            var visiting = new HashSet<string>();
            void Visit(string name)
            {
                if (order.Contains(name))
                { return; }
                if (!dependencies.TryGetValue(name, out string[]? edges) || !visiting.Add(name))
                {
                    throw new FormatException("Missing or circular group: " + name);
                }
                foreach (string edge in edges)
                { Visit(edge); }
                visiting.Remove(name);
                order.Add(name);
            }
            foreach (string name in groups.Length == 0 ? _hashes.Keys.ToArray() : groups)
            { Visit(name); }
            Groups = order.AsReadOnly();
        }

        private static bool IsNameCharacter(char c) =>
            c >= 'a' && c <= 'z' || c >= 'A' && c <= 'Z' || c >= '0' && c <= '9' || c == '_';

        public static string Hash(byte[] data)
        {
            using SHA256 algorithm = SHA256.Create();
            return BitConverter.ToString(algorithm.ComputeHash(data)).Replace("-", "").ToLowerInvariant();
        }

        /// <summary>校验全部分组后返回只读数据，任何失败均不触碰使用中的版本。</summary>
        public ConfigSet Bind(IReadOnlyDictionary<string, byte[]> files)
        {
            var rows = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (string name in Groups)
            {
                if (!files.TryGetValue(name, out byte[]? data) || Hash(data) != _hashes[name])
                {
                    throw new FormatException("Missing or corrupt configuration group: " + name);
                }
                using var document = JsonDocument.Parse(data);
                foreach (JsonProperty table in document.RootElement.EnumerateObject())
                {
                    if (table.Value.ValueKind != JsonValueKind.Array)
                    { throw new FormatException(table.Name); }
                    rows.Add(table.Name, table.Value.Clone());
                }
            }
            return new ConfigSet(this, rows);
        }
    }

    public sealed class ConfigSet
    {
        private readonly Dictionary<string, JsonElement> _rows;
        public ConfigPlan Plan { get; }

        internal ConfigSet(ConfigPlan plan, Dictionary<string, JsonElement> rows)
        {
            Plan = plan;
            _rows = rows;
        }

        public bool Contains(string name) => _rows.ContainsKey(name);

        public JsonElement.ArrayEnumerator Rows(string table)
        {
            if (!_rows.TryGetValue(table, out JsonElement rows))
            {
                throw new InvalidOperationException("Table not loaded: " + table);
            }
            return rows.EnumerateArray();
        }
    }
}
