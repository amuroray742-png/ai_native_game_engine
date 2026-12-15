using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace AiNative.Localization
{
    internal sealed class MessageRules
    {
        private sealed class Branch
        {
            public readonly Dictionary<int, (string Kind, string Value)> Tests = new();
            public readonly MessageTemplate Body;

            public Branch(TextVariant variant, TextParameter[] parameters, TextOptions options)
            {
                if (variant.Conditions == null || variant.Conditions.Length == 0 || string.IsNullOrWhiteSpace(variant.Text))
                { throw new FormatException("Empty variant."); }
                var omit = new List<string>(variant.Omit ?? Array.Empty<string>());
                foreach (var test in variant.Conditions)
                {
                    if (test == null)
                    { throw new FormatException("Invalid condition."); }
                    int slot = Array.FindIndex(parameters, p => p.Name == test.Parameter);
                    string value = test.Value;
                    if (slot < 0 || string.IsNullOrEmpty(value))
                    { throw new FormatException("Unknown or empty condition."); }
                    string role = parameters[slot].Role;
                    switch (test.Match)
                    {
                        case "exact" when role == "plural":
                            if (!decimal.TryParse(value, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
                                CultureInfo.InvariantCulture, out var number))
                            { throw new FormatException("Invalid exact number."); }
                            if ((parameters[slot].Type == "int" && (number < int.MinValue || number > int.MaxValue || decimal.Truncate(number) != number))
                                || (parameters[slot].Type == "long" && (number < long.MinValue || number > long.MaxValue || decimal.Truncate(number) != number)))
                            { throw new FormatException("Exact quantity outside parameter range."); }
                            value = number.ToString("G29", CultureInfo.InvariantCulture);
                            omit.Add(test.Parameter);
                            break;
                        case "plural" when role == "plural":
                            if (value is not ("zero" or "one" or "two" or "few" or "many" or "other")
                                && !options.Cardinals.ContainsKey(variant.Language))
                            { throw new FormatException("Unknown plural category: " + value); }
                            break;
                        case "select" when role == "select":
                            break;
                        default:
                            throw new FormatException("Condition incompatible with parameter role.");
                    }
                    if (!Tests.TryAdd(slot, (test.Match, value)))
                    { throw new FormatException("Duplicate condition."); }
                }
                Body = new MessageTemplate(variant.Text, parameters, options, omit.ToArray());
            }

            public (int, int) Rank => (Tests.Count, Tests.Values.Count(t => t.Kind == "exact"));

            public bool Accepts(int index, object value, Func<decimal, string> category)
            {
                var test = Tests[index];
                if (test.Kind == "select")
                { return (string)value == test.Value; }
                decimal number = Convert.ToDecimal(value, CultureInfo.InvariantCulture);
                if (test.Kind == "plural")
                { return category(number) == test.Value; }
                return number == decimal.Parse(test.Value, NumberStyles.Float, CultureInfo.InvariantCulture);
            }
        }

        private readonly List<Branch> _branches = new();
        private readonly Func<decimal, string> _category;
        private readonly MessageTemplate _default;
        public IEnumerable<string> References => _default.References.Concat(_branches.SelectMany(b => b.Body.References));

        public MessageRules(string text, string language, TextParameter[] parameters, IEnumerable<TextVariant> variants,
            TextOptions options)
        {
            _category = options.Cardinals.TryGetValue(language, out var select)
                ? select : n => CardinalRules.Category(language, n);
            _default = new MessageTemplate(text, parameters, options, Array.Empty<string>());
            foreach (var variant in variants)
            {
                try
                {
                    var branch = new Branch(variant, parameters, options);
                    foreach (var previous in _branches)
                    { CheckOverlap(previous, branch, parameters); }
                    _branches.Add(branch);
                }
                catch (FormatException error) { throw new MessageError(error.Message, variant); }
            }
            _branches.Sort((a, b) => b.Rank.CompareTo(a.Rank));
        }

        // 若两个条件能同时满足，必须有且只有一方包含另一方的全部约束。
        private void CheckOverlap(Branch left, Branch right, TextParameter[] parameters)
        {
            bool leftNarrower = true;
            bool rightNarrower = true;
            foreach (int index in left.Tests.Keys.Union(right.Tests.Keys))
            {
                if (!left.Tests.TryGetValue(index, out var a))
                { leftNarrower = false; continue; }
                if (!right.Tests.TryGetValue(index, out var b))
                { rightNarrower = false; continue; }
                if (a == b)
                { continue; }
                if (a.Kind == b.Kind)
                { return; }
                string exact = a.Kind == "exact" ? a.Value : b.Value;
                decimal number = decimal.Parse(exact, NumberStyles.Float, CultureInfo.InvariantCulture);
                if (!CanMatch(number, a.Kind == "plural" ? a.Value : b.Value, parameters[index].Type))
                { return; }
                if (a.Kind == "exact")
                { rightNarrower = false; }
                else
                { leftNarrower = false; }
            }
            if (leftNarrower == rightNarrower)
            { throw new FormatException("Ambiguous variants."); }
        }

        private bool CanMatch(decimal exact, string category, string type)
        {
            if (_category(exact) == category)
            { return true; }
            if (type is "int" or "long")
            { return false; }
            // 1 和 1.0 数值相等，但可见小数位不同，可能属于不同语言类别。
            for (int digits = 1; digits <= 28; digits++)
            {
                string text = exact.ToString("F" + digits, CultureInfo.InvariantCulture);
                if (decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out decimal value)
                    && value == exact && _category(value) == category)
                { return true; }
            }
            return false;
        }

        public MessageTemplate Select(object?[] args)
        {
            foreach (var branch in _branches)
            {
                bool matches = true;
                foreach (int index in branch.Tests.Keys)
                {
                    if (!branch.Accepts(index, args[index]!, _category))
                    { matches = false; break; }
                }
                if (matches)
                { return branch.Body; }
            }
            return _default;
        }
    }
}
