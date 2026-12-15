using System;
using System.Collections.Generic;
using System.Globalization;

namespace AiNative.Localization
{
    // 为 Unity JsonUtility 保留字段。装配时复制，运行时不持有可变的导入对象。
    [Serializable]
    public sealed class TranslationTable
    {
        public int FormatVersion;
        public string[] Languages = Array.Empty<string>();
        public LanguageFallback[] Fallbacks = Array.Empty<LanguageFallback>();
        public TranslationRow[] Rows = Array.Empty<TranslationRow>();
    }

    [Serializable]
    public sealed class TranslationRow
    {
        public string Key = "";
        public TextParameter[] Parameters = Array.Empty<TextParameter>();
        public TextVariant[] Variants = Array.Empty<TextVariant>();
        public bool Extended;
        public string[] Values = Array.Empty<string>();
    }

    public sealed class TranslationError : FormatException
    {
        public string Key { get; }
        public int Column { get; }

        public TextVariant? Variant { get; }
        public TextParameter? Parameter { get; }

        internal TranslationError(string key, int column, string reason, MessageError? detail = null) : base($"{key}: {reason}")
        {
            Key = key;
            Column = column;
            Variant = detail?.Variant;
            Parameter = detail?.Parameter;
        }
    }

    /// <summary>第一列为默认语言。校验所有译文后建立独立只读词表，不改变进程区域设置。</summary>
    public sealed partial class TextCatalog
    {
        private readonly Dictionary<string, (string[] Values, int Count)> _texts = new(StringComparer.Ordinal);
        private readonly Dictionary<string, int> _columns = new(StringComparer.OrdinalIgnoreCase);
        private readonly CultureInfo[] _cultures;
        public IReadOnlyList<string> Languages { get; }
        public IReadOnlyList<string> MissingTranslations { get; }

        public TextCatalog(TranslationTable table) : this(table, null) { }

        public TextCatalog(TranslationTable table, TextOptions? options)
        {
            if (options != null)
            {
                foreach (var pair in options.Cardinals)
                { _options.Cardinals.Add(pair.Key, pair.Value); }
                foreach (var pair in options.Formats)
                { _options.Formats.Add(pair.Key, pair.Value); }
            }
            if (table.FormatVersion is < 0 or > 2)
            { throw new FormatException("Unsupported localization format."); }
            if (table.Languages == null || table.Languages.Length == 0 || table.Rows == null || table.Rows.Length == 0)
            { throw new FormatException("Expected languages and translations."); }
            Languages = Array.AsReadOnly((string[])table.Languages.Clone());
            _cultures = new CultureInfo[Languages.Count];
            for (int i = 0; i < Languages.Count; i++)
            {
                string language = Languages[i];
                if (string.IsNullOrWhiteSpace(language) || language.Trim() != language || !_columns.TryAdd(language, i))
                { throw new FormatException("Invalid or duplicate language: " + language); }
                _cultures[i] = CultureInfo.GetCultureInfo(language);
            }

            BuildFallbacks(table.Fallbacks ?? Array.Empty<LanguageFallback>());
            var missing = new List<string>();
            foreach (TranslationRow row in table.Rows)
            {
                if (row == null || string.IsNullOrWhiteSpace(row.Key) || row.Key.Trim() != row.Key ||
                    row.Values == null || row.Values.Length != Languages.Count)
                { throw new FormatException("Invalid translation row."); }
                if (_texts.ContainsKey(row.Key))
                { throw new FormatException("Duplicate translation: " + row.Key); }
                if (row.Extended || row.Parameters?.Length > 0 || row.Variants?.Length > 0)
                {
                    CompileMessage(row, missing);
                    continue;
                }
                _texts.Add(row.Key, Compile(row, missing));
            }
            CheckReferences();
            MissingTranslations = missing.AsReadOnly();
        }

