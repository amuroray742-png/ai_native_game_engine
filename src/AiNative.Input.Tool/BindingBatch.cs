using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using AiNative.Config.Tool;
using AiNative.Input;

internal sealed class BindingBatch : IDisposable
{
    private sealed record Edit(string BindingId, string Control);
    private sealed record Request(Edit[] Changes);
    private const string Workbook = "Input.xlsx";
    private readonly string _root;
    private readonly byte[] _request;
    private readonly string _token;
    private readonly Dictionary<string, string> _controls = new();
    private readonly List<object> _changes = new();
    private string _original = "";
    public string Folder { get; }

    public BindingBatch(string root, string path)
    {
        _root = root;
        _request = File.ReadAllBytes(path);
        var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };
        var request = JsonSerializer.Deserialize<Request>(_request, options);
        if (request?.Changes == null || request.Changes.Length == 0)
        { throw new FormatException("Empty changes."); }
        foreach (Edit edit in request.Changes)
        {
            if (string.IsNullOrWhiteSpace(edit.Control) || !_controls.TryAdd(edit.BindingId, edit.Control))
            { throw new FormatException("Empty control or duplicate binding: " + edit.BindingId); }
        }
        _token = Token(root);
        Folder = Path.Combine(root, ".bindings-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Folder);
    }

    private string Token(string directory, string workbook = Workbook)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (string file in new[] { "schema.json", "actions.json", workbook })
        { hash.AppendData(SHA256.HashData(File.ReadAllBytes(Path.Combine(directory, file)))); }
        hash.AppendData(_request);
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    public void Prepare(ClientTables source, InputDocument before)
    {
        _original = before.Version;
        foreach (var edit in _controls)
        {
            string id = edit.Key;
            BindingDefinition row = before.Bindings.SingleOrDefault(b => b.BindingId == id);
            if (row.BindingId == null || row.Device is not ("Keyboard" or "Gamepad" or "Mouse") ||
                before.Actions.Single(a => a.Id == row.ActionId).Kind == "Pointer" || row.Control == edit.Value)
            { throw new FormatException("Unknown, unchanged or unsupported binding: " + id); }
            _changes.Add(new
            {
                bindingId = id,
                action = row.ActionId,
                previous = row.Control,
                control = edit.Value,
                cell = source.Location("Bindings", id, "control")
            });
        }
        foreach (string file in new[] { "actions.json", "schema.json" })
        { File.Copy(Path.Combine(_root, file), Path.Combine(Folder, file)); }
        source.CopyEditedColumn(_root, Path.Combine(Folder, Workbook), "Bindings", "control", _controls);
    }

    public void Verify(InputDocument candidate)
    {
        foreach (var edit in _controls)
        {
            if (candidate.Bindings.Single(b => b.BindingId == edit.Key).Control != edit.Value)
            { throw new IOException("WriteMismatch: " + edit.Key); }
        }
        if (_token != Token(_root))
        { throw new IOException("SourceChanged. Refresh the diff."); }
    }

    public byte[] Plan() => JsonSerializer.SerializeToUtf8Bytes(new
    {
        source = Path.Combine(_root, Workbook),
        table = "Bindings",
        field = "control",
        version = _original,
        token = _token,
        changes = _changes
    });

    public void Commit(string expected, Action rebuild)
    {
        string source = Path.Combine(_root, Workbook);
        string backup = Path.Combine(_root, ".previous-" + Guid.NewGuid().ToString("N") + ".xlsx");
        string staged = Path.Combine(Folder, Workbook);
        string applied = Token(Folder);
        byte[] written = File.ReadAllBytes(staged);
        if (_token != expected || _token != Token(_root))
        { throw new IOException("SourceChanged. Refresh the diff."); }
        File.Replace(staged, source, backup);
        try
        {
            if (Token(_root, backup) != _token || Token(_root) != applied)
            { throw new IOException("SourceChanged during replacement."); }
            rebuild();
        }
        catch
        {
            if (File.Exists(source) && File.ReadAllBytes(source).AsSpan().SequenceEqual(written))
            { File.Move(backup, source, true); }
            else
            { throw new IOException("SourceChanged during rebuild. Original retained at " + backup); }
            throw;
        }
        File.Delete(backup);
    }

    public void Dispose() => Directory.Delete(Folder, true);
}
