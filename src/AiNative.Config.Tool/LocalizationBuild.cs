using System.Text.Json;
using System.Text.RegularExpressions;
using AiNative.Localization;

namespace AiNative.Config.Tool;

internal static class LocalizationBuild
{
    // 复用配置表的主键、表头、公式检查与单元格定位。输出字典改为数组供 JsonUtility 读取。
    public static object Run(Schema schema, Tables tables, string? output, bool strict)
    {
        Table table = schema.Find("Strings");
        if (schema.Tables.Length != 1 || table.Target != "client" || !table.Key.SequenceEqual(new[] { "id" }) ||
            table.Fields.Any(f => f.Type != "string" || f.Target != "both"))
        { throw new FormatException("Expected one client Strings table with string id and language columns."); }
        string[] columns = table.Fields.Where(f => f.Name != "id").Select(f => f.Name).ToArray();
        var rows = new List<TranslationRow>();
        var sources = new Dictionary<string, SourceRow>();
        foreach (Entry entry in tables.Rows(table))
        {
            string key = entry.Data["id"]!.ToString();
            if (!Regex.IsMatch(key, @"^[A-Z][a-zA-Z0-9_]*\z") || key == "TextKeys")
            { throw new Problem("InvalidTextKey", entry.Source.At("id"), key); }
            sources.Add(key, entry.Source);
            rows.Add(new TranslationRow
            {
                Key = key,
                Values = columns.Select(c => entry.Data[c]?.ToString() ?? "").ToArray()
            });
        }
        var data = new TranslationTable
        {
            Languages = columns.Select(c => c.Replace('_', '-')).ToArray(),
            Rows = rows.ToArray()
        };
        TextCatalog catalog;
        try
        { catalog = new TextCatalog(data); }
        catch (TranslationError error)
        { throw new Problem("InvalidTranslation", sources[error.Key].At(columns[error.Column]), error.Message); }

        foreach (TranslationRow row in data.Rows)
        {
            for (int i = 1; i < columns.Length; i++)
            {
                if (!string.IsNullOrWhiteSpace(row.Values[i]))
                { continue; }
                string cell = sources[row.Key].At(columns[i]);
                if (strict)
                { throw new Problem("MissingTranslation", cell, row.Key); }
                tables.Warnings.Add($"{cell} {row.Key} uses {catalog.Languages[0]}");
            }
        }
        if (output != null)
        {
            var options = new JsonSerializerOptions { IncludeFields = true };
            var signatures = rows.ToDictionary(row => row.Key, row => catalog.ArgumentCount(row.Key));
            var files = new Dictionary<string, byte[]>
            {
                ["Localization"] = JsonSerializer.SerializeToUtf8Bytes(data, options),
                ["TextKeys"] = JsonSerializer.SerializeToUtf8Bytes(signatures)
            };
            Publication.Publish(files, output);
        }
        return new { ok = true, languages = catalog.Languages, keys = rows.Count, missing = catalog.MissingTranslations, warnings = tables.Warnings };
    }
}
