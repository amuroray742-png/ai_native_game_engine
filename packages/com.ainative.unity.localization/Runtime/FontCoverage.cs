using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using AiNative.Localization;

namespace AiNative.Unity.Localization
{
    public static class FontCoverage
    {
        // 标准标签和占位符不绘制。日期、玩家输入、动态数字等由调用方补充代表样本。
        public static uint[] Characters(TranslationTable table, string language, string examples = "0123456789.-:%")
        {
            int column = Array.IndexOf(table.Languages, language);
            if (column < 0) { throw new ArgumentException(language); }
            var required = new SortedSet<uint>();
            void Collect(string text)
            {
                for (int i = 0; i < text.Length; i++)
                {
                    if (char.IsControl(text[i])) { continue; }
                    required.Add((uint)char.ConvertToUtf32(text, i));
                    if (char.IsHighSurrogate(text[i])) { i++; }
                }
            }
            var catalog = new TextCatalog(table);
            var rows = table.Rows.ToDictionary(row => row.Key);
            var visited = new HashSet<(string, string)>();
            void Visit(TranslationRow row, string requested)
            {
                string actual = catalog.SourceLanguage(requested, row.Key);
                if (!visited.Add((row.Key, actual))) { return; }
                void Sentence(string text)
                {
                    string plain = Regex.Replace(text,
                        @"</?(?:b|i|color|size|mark|u|s|font|link|br|sprite|style)(?:[ =][^>]*)?/?>", "", RegexOptions.IgnoreCase);
                    plain = Regex.Replace(plain, @"\{\{|\}\}|\{([^{}]+)\}", match =>
                    {
                        if (!match.Groups[1].Success) { return match.Value.Substring(0, 1); }
                        string token = match.Groups[1].Value;
                        if (token.StartsWith("@", StringComparison.Ordinal)) { Visit(rows[token.Substring(1)], actual); }
                        return "";
                    });
                    Collect(plain);
                }
                Sentence(row.Values[Array.IndexOf(table.Languages, actual)]);
                foreach (var variant in row.Variants ?? Array.Empty<TextVariant>())
                {
                    if (string.Equals(variant.Language, actual, StringComparison.OrdinalIgnoreCase)) { Sentence(variant.Text); }
                }
            }
            foreach (var row in table.Rows) { Visit(row, language); }
            Collect(examples);
            return required.ToArray();
        }

        public static uint[] Missing(uint[] required, params Func<uint, bool>[] fonts) =>
            required.Where(code => !fonts.Any(has => has(code))).ToArray();
    }
}
