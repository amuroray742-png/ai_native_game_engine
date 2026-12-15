using System;
using System.Collections.Generic;
using System.Linq;

namespace AiNative.Localization
{
    public sealed partial class TextCatalog
    {
        private sealed class Message
        {
            public readonly MessageRules[] Locales;
            public readonly TextParameter[] Parameters;

            public Message(TranslationRow row)
            {
                Locales = new MessageRules[row.Values.Length];
                var parameters = row.Parameters ?? Array.Empty<TextParameter>();
                MessageTemplate.ValidateParameters(parameters);
                Parameters = parameters.Select(p =>
                    new TextParameter { Name = p.Name, Type = p.Type, Role = p.Role }).ToArray();

            }
        }

        private readonly Dictionary<string, Message> _messages = new(StringComparer.Ordinal);
        private readonly Dictionary<int, int[]> _fallbacks = new();
        private readonly Dictionary<string, int[]> _sources = new(StringComparer.Ordinal);
        private readonly TextOptions _options = new();

        private void BuildFallbacks(LanguageFallback[] links)
        {
            int Index(string code) => _columns.TryGetValue(code, out int i) ? i :
                throw new FormatException("Unknown fallback: " + code);
            foreach (var link in links)
            {
                if (!_fallbacks.TryAdd(Index(link.Language), link.Targets.Select(Index).ToArray()))
                { throw new FormatException("Duplicate fallback: " + link.Language); }
            }
            var completed = new HashSet<int>();
            var stack = new HashSet<int>();
            void Visit(int i)
            {
                if (completed.Contains(i) || !_fallbacks.TryGetValue(i, out var targets))
                { return; }
                if (!stack.Add(i))
                { throw new FormatException("Fallback cycle: " + Languages[i]); }
                var order = new List<int>(targets);
                foreach (int target in targets)
                {
                    Visit(target);
                    if (_fallbacks.TryGetValue(target, out var more))
                    { order.AddRange(more); }
                }
                _fallbacks[i] = order.Distinct().ToArray();
                stack.Remove(i);
                completed.Add(i);
            }
            for (int i = 0; i < Languages.Count; i++)
            { Visit(i); }
        }

        private void ApplyFallbacks(TranslationRow row, string[] values)
        {
            int[]? sources = null;
            for (int i = 1; i < row.Values.Length; i++)
            {
                if (!string.IsNullOrWhiteSpace(row.Values[i]))
                { continue; }
                int from = 0;
                if (_fallbacks.TryGetValue(i, out var targets))
                {
                    foreach (int target in targets)
                    {
                        if (!string.IsNullOrWhiteSpace(row.Values[target]))
                        { from = target; break; }
                    }
                }
                sources ??= Enumerable.Range(0, values.Length).ToArray();
                sources[i] = from;
                values[i] = values[from];
            }
            if (sources != null)
            { _sources.Add(row.Key, sources); }
        }

        private int ResolvedColumn(int column, string key) => _sources.TryGetValue(key, out var columns) ? columns[column] : column;
        public string SourceLanguage(string language, string key) => Languages[ResolvedColumn(_columns[language], key)];

        private void CompileMessage(TranslationRow row, List<string> missing)
        {
            int i = 0;
            try
            {
                var message = new Message(row);
                var provided = row.Variants ?? Array.Empty<TextVariant>();
                if (provided.Any(v => v == null || string.IsNullOrEmpty(v.Language)))
                { throw new FormatException("Invalid variant."); }
                var variants = provided.ToLookup(v => v.Language, StringComparer.OrdinalIgnoreCase);
                if (variants.Any(group => !Supports(group.Key)))
                { throw new FormatException("Unknown variant language."); }
                for (; i < Languages.Count; i++)
                {
                    if (string.IsNullOrWhiteSpace(row.Values[i]))
                    {
                        if (i == 0 || variants.Contains(Languages[i]))
                        { throw new FormatException("Missing default sentence."); }
                        missing.Add(row.Key + "/" + Languages[i]);
                        continue;
                    }
                    message.Locales[i] = new MessageRules(row.Values[i], Languages[i], message.Parameters, variants[Languages[i]], _options);
                }
                var texts = (string[])row.Values.Clone();
                ApplyFallbacks(row, texts);
                _texts.Add(row.Key, (texts, message.Parameters.Length));
                _messages.Add(row.Key, message);
            }
            catch (FormatException error) { throw new TranslationError(row.Key, i, error.Message, error as MessageError); }
        }

