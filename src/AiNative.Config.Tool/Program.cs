using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using AiNative.Config;
using AiNative.Config.Tool;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
try
{
    Console.WriteLine(JsonSerializer.Serialize(Run(args)));
    return 0;
}
catch (Exception error)
{
    var problem = error as Problem;
    Console.WriteLine(JsonSerializer.Serialize(new
    {
        ok = false,
        code = problem?.Code ?? error.GetType().Name,
        path = problem?.Location,
        message = error.Message
    }));
    return 1;
}

static object Run(string[] args)
{
    if (args.Length == 0)
    { throw new ArgumentException("Expected a config command."); }
    string command = args[0];
    string? Option(string name)
    {
        int i = Array.IndexOf(args, "--" + name);
        return i < 0 ? null : args[i + 1];
    }
    string Required(string name) => Option(name) ?? throw new ArgumentException("Missing --" + name);
    string root = Path.GetFullPath(Option("root") ?? "Config");
    string target = Option("target") ?? "client";
    string schemaFile = Path.Combine(root, "schema.json");
    Schema schema = Schema.Read(schemaFile);
    if (command == "describe")
    { return Values.Strict(File.ReadAllText(schemaFile)); }
    if (command == "list")
    { return new { ok = true, tables = schema.Tables.Select(t => new { t.Name, t.Group, t.File, t.Sheet }) }; }
    if (command == "template")
    {
        string folder = Required("out");
        if (Directory.Exists(folder))
        { throw new IOException("Use a new template folder."); }
        Directory.CreateDirectory(folder);
        foreach (var file in schema.Tables.Where(t => t.Sheet != "").GroupBy(t => t.File))
        { Workbook.Template(Path.Combine(root, file.Key), Path.Combine(folder, file.Key), file); }
        return new { ok = true, folder };
    }
    if (command is "patch" or "export")
    {
        return Trial.Run(schema, root, schema.Find(Required("table")), Required("key"), Required("field"),
            Required("value"), target, command == "patch" ? Required("out") : null,
            command == "export" && args.Contains("--apply") ? Required("expected") : null);
    }

    if (command.StartsWith("localize", StringComparison.Ordinal) && Directory.Exists(Path.Combine(root, ".localization-recovery")))
    { throw new Problem("PendingRecovery", root, "Recover the interrupted workbook transaction first."); }
    var tables = new Tables(schema);
    tables.Import(root);
    if (command == "localize-inspect")
    {
        var settings = LocalizationSettings.Resolve(schema);
        return new
        {
            ok = true,
            settings,
            rows = schema.Tables.SelectMany(table => tables.Rows(table).Select(row => new
            {
                table = table.Name,
                role = settings.Roles[table.Name],
                key = JsonNode.Parse(table.Identity(row.Data)),
                row.Data,
                cells = table.Fields.ToDictionary(field => field.Name, field => row.Source.At(field.Name))
            }))
        };
    }
    if (command == "localize-copy")
    {
        string folder = Path.GetFullPath(Required("out"));
        if (Directory.Exists(folder))
        { throw new IOException("Use a new directory for the edited workbooks."); }
        var edits = Values.Strict(File.ReadAllText(Required("changes"))).AsArray();
        string stage = folder + ".editing-" + Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(stage);
        try
        {
            foreach (string name in schema.Tables.Select(t => t.File).Append("schema.json").Distinct())
            { File.Copy(Path.Combine(root, name), Path.Combine(stage, name)); }
            var verify = new List<Action<Tables>>();
            foreach (var group in edits.Select(node => node!.AsObject()).GroupBy(edit => edit["table"]!.ToString()))
            {
                Table table = schema.Find(group.Key);
                Workbook.EditCopy(Path.Combine(stage, table.File), table, tables, group, new Values(schema), verify);
            }
            var after = new Tables(schema);
            after.Import(stage);
            foreach (var check in verify)
            { check(after); }
            var result = new LocalizationBuild(schema, after, args.Contains("--strict")).Run(null);
            Directory.Move(stage, folder);
            return result;
        }
        finally
        {
            if (Directory.Exists(stage))
            { Directory.Delete(stage, true); }
        }
    }
    if (command == "localize")
    {
        if (target != "client")
        { throw new ArgumentException("Localization is client only."); }
        return new LocalizationBuild(schema, tables, args.Contains("--strict")).Run(Option("out"));
    }
    if (command == "get")
    { return tables.Get(schema.Find(Required("table")), Required("key")).Data; }
    if (command is not ("build" or "validate" or "diff"))
    { throw new ArgumentException("Unknown command: " + command); }
    var files = Publication.Compile(schema, tables, target);
    if (command == "diff")
    { return Trial.Diff(schema, files, Required("out")); }
    if (command == "build")
    {
        string path = Required("out");
        string? code = Option("code");
        string generated = Generator.Code(schema, target);
        if (code != null && (!code.EndsWith(".g.cs", StringComparison.Ordinal) ||
            Path.GetFullPath(code).StartsWith(Path.GetFullPath(path) + Path.DirectorySeparatorChar, StringComparison.Ordinal)))
        { throw new ArgumentException("Generated code must be a separate .g.cs file."); }
        Publication.Publish(files, path);
        try
        {
            if (code != null)
            { Publication.Code(code, generated); }
        }
        catch
        {
            foreach (string name in files.Keys)
            { File.Delete(Path.Combine(path, name + ".json")); }
            Directory.Delete(path);
            throw;
        }
    }
    return new
    {
        ok = true,
        target,
        version = JsonNode.Parse(files["manifest"])!["contentVersion"],
        tables = schema.Tables.Select(t => new { t.Group, t.Name, rows = tables.Rows(t).Count() }),
        warnings = tables.Warnings
    };
}
