using System.Text.Json.Nodes;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Spreadsheet;

namespace AiNative.Config.Tool;

internal sealed record SourceRow(JsonObject Raw, string Source, IReadOnlyDictionary<string, int>? Columns = null)
{
    public string At(string field) => Columns == null ? Source + "." + field :
        Source.Replace("!", "!" + Workbook.Column(Columns[field]));
}

public sealed class Problem(string code, string location, string message) : Exception(message)
{
    public string Code { get; } = code;
    public string Location { get; } = location;
}

/// <summary>读取原始单元格而非格式化文本，导出字段不接受公式缓存。</summary>
internal static class Workbook
{
    internal static string Column(int number)
    {
        string result = "";
        while (number > 0)
        {
            number--;
            result = (char)('A' + number % 26) + result;
            number /= 26;
        }
        return result;
    }

    private static int Number(Cell cell)
    {
        int index = 0;
        foreach (char ch in cell.CellReference?.Value ?? "")
        {
            if (!char.IsAsciiLetterUpper(ch))
            { break; }
            index = checked(index * 26 + ch - 'A' + 1);
        }
        if (index < 1 || index > 16384)
        { throw new FormatException("Invalid column reference."); }
        return index;
    }

    private static string Text(Cell cell, SharedStringTable? shared)
    {
        if (cell.DataType?.Value == CellValues.SharedString)
        {
            return shared?.Elements<SharedStringItem>().ElementAt(int.Parse(cell.InnerText)).InnerText
                ?? throw new FormatException("Missing shared strings.");
        }
        if (cell.DataType?.Value == CellValues.Boolean)
        { return cell.InnerText == "1" ? "true" : "false"; }
        return cell.InlineString?.InnerText ?? cell.CellValue?.Text ?? "";
    }

    private static SheetData Data(WorkbookPart book, Table table)
    {
        Sheet sheet = (book.Workbook?.Sheets ?? throw new FormatException("Missing worksheet collection.")).Elements<Sheet>().SingleOrDefault(s => s.Name == table.Sheet)
            ?? throw new Problem("MissingSheet", table.File, table.Sheet);
        var part = (WorksheetPart)book.GetPartById(sheet.Id!);
        return part.Worksheet?.GetFirstChild<SheetData>() ?? throw new FormatException("Empty sheet.");
    }

    private static Dictionary<string, int> Columns(SheetData data, SharedStringTable? strings, Table table)
    {
        var map = new Dictionary<string, int>();
        Row header = data.Elements<Row>().Single(r => r.RowIndex?.Value == 2U);
        foreach (Cell cell in header.Elements<Cell>())
        {
            string name = Text(cell, strings);
            if (name == "" || name.StartsWith('#'))
            { continue; }
            if (!map.TryAdd(name, Number(cell)) || !table.Fields.Any(f => f.Name == name))
            {
                throw new Problem("UnknownOrDuplicateColumn", $"{table.File}/{table.Sheet}!{cell.CellReference}", name);
            }
        }
        return map;
    }

