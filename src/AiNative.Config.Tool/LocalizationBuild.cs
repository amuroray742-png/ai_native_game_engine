using System.Text.Json;
using System.Text.RegularExpressions;
using AiNative.Localization;

namespace AiNative.Config.Tool;

internal sealed class LocalizationSettings
{
    public required string[] Languages { get; init; }
    public required string SourceLanguage { get; init; }
    public required Dictionary<string, string> Roles { get; init; }
    public Dictionary<string, string[]> Fallbacks { get; init; } = new();
    public Dictionary<string, string[]> RequiredCategories { get; init; } = new();

    public static LocalizationSettings Resolve(Schema schema)
    {
        if (schema.Localization != null)
        { return schema.Localization; }
        Table table = schema.Find("Strings");
        if (schema.Tables.Length != 1 || table.Fields.Any(f => f.Type != "string"))
        { throw new FormatException("Expected a single Strings table or explicit localization settings."); }
        string[] languages = table.Fields.Where(f => f.Name != "id").Select(f => f.Name.Replace('_', '-')).ToArray();
        return new LocalizationSettings
        {
            Languages = languages,
            SourceLanguage = languages.First(),
            Roles = new() { ["Strings"] = "Strings" }
        };
    }
}

internal sealed class LocalizationBuild
{
    private readonly LocalizationSettings _settings;
    private readonly string[] _columns;
    private readonly Dictionary<string, Entry> _strings = new();
    private readonly Dictionary<string, List<Entry>> _parameters = new();
    private readonly Dictionary<string, List<Entry>> _variants = new();
    private readonly Dictionary<TextVariant, string> _variantCells = new();
    private readonly Dictionary<TextParameter, string> _parameterCells = new();
    private readonly Tables _tables;
    private readonly bool _strict;
    private readonly List<string> _missing = new();

    internal LocalizationBuild(Schema schema, Tables tables, bool strict)
    {
        _tables = tables;
        _strict = strict;
        _settings = LocalizationSettings.Resolve(schema);
        _columns = _settings.Languages.Select(code => code.Replace('-', '_')).ToArray();
        if (!_settings.Languages.Contains(_settings.SourceLanguage) || _settings.Roles.Count != schema.Tables.Length ||
            _settings.RequiredCategories.Keys.Except(_settings.Languages).Any() || _columns.Contains("id"))
        { throw new FormatException("Invalid language, source or table declaration."); }
        foreach (Table table in schema.Tables)
        {
            string role = _settings.Roles[table.Name];
            string[] names = role switch
            {
                "Strings" => ["id", .. _columns],
                "Parameters" => ["id", "position", "name", "role", "valueType"],
                "Variants" => ["id", "language", "parameter", "match", "value", "text"],
                _ => throw new FormatException("Unknown role: " + role)
            };
            if (table.Target != "client" || table.Sheet.Length == 0 || table.Fields.Any(f => f.Target != "both") ||
                names.Any(n => table.Field(n).Type != (role == "Parameters" && n == "position" ? "int" : "string")) ||
                (role == "Strings" && !table.Key.SequenceEqual(["id"])))
            { throw new FormatException("Invalid localization table: " + table.Name); }
            if (role == "Variants")
            {
                foreach (var field in table.Fields)
                {
                    var match = Regex.Match(field.Name, @"^(parameter|match|value)([0-9]+)$");
                    if (!match.Success)
                    { continue; }
                    foreach (string part in new[] { "parameter", "match", "value" })
                    {
                        if (table.Field(part + match.Groups[2].Value).Type != "string")
                        { throw new FormatException("Expected string condition: " + field.Name); }
                    }
                }
            }
            foreach (Entry entry in tables.Rows(table))
            {
                string key = Read(entry, "id");
                if (!Regex.IsMatch(key, @"^[A-Z][a-zA-Z0-9_]*\z") || key == "TextKeys")
                { throw new Problem("InvalidTextKey", entry.Source.At("id"), key); }
                if (role == "Strings")
                {
                    if (!_strings.TryAdd(key, entry))
                    { throw new Problem("DuplicateKey", entry.Source.At("id"), key + " " + _strings[key].Source.At("id")); }
                    continue;
                }
                var index = role == "Parameters" ? _parameters : _variants;
                if (!index.TryGetValue(key, out var items))
                { index[key] = items = new(); }
                items.Add(entry);
            }
        }
        foreach (var pair in _parameters.Concat(_variants))
        {
            if (!_strings.ContainsKey(pair.Key))
            { throw new Problem("UnknownTextKey", pair.Value[0].Source.At("id"), pair.Key); }
        }
    }

    private static string Read(Entry entry, string name) => entry.Data[name]?.ToString() ?? "";

    private void Missing(string at, string label)
    {
        if (_strict)
        { throw new Problem("MissingTranslation", at, label); }
        _missing.Add(label);
        _tables.Warnings.Add(at + " " + label);
    }

    private TextParameter Parameter(Entry entry, int slot)
    {
        if (Read(entry, "position") != slot.ToString())
        { throw new Problem("InvalidPosition", entry.Source.At("position"), "Expected " + slot); }
        var parameter = new TextParameter
        {
            Name = Read(entry, "name"),
            Type = Read(entry, "valueType"),
            Role = Read(entry, "role") switch
            {
                "显示" => "display",
                "数量" => "plural",
                "条件" => "select",
                _ => throw new Problem("InvalidRole", entry.Source.At("role"), Read(entry, "role"))
            }
        };
        _parameterCells.Add(parameter, entry.Source.At("name"));
        return parameter;
    }

