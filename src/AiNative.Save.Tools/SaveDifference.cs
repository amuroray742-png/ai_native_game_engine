using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace AiNative.Save.Tools
{
    // Games expose collections by stable item or instance id and represent counts as numbers.
    // Object order never matters. Lists retain order unless the game normalizes them to keyed sets.
    public static class SaveDifference
    {
        public static IReadOnlyList<object> Compare(IReadOnlyDictionary<string, object> before,
            IReadOnlyDictionary<string, object> after)
        {
            var changes = new List<object>();
            using var previous = JsonDocument.Parse(JsonSerializer.SerializeToUtf8Bytes(before));
            using var current = JsonDocument.Parse(JsonSerializer.SerializeToUtf8Bytes(after));
            Walk(changes, "", previous.RootElement, current.RootElement);
            return changes;
        }

        private static void Walk(List<object> changes, string path, JsonElement before, JsonElement after)
        {
            if (before.ValueKind == JsonValueKind.Object && after.ValueKind == JsonValueKind.Object)
            {
                var keys = before.EnumerateObject().Select(p => p.Name).Union(after.EnumerateObject().Select(p => p.Name));
                foreach (string key in keys.OrderBy(k => k, StringComparer.Ordinal))
                {
                    before.TryGetProperty(key, out var left);
                    after.TryGetProperty(key, out var right);
                    Walk(changes, path + "/" + key.Replace("~", "~0").Replace("/", "~1"), left, right);
                }
                return;
            }
            if (before.ValueKind == JsonValueKind.Array && after.ValueKind == JsonValueKind.Array)
            {
                int left = before.GetArrayLength(), right = after.GetArrayLength();
                for (int i = 0; i < Math.Max(left, right); i++)
                {
                    Walk(changes, path + "/" + i.ToString(System.Globalization.CultureInfo.InvariantCulture),
                        i < left ? before[i] : default, i < right ? after[i] : default);
                }
                return;
            }
            string? old = before.ValueKind == JsonValueKind.Undefined ? null : before.GetRawText();
            string? now = after.ValueKind == JsonValueKind.Undefined ? null : after.GetRawText();
            if (old == now)
            { return; }
            decimal? delta = before.ValueKind == JsonValueKind.Number && after.ValueKind == JsonValueKind.Number &&
                before.TryGetInt64(out long a) && after.TryGetInt64(out long b) ? (decimal)b - a : null;
            changes.Add(new
            {
                path,
                kind = old == null ? "added" : now == null ? "removed" : "changed",
                before = old == null ? (JsonElement?)null : before.Clone(),
                after = now == null ? (JsonElement?)null : after.Clone(),
                delta
            });
        }
    }
}