    public static List<SourceRow> Read(string path, Table table, List<string> warnings)
    {
        using var file = SpreadsheetDocument.Open(path, false);
        WorkbookPart book = file.WorkbookPart!;
        SheetData data = Data(book, table);
        SharedStringTable? strings = book.SharedStringTablePart?.SharedStringTable;
        var map = Columns(data, strings, table);
        string address = table.File + "/" + table.Sheet + "!";
        var headers = data.Elements<Row>().Take(6).ToDictionary(r => (int)r.RowIndex!.Value);
        foreach (Field field in table.Fields)
        {
            if (!map.TryGetValue(field.Name, out int column))
            { throw new Problem("MissingColumn", address + "2", field.Name); }
            string[] expected = field.Header(table);
            for (int i = 1; i <= 6; i++)
            {
                Cell? cell = headers.GetValueOrDefault(i)?.Elements<Cell>().FirstOrDefault(c => Number(c) == column);
                string at = address + Column(column) + i;
                if (cell?.CellFormula != null)
                { throw new Problem("Formula", at, field.Name); }
                if ((cell == null ? "" : Text(cell, strings)) == expected[i - 1])
                { continue; }
                if (i is 1 or 6)
                { warnings.Add(at + " 说明已过期"); }
                else
                { throw new Problem("HeaderMismatch", at, "Expected " + expected[i - 1]); }
            }
        }
        var result = new List<SourceRow>();
        foreach (Row row in data.Elements<Row>().Where(r => r.RowIndex!.Value > 6))
        {
            var cells = row.Elements<Cell>().ToDictionary(Number);
            var record = new SourceRow(new JsonObject(), address + row.RowIndex!.Value, map);
            foreach (Field field in table.Fields)
            {
                if (!cells.TryGetValue(map[field.Name], out Cell? cell))
                { continue; }
                if (cell.CellFormula != null || cell.DataType?.Value == CellValues.Error)
                { throw new Problem("FormulaOrError", record.At(field.Name), field.Name); }
                string value = Text(cell, strings);
                if (value == "")
                { continue; }
                if (field.Type == "long" && (cell.DataType == null || cell.DataType.Value == CellValues.Number))
                { throw new Problem("UseTextForLong", record.At(field.Name), field.Name); }
                record.Raw[field.Name] = Values.ParseCell(field, value, record.At(field.Name));
            }
            if (record.Raw.Count > 0)
            { result.Add(record); }
        }
        return result;
    }

    private static void Set(SheetData data, uint line, int column, string text, string type = "string")
    {
        Row? row = data.Elements<Row>().SingleOrDefault(r => r.RowIndex?.Value == line);
        if (row == null)
        {
            row = new Row { RowIndex = line };
            data.InsertBefore(row, data.Elements<Row>().FirstOrDefault(r => r.RowIndex!.Value > line));
        }
        Cell? cell = row.Elements<Cell>().SingleOrDefault(c => Number(c) == column);
        if (cell == null)
        {
            cell = new Cell { CellReference = Column(column) + line };
            row.InsertBefore(cell, row.Elements<Cell>().FirstOrDefault(c => Number(c) > column));
        }
        cell.CellFormula = null;
        cell.CellValue = null;
        if (text.Length > 0 && type is "int" or "float" or "bool")
        {
            cell.InlineString = null;
            cell.DataType = type == "bool" ? CellValues.Boolean : CellValues.Number;
            cell.CellValue = new CellValue(type == "bool" ? (bool.Parse(text) ? "1" : "0") : text);
            return;
        }
        cell.DataType = CellValues.InlineString;
        cell.InlineString = new InlineString(new Text(text) { Space = SpaceProcessingModeValues.Preserve });
    }

    // 只修改隔离副本。删除清空声明列，保留辅助列、行号和其他工作表。
    public static void EditCopy(string path, Table table, Tables before, IEnumerable<JsonObject> edits, Values values, List<Action<Tables>> verify)
    {
        using var file = SpreadsheetDocument.Open(path, true);
        WorkbookPart book = file.WorkbookPart!;
        var sheet = Data(book, table);
        var columns = Columns(sheet, book.SharedStringTablePart?.SharedStringTable, table);
        uint last = sheet.Elements<Row>().Max(row => row.RowIndex!.Value);
        var seen = new HashSet<uint>();
        foreach (JsonObject edit in edits)
        {
            string op = edit["op"]?.ToString() ?? "update";
            uint line = op == "insert" ? ++last :
                uint.Parse(before.Get(table, edit["key"]!.ToJsonString()).Source.Source.Split('!')[^1]);
            if (line > 1048576 || !seen.Add(line))
            { throw new Problem("InvalidEditRow", table.Name, line.ToString()); }
            if (op == "delete")
            {
                foreach (int column in columns.Values)
                { Set(sheet, line, column, ""); }
                continue;
            }
            if (op is not ("insert" or "update"))
            { throw new FormatException("Unknown edit operation."); }
            var supplied = edit["values"]!.AsObject();
            if (supplied.Count == 0 || (op == "insert" && table.Key.Any(k => supplied[k] == null)))
            { throw new Problem("EmptyEdit", table.Name, line.ToString()); }
            string key = op == "insert" ? table.Identity(supplied) : edit["key"]!.ToJsonString();
            foreach (var item in supplied)
            {
                Field field = table.Field(item.Key);
                if (op == "update" && table.Key.Contains(field.Name))
                { throw new Problem("ImmutableKey", table.Name, field.Name); }
                var normalized = values.Normalize(field, item.Value, table.Name + "!" + Column(columns[field.Name]) + line);
                verify.Add(after =>
                {
                    if (!JsonNode.DeepEquals(after.Get(table, key).Data[field.Name], normalized))
                    { throw new Problem("WriteMismatch", table.Name, field.Name); }
                });
                string text = normalized?.ToString() ?? "";
                if (text.Length > 32767)
                { throw new Problem("CellTooLong", table.Name, field.Name); }
                Set(sheet, line, columns[field.Name], text, field.Type);
            }
        }
    }

