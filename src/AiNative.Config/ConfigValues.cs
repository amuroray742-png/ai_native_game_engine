using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Text.Json;

namespace AiNative.Config
{
    /// <summary>生成代码在绑定阶段复制集合，查询只返回不可写的视图。</summary>
    public static class ConfigValues
    {
        public static IReadOnlyList<T> List<T>(JsonElement source, Func<JsonElement, T> read)
        {
            var values = new List<T>();
            foreach (JsonElement item in source.EnumerateArray())
            { values.Add(read(item)); }
            return values.AsReadOnly();
        }

        public static IReadOnlyDictionary<TKey, T> Map<TKey, T>(JsonElement source,
            Func<string, TKey> key, Func<JsonElement, T> read) where TKey : notnull
        {
            var values = new Dictionary<TKey, T>();
            foreach (JsonProperty item in source.EnumerateObject())
            { values.Add(key(item.Name), read(item.Value)); }
            return new ReadOnlyDictionary<TKey, T>(values);
        }
    }
}
