using System.Text.Json.Nodes;

namespace AiNative.Config.Tool;

internal sealed record Entry(SourceRow Source, JsonObject Data);

internal sealed class Tables(Schema schema)
{
    private readonly Values _values = new(schema);
    private readonly Dictionary<string, SortedDictionary<string, Entry>> _rows =
        schema.Tables.ToDictionary(t => t.Name, _ => new SortedDictionary<string, Entry>(StringComparer.Ordinal));
    public List<string> Warnings { get; } = new();
    public IEnumerable<Entry> Rows(Table table) => _rows[table.Name].Values;

    public void Import(string directory)
    {
        foreach (Table table in schema.Tables.Where(t => t.File.Length > 0))
        {
            string file = Path.Combine(directory, table.File);
            if (table.Sheet.Length > 0)
            {
                foreach (var row in Workbook.Read(file, table, Warnings))
                { Add(table, row); }
            }
            else
            {
                JsonArray rows = Values.Strict(File.ReadAllText(file)).AsArray();
                for (int i = 0; i < rows.Count; i++)
                { Add(table, new SourceRow(rows[i]!.AsObject(), table.File + $"[{i}]")); }
            }
        }
        CheckReferences();
    }

    private void Add(Table table, SourceRow row)
    {
        foreach (var item in row.Raw)
        {
            if (!table.Fields.Any(f => f.Name == item.Key))
            { throw new Problem("UnknownField", row.Source, item.Key); }
        }
        var data = new JsonObject();
        foreach (Field field in table.Fields.Where(f => f.Detail == null))
        { data.Add(field.Name, _values.Normalize(field, row.Raw[field.Name], row.At(field.Name))); }
        string key = table.Identity(data);
        if (!_rows[table.Name].TryAdd(key, new Entry(row, data)))
        { throw new Problem("DuplicateKey", row.At(table.Key[0]), table.Name + key); }
        foreach (Field field in table.Fields.Where(f => f.Detail != null))
        {
            Table child = schema.Find(field.Detail!);
            if (row.Raw[field.Name] is not JsonArray items)
            { throw new Problem("ExpectedRows", row.At(field.Name), field.Name); }
            for (int i = 0; i < items.Count; i++)
            {
                var detail = items[i]!.DeepClone().AsObject();
                detail.Add(child.Key[0], data[table.Key[0]]!.DeepClone());
                Add(child, new SourceRow(detail, row.At(field.Name) + $"[{i}]"));
            }
        }
    }

    private void CheckReferences()
    {
        foreach (Table table in schema.Tables)
        {
            foreach (Field field in table.Fields.Where(f => f.Ref != null || f.KeyRef != null))
            {
                foreach (Entry entry in Rows(table))
                {
                    string at = entry.Source.At(field.Name);
                    JsonNode? value = entry.Data[field.Name];
                    if (value == null)
                    { continue; }
                    if (value is JsonObject map)
                    {
                        foreach (var item in map)
                        {
                            Reference(field.KeyRef, _values.Key(field.MapKey!, item.Key, at), at);
                            Reference(field.Ref, item.Value!, at);
                        }
                    }
                    else if (value is JsonArray list)
                    {
                        foreach (JsonNode? item in list)
                        { Reference(field.Ref, item!, at); }
                    }
                    else
                    { Reference(field.Ref, value, at); }
                }
            }
        }
    }

    private void Reference(string? target, JsonNode value, string at)
    {
        if (target == null)
        { return; }
        string id = "[" + value.ToJsonString() + "]";
        if (!_rows[target].ContainsKey(id))
        { throw new Problem("MissingReference", at, target + id); }
    }

    public Entry Get(Table table, string key) => _rows[table.Name].TryGetValue(Values.Strict(key).ToJsonString(), out var entry)
        ? entry : throw new Problem("UnknownKey", table.Name, key);

    public JsonObject Project(Table table, string target, HashSet<string> dependencies)
    {
        var fields = table.Fields.Where(f => f.Detail == null && (f.Target == "both" || f.Target == target)).ToArray();
        foreach (var field in fields)
        {
            foreach (string? name in new[] { field.Ref, field.KeyRef })
            {
                if (name == null)
                { continue; }
                var group = schema.Find(name).Group;
                if (group != table.Group)
                { dependencies.Add(group); }
            }
        }
        var rows = new JsonArray();
        foreach (Entry entry in Rows(table))
        {
            var projected = new JsonObject();
            foreach (Field field in fields)
            { projected.Add(field.Name, entry.Data[field.Name]?.DeepClone()); }
            rows.Add(projected);
        }
        return new JsonObject { [table.Name] = rows };
    }
}