    public static void Update(string path, Table table, SourceRow source, Field field, JsonNode? value)
    {
        using var file = SpreadsheetDocument.Open(path, true);
        uint line = uint.Parse(source.Source.Split('!')[^1]);
        Set(Data(file.WorkbookPart!, table), line, source.Columns![field.Name], value?.ToString() ?? "", field.Type);
    }

    /// <summary>仅向新的副本写入表头。列删除、改名、单位或类型变化由使用者迁移。</summary>
    public static void Template(string original, string destination, IEnumerable<Table> tables)
    {
        bool copy = File.Exists(original);
        if (copy)
        { File.Copy(original, destination); }
        using var file = copy ? SpreadsheetDocument.Open(destination, true)
            : SpreadsheetDocument.Create(destination, SpreadsheetDocumentType.Workbook);
        var book = file.WorkbookPart ?? file.AddWorkbookPart();
        if (!copy)
        { book.Workbook = new DocumentFormat.OpenXml.Spreadsheet.Workbook(new Sheets()); }
        foreach (Table table in tables)
        {
            var sheets = (book.Workbook?.Sheets ?? throw new FormatException("Missing worksheet collection."));
            bool exists = sheets.Elements<Sheet>().Any(s => s.Name == table.Sheet);
            if (!exists)
            {
                WorksheetPart part = book.AddNewPart<WorksheetPart>();
                var pane = new Pane { VerticalSplit = 6, TopLeftCell = "A7", State = PaneStateValues.Frozen, ActivePane = PaneValues.BottomLeft };
                part.Worksheet = new Worksheet(new SheetViews(new SheetView(pane) { WorkbookViewId = 0U }), new SheetData());
                uint id = sheets.Elements<Sheet>().Select(s => s.SheetId!.Value).DefaultIfEmpty(0U).Max() + 1;
                sheets.Append(new Sheet { Id = book.GetIdOfPart(part), SheetId = id, Name = table.Sheet });
            }
            SheetData data = Data(book, table);
            SharedStringTable? strings = book.SharedStringTablePart?.SharedStringTable;
            var columns = exists ? Columns(data, strings, table) : new Dictionary<string, int>();
            int last = data.Descendants<Cell>().Select(Number).DefaultIfEmpty(0).Max();
            foreach (Field field in table.Fields)
            {
                string[] headers = field.Header(table);
                if (!columns.TryGetValue(field.Name, out int column))
                { column = ++last; }
                else
                {
                    foreach (int i in new[] { 3, 4 })
                    {
                        Cell? old = data.Elements<Row>().SingleOrDefault(r => r.RowIndex?.Value == (uint)i)?
                            .Elements<Cell>().SingleOrDefault(c => Number(c) == column);
                        if (old == null || Text(old, strings) != headers[i - 1])
                        { throw new Problem("MigrationRequired", table.Sheet + "!" + Column(column) + i, field.Name); }
                    }
                }
                for (int i = 0; i < headers.Length; i++)
                { Set(data, (uint)i + 1, column, headers[i]); }
            }
        }
    }
}