    private TextVariant Variant(Entry entry)
    {
        string language = Read(entry, "language");
        if (!_settings.Languages.Contains(language))
        { throw new Problem("UnknownLanguage", entry.Source.At("language"), language); }
        var tests = new List<TextCondition>();
        foreach (string name in entry.Data.Select(p => p.Key).Where(n => Regex.IsMatch(n, @"^parameter\d*$")))
        {
            string suffix = name["parameter".Length..];
            string parameter = Read(entry, name);
            string match = Read(entry, "match" + suffix);
            string value = Read(entry, "value" + suffix);
            if (parameter == "" && match == "" && value == "")
            { continue; }
            if (parameter == "" || match == "" || value == "")
            { throw new Problem("IncompleteCondition", entry.Source.At(parameter == "" ? name : (match == "" ? "match" : "value") + suffix), parameter); }
            tests.Add(new TextCondition
            {
                Parameter = parameter,
                Value = value,
                Match = match switch
                {
                    "指定数量" => "exact",
                    "数量类别" => "plural",
                    "条件值" => "select",
                    _ => throw new Problem("InvalidMatch", entry.Source.At("match" + suffix), match)
                }
            });
        }
        return new TextVariant
        {
            Language = language,
            Text = Read(entry, "text"),
            Conditions = tests.OrderBy(t => t.Parameter, StringComparer.Ordinal).ToArray(),
            Omit = Read(entry, "omit").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
        };
    }

    private TranslationRow Row(string key)
    {
        var entry = _strings[key];
        var values = _columns.Select(c => Read(entry, c)).ToArray();
        var parameters = (_parameters.GetValueOrDefault(key) ?? []).OrderBy(e => e.Data["position"]!.GetValue<int>())
            .Select((e, i) => Parameter(e, i)).ToArray();
        var branches = new List<TextVariant>();
        foreach (var item in _variants.GetValueOrDefault(key) ?? [])
        {
            var variant = Variant(item);
            _variantCells.Add(variant, item.Source.At("text"));
            if (string.IsNullOrWhiteSpace(variant.Text))
            { Missing(item.Source.At("text"), key + "/" + variant.Language + "/variant"); }
            else
            { branches.Add(variant); }
        }
        foreach (var pair in _settings.RequiredCategories)
        {
            foreach (var parameter in parameters.Where(p => p.Role == "plural"))
            {
                var provided = branches.Where(v => v.Language == pair.Key && v.Conditions.Length == 1)
                    .SelectMany(v => v.Conditions).Where(t => t.Match == "plural" && t.Parameter == parameter.Name);
                foreach (string category in pair.Value.Except(provided.Select(t => t.Value)).Except(["other"]))
                { Missing(entry.Source.At(pair.Key.Replace('-', '_')), key + "/" + parameter.Name + "/" + category); }
            }
        }
        return new TranslationRow
        {
            Key = key,
            Values = values,
            Extended = parameters.Length > 0 || branches.Count > 0 || values.Any(v => Regex.IsMatch(v, @"(?<!\{)(?:\{\{)*\{@")),
            Parameters = parameters,
            Variants = branches.ToArray()
        };
    }

    internal object Run(string? output)
    {
        var data = new TranslationTable
        {
            FormatVersion = 2,
            Languages = _settings.Languages,
            Fallbacks = _settings.Fallbacks.Select(p => new LanguageFallback { Language = p.Key, Targets = p.Value }).ToArray(),
            Rows = _strings.Keys.Order(StringComparer.Ordinal).Select(Row).ToArray()
        };
        TextCatalog catalog;
        try
        { catalog = new TextCatalog(data); }
        catch (TranslationError e)
        {
            string at = e.Variant != null ? _variantCells[e.Variant] : e.Parameter != null
                ? _parameterCells[e.Parameter] : _strings[e.Key].Source.At(_columns[e.Column]);
            throw new Problem("InvalidTranslation", at, e.Message);
        }
        foreach (TranslationRow row in data.Rows)
        {
            for (int i = 1; i < _columns.Length; i++)
            {
                if (string.IsNullOrWhiteSpace(row.Values[i]))
                { Missing(_strings[row.Key].Source.At(_columns[i]), row.Key + "/" + data.Languages[i]); }
            }
        }
        if (output != null)
        {
            var options = new JsonSerializerOptions { IncludeFields = true };
            var signatures = data.Rows.ToDictionary(row => row.Key, row => row.Parameters.Length == 0
                ? (object)catalog.ArgumentCount(row.Key) : row.Parameters.Select(p => new { name = p.Name, type = p.Type }));
            Publication.Publish(new()
            {
                ["Localization"] = JsonSerializer.SerializeToUtf8Bytes(data, options),
                ["TextKeys"] = JsonSerializer.SerializeToUtf8Bytes(signatures)
            }, output);
        }
        return new { ok = true, languages = catalog.Languages, keys = data.Rows.Length, missing = _missing, warnings = _tables.Warnings };
    }
}
