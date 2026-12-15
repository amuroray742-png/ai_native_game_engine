using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace AiNative.Localization
{
    internal sealed class MessageError : FormatException
    {
        public TextVariant? Variant { get; }
        public TextParameter? Parameter { get; }
        public MessageError(string message, TextVariant? variant = null, TextParameter? parameter = null) : base(message)
        {
            Variant = variant;
            Parameter = parameter;
        }
    }

    internal sealed class MessageTemplate
    {
        private readonly List<(string Literal, int Index, string Format)> _parts = new();
        public string? Constant { get; }
        public readonly List<string> References = new();

        internal static bool Numeric(string type) =>
            type is "int" or "long" or "float" or "double" or "decimal";

        internal static void ValidateParameters(TextParameter[] parameters)
        {
            var names = new HashSet<string>();
            foreach (var p in parameters)
            {
                if (p == null || !Regex.IsMatch(p.Name, @"^[A-Za-z][A-Za-z0-9_]*\z") || !names.Add(p.Name)
                    || p.Role is not ("display" or "plural" or "select")
                    || (p.Role == "plural" && !Numeric(p.Type))
                    || (p.Role == "select" && p.Type != "string")
                    || (!Numeric(p.Type) && p.Type is not ("string" or "text" or "date" or "duration")))
                { throw new MessageError("Invalid parameter declaration: " + p?.Name, parameter: p); }
            }
        }

        public MessageTemplate(string source, TextParameter[] parameters, TextOptions options, string[] omit)
        {
            var used = new HashSet<string>();
            var pending = new StringBuilder();
            for (int i = 0; i < source.Length; i++)
            {
                char ch = source[i];
                if (ch != '{' && ch != '}')
                { pending.Append(ch); continue; }
                if (i + 1 < source.Length && source[i + 1] == ch)
                { pending.Append(ch); i++; continue; }
                int end = source.IndexOf('}', i + 1);
                if (ch == '}' || end < 0)
                { throw new FormatException("Unbalanced braces."); }
                string token = source.Substring(i + 1, end - i - 1);
                i = end;
                if (token.StartsWith("@", StringComparison.Ordinal))
                {
                    string key = token.Substring(1);
                    References.Add(key);
                    _parts.Add((pending.ToString(), -1, key));
                }
                else
                {
                    int colon = token.IndexOf(':');
                    string name = colon < 0 ? token : token.Substring(0, colon);
                    string format = colon < 0 ? "" : token.Substring(colon + 1);
                    int slot = Array.FindIndex(parameters, p => p.Name == name);
                    if (slot < 0 || (colon >= 0 && !ValidFormat(parameters[slot].Type, format, options)))
                    { throw new FormatException("Invalid parameter or format: " + token); }
                    used.Add(name);
                    _parts.Add((pending.ToString(), slot, format));
                }
                pending.Clear();
            }
            foreach (var name in omit)
            {
                if (!parameters.Any(p => p.Name == name))
                { throw new FormatException("Unknown omission: " + name); }
            }
            foreach (var p in parameters)
            {
                if (p.Role != "select" && !used.Contains(p.Name) && !omit.Contains(p.Name))
                { throw new FormatException("Missing parameter: " + p.Name); }
            }
            if (_parts.Count == 0)
            { Constant = pending.ToString(); }
            else
            { _parts.Add((pending.ToString(), -2, "")); }
        }

        private static bool ValidFormat(string type, string format, TextOptions options)
        {
            if (format.Length == 0)
            { return false; }
            if (options.Formats.ContainsKey(format))
            { return true; }
            if (Numeric(type))
            { return Regex.IsMatch(format, @"^[NnFfPpGg][0-9]{0,2}\z"); }
            if (type == "duration")
            { return format == "duration" || format == "c"; }
            return type == "date" && format is "d" or "D" or "g" or "G" or "t" or "T" or "yyyy-MM-dd";
        }

        public string Render(CultureInfo culture, object?[] args, TextOptions options, Func<TextReference, string> nested)
        {
            if (Constant != null)
            { return Constant; }
            var output = new StringBuilder();
            foreach (var part in _parts)
            {
                output.Append(part.Literal);
                if (part.Index == -2)
                { break; }
                if (part.Index < 0)
                { output.Append(nested(new TextReference(part.Format))); continue; }
                object value = args[part.Index]!;
                if (options.Formats.TryGetValue(part.Format, out var formatter))
                { output.Append(formatter(value, culture)); }
                else if (value is TextReference reference)
                { output.Append(nested(reference)); }
                else if (value is TimeSpan duration && part.Format == "duration")
                { output.Append(duration.ToString("c", culture)); }
                else if (value is IFormattable formatted)
                { output.Append(formatted.ToString(part.Format.Length == 0 ? null : part.Format, culture)); }
                else
                { output.Append(value); }
            }
            return output.ToString();
        }
    }
}
