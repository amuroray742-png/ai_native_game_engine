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

    public string Location(string table, string key, string field, string? secondKey = null)
    {
        Table definition = _schema.Find(table);
        Entry? row = _tables.Rows(definition).FirstOrDefault(item => item.Data[definition.Key[0]]?.ToString() == key &&
            (secondKey == null || item.Data[definition.Key[1]]?.ToString() == secondKey));
        return row?.Source.At(field) ?? definition.File;
    }
}
