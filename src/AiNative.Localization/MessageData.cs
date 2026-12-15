using System;
using System.Collections.Generic;
using System.Globalization;

namespace AiNative.Localization
{
    [Serializable]
    public sealed class TextParameter
    {
        public string Name = "";
        public string Type = "string";
        public string Role = "display";
    }

    [Serializable]
    public sealed class TextCondition
    {
        public string Parameter = "";
        public string Match = "";
        public string Value = "";
    }

    [Serializable]
    public sealed class TextVariant
    {
        public string Language = "";
        public string Text = "";
        public TextCondition[] Conditions = Array.Empty<TextCondition>();
        public string[] Omit = Array.Empty<string>();
    }

    [Serializable]
    public sealed class LanguageFallback
    {
        public string Language = "";
        public string[] Targets = Array.Empty<string>();
    }

    /// <summary>嵌套引用保留键和原参数，刷新时重新按当前语言求值。</summary>
    public sealed class TextReference
    {
        public string Key { get; }
        internal object?[] Arguments { get; }

        public TextReference(string key, params object?[] arguments)
        {
            Key = key;
            Arguments = (object?[])arguments.Clone();
        }
    }

    /// <summary>在创建词表时显式传入。注册项在构造时复制，不依赖全局状态。</summary>
    public sealed class TextOptions
    {
        public Dictionary<string, Func<decimal, string>> Cardinals { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, Func<object, CultureInfo, string>> Formats { get; } = new(StringComparer.Ordinal);
    }
}