        private (string[] Values, int Count) Compile(TranslationRow row, List<string> missing)
        {
            var texts = new string[Languages.Count];
            int expected = 0;
            for (int i = 0; i < texts.Length; i++)
            {
                string value = row.Values[i];
                if (string.IsNullOrWhiteSpace(value))
                {
                    if (i == 0)
                    { throw new TranslationError(row.Key, i, "Missing default translation."); }
                    missing.Add(row.Key + "/" + Languages[i]);
                    texts[i] = "";
                    continue;
                }
                int parameters = Parameters(row.Key, i, value);
                if (i == 0)
                { expected = parameters; }
                if (parameters != expected)
                { throw new TranslationError(row.Key, i, "Placeholder set differs from the default translation."); }
                // 无参数文本也支持转义花括号。
                texts[i] = parameters == 0 ? value.Replace("{{", "{").Replace("}}", "}") : value;
            }
            ApplyFallbacks(row, texts);
            return (texts, expected);
        }

        // 限定为 {0} 到 {9}，可重排、可重复。两个相同括号表示字面量。
        private static int Parameters(string key, int column, string text)
        {
            int mask = 0;
            int count = 0;
            for (int i = 0; i < text.Length; i++)
            {
                char ch = text[i];
                if (ch != '{' && ch != '}')
                { continue; }
                if (i + 1 < text.Length && text[i + 1] == ch)
                { i++; continue; }
                if (ch != '{' || i + 2 >= text.Length || text[i + 1] < '0' || text[i + 1] > '9' || text[i + 2] != '}')
                { throw new TranslationError(key, column, "Expected {0} to {9} or escaped braces."); }
                int parameter = text[i + 1] - '0';
                mask |= 1 << parameter;
                count = Math.Max(count, parameter + 1);
                i += 2;
            }
            if ((mask & (mask + 1)) != 0)
            { throw new TranslationError(key, column, "Number placeholders consecutively from {0}."); }
            return count;
        }

        /// <summary>启动时依次尝试指定地区、父语言和默认语言，返回表中规范拼写。</summary>
        public string Resolve(string requested)
        {
            string tag = requested.Replace('_', '-');
            int index;
            while (!_columns.TryGetValue(tag, out index))
            {
                int separator = tag.LastIndexOf('-');
                if (separator < 0)
                { return Languages[0]; }
                tag = tag.Substring(0, separator);
            }
            return Languages[index];
        }

        public int ArgumentCount(string key) => _texts[key].Count;

        public bool Supports(string language) => _columns.ContainsKey(language);

        /// <summary>未知键保留可见标记。显式传入未声明的语言或错误的格式参数会失败。</summary>
        public string Get(string language, string key, params object?[] arguments)
        {
            return Read(_columns[language], key, arguments, null);
        }

        /// <summary>由表现层转义外部字符串。保留原值用于选句，嵌套引用沿用同一处理。</summary>
        public string FormatForDisplay(string language, string key, Func<string, string> escape, params object?[] arguments)
        {
            return Read(_columns[language], key, arguments, new Expansion { Escape = escape });
        }

        private static object?[] DisplayArguments(object?[] args, Expansion? path)
        {
            if (path?.Escape == null)
            { return args; }
            object?[]? copy = null;
            for (int i = 0; i < args.Length; i++)
            {
                if (args[i] is string text)
                {
                    copy ??= (object?[])args.Clone();
                    copy[i] = path.Escape(text);
                }
            }
            return copy ?? args;
        }

        private string Read(int column, string key, object?[] arguments, Expansion? path)
        {
            if (!_texts.TryGetValue(key, out var row))
            { return "[[" + key + "]]"; }
            if (arguments.Length != row.Count)
            { throw new FormatException($"{key}: expected {row.Count} arguments, received {arguments.Length}."); }
            if (_messages.TryGetValue(key, out var message))
            {
                return Render(column, key, message, arguments, path);
            }
            string text = row.Values[column];

            return arguments.Length == 0 ? text : string.Format(_cultures[column], text, DisplayArguments(arguments, path));
        }
    }
}
