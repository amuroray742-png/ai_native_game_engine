using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace AiNative.Config.Tool;

internal sealed class Schema
{
    public required int SchemaVersion { get; init; }
    public required string Namespace { get; init; }
    public Dictionary<string, string[]> Enums { get; init; } = new();
    public LocalizationSettings? Localization { get; init; }
    public required Table[] Tables { get; init; }

    public static Schema Read(string path)
    {
        var options = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
            AllowDuplicateProperties = false
        };
        var schema = JsonSerializer.Deserialize<Schema>(File.ReadAllBytes(path), options)
            ?? throw new FormatException("Missing schema.");
        schema.Check();
        return schema;
    }

    private static void Names(IEnumerable<string> names)
    {
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string name in names)
        {
            if (!Regex.IsMatch(name, @"^[A-Za-z][A-Za-z0-9_]*\z") || !used.Add(name))
            {
                throw new FormatException("Invalid or duplicate identifier: " + name);
            }
        }
    }

    private void Check()
    {
        if (SchemaVersion < 1 || Tables.Length == 0)
        { throw new FormatException("Invalid schema version or empty schema."); }
        Names(Namespace.Split('.'));
        Names(Enums.Keys.Concat(Tables.Select(t => t.Name)));
        Names(Tables.Select(t => t.Group).Distinct());
        foreach (var entry in Enums)
        { Names(entry.Value); }
        foreach (Table child in Tables.Where(t => t.File == ""))
        {
            var parents = Tables.Where(t => t.Fields.Any(f => f.Detail == child.Name)).ToArray();
            if (parents.Length != 1 || parents[0].Fields.Count(f => f.Detail == child.Name) != 1 ||
                parents[0].File == "" || (parents[0].Target != "both" && child.Target != parents[0].Target))
            { throw new FormatException("Ambiguous or incompatible detail: " + child.Name); }
        }
        var sources = new HashSet<(string, string)>();
        foreach (Table table in Tables)
        {
            Names(table.Fields.Select(f => f.Name));
            Names(table.Indexes);
            if (table.Name is "SchemaVersion" or "GameConfigs" ||
                table.Fields.Any(f => string.Equals(f.Name, table.Name + "Config", StringComparison.OrdinalIgnoreCase)))
            { throw new FormatException("Reserved type or member in " + table.Name); }
            if (string.Equals(table.Group, "manifest", StringComparison.OrdinalIgnoreCase))
            { throw new FormatException("Reserved group: manifest"); }
            if (table.Target is not ("both" or "client" or "server") || (table.File != "" && (!sources.Add((table.File, table.Sheet)) ||
                (Path.GetFileName(table.File) != table.File || table.File.Contains('\\') ||
                 Path.GetExtension(table.File) is not (".xlsx" or ".json") ||
                 (table.File.EndsWith(".xlsx") != (table.Sheet.Length > 0))))))
            { throw new FormatException("Invalid or repeated source: " + table.Name); }
            if (table.Key.Length == 0 || table.Key.Distinct().Count() != table.Key.Length)
            { throw new FormatException("Invalid key: " + table.Name); }
            foreach (string name in table.Key.Concat(table.Indexes))
            {
                Field field = table.Field(name);
                if (field.Nullable || field.Target != "both" || !Scalar(field.Type))
                { throw new FormatException("Invalid key/index: " + name); }
            }
            foreach (Field field in table.Fields)
            {
                if (field.Target is not ("both" or "client" or "server") ||
                    (field.Nullable && field.Default != null) || (field.Min > field.Max))
                { throw new FormatException("Invalid declaration: " + field.Name); }
                if (field.Detail != null)
                {
                    Table child = Find(field.Detail);
                    if (child.File != "" || field.Type != "rows" || table.Key.Length != 1 ||
                        field.Target != "both" || child.Field(child.Key[0]).Type != table.Field(table.Key[0]).Type)
                    { throw new FormatException("Invalid inline detail: " + field.Name); }
                    continue;
                }
                if (!Scalar(field.Element) || (field.MapKey != null && field.MapKey is not ("int" or "string") &&
                    !Enums.ContainsKey(field.MapKey)) || (field.KeyRef != null && field.MapKey == null))
                { throw new FormatException("Invalid type: " + field.Type); }
                string side = field.Target == "both" ? table.Target : field.Target;
                CheckReference(field.Ref, field.Element, side);
                if (field.KeyRef != null)
                { CheckReference(field.KeyRef, field.MapKey!, side); }
            }
        }
    }

    private bool Scalar(string type) => type is "int" or "long" or "float" or "bool" or "string" || Enums.ContainsKey(type);

    private void CheckReference(string? target, string type, string side)
    {
        if (target == null)
        { return; }
        Table table = Find(target);
        if (table.Key.Length != 1 || table.Field(table.Key[0]).Type != type ||
            (table.Target != "both" && table.Target != side))
        { throw new FormatException("Incompatible reference to " + target); }
    }

    public Table Find(string name) => Tables.SingleOrDefault(t => t.Name == name)
        ?? throw new FormatException("Unknown table: " + name);
}

internal sealed class Table
{
    public required string Name { get; init; }
    public required string Group { get; init; }
    public string Target { get; init; } = "both";
    public string File { get; init; } = "";
    public string Sheet { get; init; } = "";
    public required string[] Key { get; init; }
    public string[] Indexes { get; init; } = Array.Empty<string>();
    public required Field[] Fields { get; init; }
    public Field Field(string name) => Fields.SingleOrDefault(f => f.Name == name)
        ?? throw new FormatException($"Unknown field: {Name}.{name}");
    public string Identity(JsonObject row) => new JsonArray(Key.Select(k => row[k]?.DeepClone()).ToArray()).ToJsonString();
}

internal sealed class Field
{
    public required string Name { get; init; }
    public required string Type { get; init; }
    public string Title { get; init; } = "";
    public string Note { get; init; } = "";
    public string Unit { get; init; } = "";
    public string Target { get; init; } = "both";
    public string? Ref { get; init; }
    public string? KeyRef { get; init; }
    public string? Detail { get; init; }
    public bool Nullable { get; init; }
    public JsonNode? Default { get; init; }
    public decimal? Min { get; init; }
    public decimal? Max { get; init; }
    public bool Array => Type.EndsWith("[]", StringComparison.Ordinal);
    public string? MapKey => Type.StartsWith("Dictionary<") && Type.EndsWith('>') && Type.Count(c => c == ',') == 1 ?
        Type[11..Type.IndexOf(',')].Trim() : null;
    public string Element => Array ? Type[..^2] : MapKey == null ? Type : Type[(Type.IndexOf(',') + 1)..^1].Trim();
    public string[] Header(Table table)
    {
        var parts = new List<string> { Nullable ? "可空" : Default == null ? "必填" : "默认 " + Default.ToJsonString() };
        if (table.Key.Contains(Name))
        { parts.Add("主键"); }
        if (Min.HasValue)
        { parts.Add(">=" + Min); }
        if (Max.HasValue)
        { parts.Add("<=" + Max); }
        if (Ref != null)
        { parts.Add("ref:" + Ref); }
        if (KeyRef != null)
        { parts.Add("key:" + KeyRef); }
        if (Detail != null)
        { parts.Add("rows:" + Detail); }
        if (Unit != "")
        { parts.Add(Unit); }
        return new[] { Title, Name, Type, string.Join(" ", parts), Target, Note };
    }
}
