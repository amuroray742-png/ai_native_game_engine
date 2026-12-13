using System.Text.Json;
using System.Text.Json.Nodes;

namespace AiNative.Config.Tool;

internal static class Trial
{
    public static object Run(Schema schema, string root, Table table, string key, string name, string json,
        string target, string? trial, string? expected)
    {
        Field field = table.Field(name);
        if (table.Key.Contains(name) || field.Detail != null || table.File == "")
        { throw new Problem("NotEditable", table.Name, name); }
        string original = Path.Combine(root, table.File);
        string hash = ConfigPlan.Hash(File.ReadAllBytes(original));
        if (expected != null && hash != expected)
        { throw new Problem("SourceChanged", original, hash); }
        if (trial != null && Directory.Exists(trial))
        { throw new IOException("Use a new trial directory."); }
        string folder = Path.Combine(root, ".trial-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            foreach (string file in schema.Tables.Select(t => t.File).Where(f => f.Length != 0).Distinct())
            { File.Copy(Path.Combine(root, file), Path.Combine(folder, file)); }
            var before = new Tables(schema);
            before.Import(folder);
            Entry current = before.Get(table, key);
            string path = Path.Combine(folder, table.File);
            JsonNode? value = json == "null" ? null : Values.Strict(json);
            value = new Values(schema).Normalize(field, value, current.Source.At(name));
            if (table.Sheet != "")
            { Workbook.Update(path, table, current.Source, field, value); }
            else
            {
                var rows = Values.Strict(File.ReadAllText(path)).AsArray();
                rows.Single(r => table.Identity(r!.AsObject()) == table.Identity(current.Data))![name] = value;
                File.WriteAllText(path, rows.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n");
            }
            var after = new Tables(schema);
            after.Import(folder);
            var updated = after.Get(table, key).Data[name];
            if (!JsonNode.DeepEquals(updated, value))
            { throw new Problem("WriteMismatch", original, name); }
            var files = Publication.Compile(schema, after, target);
            if (trial != null)
            { Publication.Publish(files, trial); }
            if (expected != null)
            {
                if (ConfigPlan.Hash(File.ReadAllBytes(original)) != expected)
                { throw new Problem("SourceChanged", original, "Refresh the diff."); }
                File.Move(path, original, true);
            }
            return new
            {
                ok = true,
                table = table.Name,
                key,
                field = name,
                old = current.Data[name],
                value = updated,
                sourceHash = hash,
                applied = expected != null,
                trial
            };
        }
        finally { Directory.Delete(folder, true); }
    }

    public static object Diff(Schema schema, Dictionary<string, byte[]> files, string directory)
    {
        var changes = new List<object>();
        foreach (Table table in schema.Tables)
        {
            if (!files.TryGetValue(table.Group, out byte[]? bytes))
            { continue; }
            string old = Path.Combine(directory, table.Group + ".json");
            Dictionary<string, JsonObject> Read(byte[] data) =>
                JsonNode.Parse(data)?[table.Name]?.AsArray().Select(n => n!.AsObject()).ToDictionary(table.Identity) ?? new();
            var previous = File.Exists(old) ? Read(File.ReadAllBytes(old)) : new Dictionary<string, JsonObject>();
            var current = Read(bytes);
            foreach (string key in previous.Keys.Union(current.Keys))
            {
                var left = previous.GetValueOrDefault(key);
                var right = current.GetValueOrDefault(key);
                foreach (Field field in table.Fields)
                {
                    JsonNode? a = left?[field.Name];
                    JsonNode? b = right?[field.Name];
                    if (!JsonNode.DeepEquals(a, b))
                    { changes.Add(new { table = table.Name, key, field = field.Name, old = a, value = b }); }
                }
            }
        }
        return new { ok = true, changes };
    }
}
