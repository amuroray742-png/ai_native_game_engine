using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AiNative.Config.Tool;

internal sealed class Values(Schema schema)
{
    public static JsonNode Strict(string json)
    {
        using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { AllowDuplicateProperties = false });
        return JsonNode.Parse(doc.RootElement.GetRawText()) ?? throw new FormatException("JSON null is not a document.");
    }

    public static JsonNode ParseCell(Field field, string text, string location)
    {
        if (field.Type is "string" or "long" || (field.MapKey == null && !field.Array &&
            field.Type is not ("int" or "float" or "bool" or "rows")))
        { return JsonValue.Create(text); }
        try
        { return Strict(text); }
        catch (JsonException ex) { throw new Problem("InvalidJson", location, ex.Message); }
    }

    public JsonNode? Normalize(Field field, JsonNode? value, string at)
    {
        if (value == null)
        {
            if (field.Nullable)
            { return null; }
            value = field.Default ?? throw new Problem("Required", at, field.Name);
        }
        if (field.MapKey is string keyType)
        {
            if (value is not JsonObject map)
            { throw new Problem("ExpectedDictionary", at, field.Name); }
            var result = new JsonObject();
            foreach (var entry in map.OrderBy(p => p.Key, StringComparer.Ordinal))
            {
                Key(keyType, entry.Key, at);
                result.Add(entry.Key, Scalar(field, entry.Value, at + "." + entry.Key));
            }
            return result;
        }
        if (field.Array)
        {
            if (value is not JsonArray list)
            { throw new Problem("ExpectedArray", at, field.Name); }
            return new JsonArray(list.Select((node, i) => Scalar(field, node, at + $"[{i}]")).ToArray());
        }
        return Scalar(field, value, at);
    }

    public JsonNode Key(string type, string key, string at)
    {
        if (type == "int")
        {
            if (!int.TryParse(key, out int n) || n.ToString(CultureInfo.InvariantCulture) != key)
            { throw new Problem("InvalidIntegerKey", at, key); }
            return JsonValue.Create(n);
        }
        if (type != "string" && !schema.Enums[type].Contains(key))
        { throw new Problem("UnknownEnumKey", at, key); }
        return JsonValue.Create(key);
    }

    private JsonNode Scalar(Field field, JsonNode? value, string at)
    {
        string kind = field.Element;
        JsonValueKind? token = value?.GetValueKind();
        string text = value?.ToString() ?? "";
        JsonNode? result = null;
        decimal? number = null;
        switch (kind)
        {
            case "int" when token == JsonValueKind.Number && int.TryParse(text, out int i) && i.ToString() == text:
                result = JsonValue.Create(i);
                number = i;
                break;
            case "long" when token == JsonValueKind.String && long.TryParse(text, out long l) && l.ToString() == text:
                result = JsonValue.Create(text);
                number = l;
                break;
            case "float" when token == JsonValueKind.Number && float.TryParse(text, NumberStyles.Float,
                CultureInfo.InvariantCulture, out float f) && float.IsFinite(f):
                result = JsonValue.Create(f);
                if (f < (float?)field.Min || f > (float?)field.Max)
                { throw new Problem("OutOfRange", at, field.Name); }
                break;
            case "bool" when token is JsonValueKind.True or JsonValueKind.False:
                result = JsonValue.Create(token == JsonValueKind.True);
                break;
            default:
                if (token == JsonValueKind.String && (kind == "string" ||
                    (schema.Enums.TryGetValue(kind, out string[]? names) && names.Contains(text))))
                { result = JsonValue.Create(text); }
                break;
        }
        if (result == null)
        { throw new Problem("InvalidValue", at, field.Name + ": expected " + kind); }
        if (number < field.Min || number > field.Max)
        { throw new Problem("OutOfRange", at, field.Name); }
        return result;
    }
}
