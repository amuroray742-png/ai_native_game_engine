using System.Text.Json;
using System.Text.Json.Nodes;

namespace AiNative.Config.Tool;

/// <summary>向专用构建工具提供已校验的客户端分组和源单元格定位，保留 Excel 解析的唯一入口。</summary>
public sealed class ClientTables
{
    private readonly Schema _schema;
    private readonly Tables _tables;

    public ClientTables(string root)
    {
        _schema = Schema.Read(Path.Combine(root, "schema.json"));
        _tables = new Tables(_schema);
        _tables.Import(root);
    }

    public IReadOnlyList<string> Warnings => _tables.Warnings;
    public Dictionary<string, byte[]> Compile() => Publication.Compile(_schema, _tables, "client");

    /// <summary>只生成新副本。调用者在整批语义校验通过后决定是否替换源工作簿。</summary>
    public void CopyEditedColumn(string root, string destination, string table, string name,
        IReadOnlyDictionary<string, string> changes)
    {
        Table definition = _schema.Find(table);
        Field field = definition.Field(name);
        if (definition.Sheet.Length == 0 || definition.Key.Length != 1 || definition.Key.Contains(name) || field.Detail != null)
        { throw new Problem("NotEditable", definition.Name, name); }
        File.Copy(Path.Combine(root, definition.File), destination);
        foreach (var change in changes)
        {
            Entry current = _tables.Get(definition, JsonSerializer.Serialize(new[] { change.Key }));
            JsonNode? value = new Values(_schema).Normalize(field, JsonValue.Create(change.Value), current.Source.At(name));
            Workbook.Update(destination, definition, current.Source, field, value);
        }
    }

    public string Location(string table, string key, string field, string? secondKey = null)
    {
        Table definition = _schema.Find(table);
        Entry? row = _tables.Rows(definition).FirstOrDefault(item => item.Data[definition.Key[0]]?.ToString() == key &&
            (secondKey == null || item.Data[definition.Key[1]]?.ToString() == secondKey));
        return row?.Source.At(field) ?? definition.File;
    }
}