        private void CheckReferences()
        {
            var done = new Dictionary<(string, int), int>();
            var path = new HashSet<(string, int)>();
            int Visit(string key, int requested)
            {
                if (!_messages.TryGetValue(key, out var message))
                { return 0; }
                int column = ResolvedColumn(requested, key);
                if (done.TryGetValue((key, column), out int cached))
                { return cached; }
                if (!path.Add((key, column)) || path.Count > MaxDepth)
                { throw new TranslationError(key, column, "Reference cycle or nesting too deep."); }
                int depth = 1;
                foreach (string nested in message.Locales[column].References)
                {
                    if (!_texts.TryGetValue(nested, out var child) || child.Count != 0)
                    { throw new TranslationError(key, column, "Unknown or parameterized reference: " + nested); }
                    depth = Math.Max(depth, Visit(nested, column) + 1);
                }
                if (depth > MaxDepth)
                { throw new TranslationError(key, column, "Nesting too deep."); }
                path.Remove((key, column));
                done.Add((key, column), depth);
                return depth;
            }
            foreach (string key in _messages.Keys)
            {
                for (int i = 0; i < Languages.Count; i++)
                { Visit(key, i); }
            }
        }

        public bool Contains(string key) => _texts.ContainsKey(key);

        public bool Includes(TextCatalog required)
        {
            foreach (var pair in required._texts)
            {
                if (!_texts.TryGetValue(pair.Key, out var row) || row.Count != pair.Value.Count)
                { return false; }
                if (row.Count == 0)
                { continue; }
                _messages.TryGetValue(pair.Key, out var candidate);
                required._messages.TryGetValue(pair.Key, out var original);
                if (candidate == null && original == null)
                { continue; }
                if (candidate == null || original == null)
                { return false; }
                for (int i = 0; i < row.Count; i++)
                {
                    var a = candidate.Parameters[i];
                    var b = original.Parameters[i];
                    if (a.Name != b.Name || a.Type != b.Type || a.Role != b.Role)
                    { return false; }
                }
            }
            return true;
        }

        private const int MaxDepth = 64;
        private sealed class Expansion
        {
            public readonly HashSet<(string, int)> Active = new();
            public Func<string, string>? Escape;
            public int Remaining = 4096;
        }

        private string Render(int column, string key, Message message, object?[] args, Expansion? path)
        {
            for (int i = 0; i < args.Length; i++)
            {
                string type = args[i] switch
                {
                    int => "int",
                    long => "long",
                    float => "float",
                    double => "double",
                    decimal => "decimal",
                    DateTime => "date",
                    TimeSpan => "duration",
                    TextReference => "text",
                    string => "string",
                    _ => ""
                };
                if (type != message.Parameters[i].Type)
                { throw new FormatException(key + ": invalid argument " + message.Parameters[i].Name); }
            }
            int actual = ResolvedColumn(column, key);
            var template = message.Locales[actual].Select(args);
            if (template.Constant != null)
            { return template.Constant; }
            return RenderDynamic(template, actual, key, DisplayArguments(args, path), path);
        }

        private string RenderDynamic(MessageTemplate template, int actual, string key, object?[] args, Expansion? path)
        {
            string Nested(TextReference reference)
            {
                path ??= new Expansion();
                if (--path.Remaining < 0 || path.Active.Count >= MaxDepth || !path.Active.Add((key, actual)))
                { throw new FormatException("Reference cycle or expansion limit: " + key); }
                string result = Read(actual, reference.Key, reference.Arguments, path);
                path.Active.Remove((key, actual));
                return result;
            }
            return template.Render(_cultures[actual], args, _options, Nested);
        }
    }
}
