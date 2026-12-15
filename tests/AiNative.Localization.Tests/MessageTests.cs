using System;
using Xunit;

namespace AiNative.Localization.Tests;

public sealed class MessageTests
{
    private static TranslationRow Row(string key, params string[] texts) =>
        new() { Key = key, Values = texts, Extended = true };

    private static TextCatalog Build(params TranslationRow[] rows) =>
        new(new TranslationTable { Languages = new[] { "en" }, Rows = rows });

    private static TextParameter Parameter(string name, string type = "string", string role = "display") =>
        new() { Name = name, Type = type, Role = role };

    private static TextCondition When(string name, string match, string value) =>
        new() { Parameter = name, Match = match, Value = value };

    private static TextVariant Variant(string text, params TextCondition[] tests) =>
        new() { Language = "en", Text = text, Conditions = tests };

    [Theory]
    [InlineData("ar-EG", 0, "zero")]
    [InlineData("ar", 1, "one")]
    [InlineData("ar", 2, "two")]
    [InlineData("ar", 3, "few")]
    [InlineData("ar", 11, "many")]
    [InlineData("ar", 100, "other")]
    [InlineData("ar", 103, "few")]
    [InlineData("en-GB", -1, "one")]
    [InlineData("zh-CN", 1, "other")]
    [InlineData("pt-PT", 0, "other")]
    [InlineData("pt", 0, "one")]
    public void PinnedCardinalExamples(string tag, int number, string category) =>
        Assert.Equal(category, CardinalRules.Category(tag, number));

    [Fact]
    public void VisibleFractionsAndNonIntegralRangesArePreserved()
    {
        Assert.Equal("other", CardinalRules.Category("en", 1.0m));
        Assert.Equal("other", CardinalRules.Category("ar", 3.5m));
        Assert.Equal("many", CardinalRules.Category("ru", 20));
    }

    [Fact]
    public void EscapingPreservesTrustedTagsSelectionAndNestedValues()
    {
        var row = Row("Name", "{player}");
        row.Parameters = new[] { Parameter("player", "string", "select") };
        row.Variants = new[] { Variant("<b>{player}</b>", When("player", "select", "<test>")) };
        var nested = Row("Line", "{inner}");
        nested.Parameters = new[] { Parameter("inner", "text") };
        var catalog = Build(row, nested);
        Assert.Equal("<b>&lt;test></b>", catalog.FormatForDisplay("en", "Line", s => s.Replace("<", "&lt;"),
            new TextReference("Name", "<test>")));
        Assert.Equal("<b><test></b>", catalog.Get("en", "Name", "<test>"));
    }

    [Fact]
    public void NamedArgumentsReorderFormatAndValidate()
    {
        var row = Row("Score", "{{{who}}} {gold:N0} {who}");
        row.Parameters = new[] { Parameter("gold", "int"), Parameter("who") };
        var catalog = Build(row);
        row.Parameters[0].Type = "string";
        Assert.Equal("{A} 1,234 A", catalog.Get("en", "Score", 1234, "A"));
        Assert.Throws<FormatException>(() => catalog.Get("en", "Score", "1234", "A"));
        Assert.Throws<TranslationError>(() => Build(row));
        row.Values[0] = "{who} {0}";
        Assert.Throws<TranslationError>(() => Build(row));
        row.Values[0] = "{who}";
        Assert.Throws<TranslationError>(() => Build(row));
    }

    [Fact]
    public void ExactAndCombinedConditionsTakePrecedenceRegardlessOfRowOrder()
    {
        var row = Row("Mail", "{n} messages");
        row.Parameters = new[] { Parameter("n", "int", "plural"), Parameter("relation", "string", "select") };
        var friend = When("relation", "select", "Friend");
        var zero = When("n", "exact", "0");
        row.Variants = new[] { Variant("{n} message", When("n", "plural", "one")),
            Variant("Empty", zero), Variant("Welcome back", friend, zero),
            Variant("Only one", When("n", "exact", "1")) };
        var catalog = Build(row);
        friend.Value = "Changed";
        Assert.Equal("Welcome back", catalog.Get("en", "Mail", 0, "Friend"));
        Assert.Equal("Empty", catalog.Get("en", "Mail", 0, "Other"));
        Assert.Equal("Only one", catalog.Get("en", "Mail", 1, "Other"));
        Assert.Equal("2 messages", catalog.Get("en", "Mail", 2, "Friend"));
        row.Variants = new[] { Variant("{n} gifts", friend), Variant("Empty", zero) };
        Assert.Throws<TranslationError>(() => Build(row));
        row.Variants = new[] { Variant("Missing", friend) };
        Assert.Throws<TranslationError>(() => Build(row));
        row.Variants[0].Omit = new[] { "n" };
        Assert.Equal("Missing", Build(row).Get("en", "Mail", 6, "Changed"));
    }

    [Fact]
    public void ReferencesResolveOnDemandAndRejectCycles()
    {
        var item = Row("Item", "{@Gold}");
        var reward = Row("Reward", "{item} × {n}");
        reward.Parameters = new[] { Parameter("item", "text"), Parameter("n", "int") };
        var catalog = Build(reward, item, Row("Gold", "Gold"));
        Assert.Equal("Gold × 10", catalog.Get("en", "Reward", new TextReference("Item"), 10));
        Assert.Throws<FormatException>(() => catalog.Get("en", "Reward",
            new TextReference("Reward", new TextReference("Item"), 1), 2));
        Assert.Throws<TranslationError>(() => Build(item, Row("Gold", "{@Item}")));
        Assert.Throws<TranslationError>(() => Build(item));
    }

    [Fact]
    public void FallbackUsesActualLanguageRulesAndRejectsCycles()
    {
        var item = Row("Item", "物品 {n}", "", "{n} items");
        item.Parameters = new[] { Parameter("n", "int", "plural") };
        item.Variants = new[] { Variant("{n} item", When("n", "plural", "one")) };
        var table = new TranslationTable
        {
            Rows = new[] { item },
            Languages = new[] { "zh-CN", "fr", "en" },
            Fallbacks = new[] { new LanguageFallback { Language = "fr", Targets = new[] { "en" } } }
        };
        var catalog = new TextCatalog(table);
        Assert.Equal("en", catalog.SourceLanguage("fr", "Item"));
        Assert.Equal("1 item", catalog.Get("fr", "Item", 1));
        Assert.Equal("0 items", catalog.Get("fr", "Item", 0));
        table.Fallbacks[0].Targets[0] = "fr";
        Assert.Throws<FormatException>(() => new TextCatalog(table));
    }

    [Fact]
    public void CustomRulesAndFormatsAreLocalToTheCatalog()
    {
        var options = new TextOptions();
        options.Cardinals.Add("en", n => n == 12 ? "dozen" : "other");
        options.Formats.Add("points", (n, _) => n + " pts");
        var row = Row("Score", "{n:points}");
        row.Parameters = new[] { Parameter("n", "int", "plural") };
        row.Variants = new[] { Variant("{n} is a dozen", When("n", "plural", "dozen")) };
        var catalog = new TextCatalog(new TranslationTable { Languages = new[] { "en" }, Rows = new[] { row } }, options);
        options.Formats.Clear();
        Assert.Equal("12 is a dozen", catalog.Get("en", "Score", 12));
        Assert.Equal("3 pts", catalog.Get("en", "Score", 3));
        Assert.Throws<TranslationError>(() => Build(row));
    }

    [Fact]
    public void StaticReferencesFollowTheActualLanguage()
    {
        var table = new TranslationTable
        {
            Languages = new[] { "en", "zh-CN" },
            Rows = new[] { Row("A", "{@B}", "甲"), Row("B", "B", "{@A}") }
        };
        var catalog = new TextCatalog(table);
        Assert.Equal("B", catalog.Get("en", "A"));
        Assert.Equal("甲", catalog.Get("zh-CN", "B"));
        table.Rows[0].Values[1] = "";
        table.Rows[1].Values[0] = "{@A}";
        Assert.Throws<TranslationError>(() => new TextCatalog(table));
    }

    [Fact]
    public void CardinalCategoryDoesNotImplyAUniqueNumber()
    {
        var row = Row("Mail", "{n} messages");
        row.Parameters = new[] { Parameter("n", "int", "plural") };
        row.Variants = new[] { Variant("A message", When("n", "plural", "one")) };
        Assert.Throws<TranslationError>(() => Build(row));
        row.Variants[0].Omit = new[] { "n" };
        Assert.Equal("A message", Build(row).Get("en", "Mail", 1));
        row.Variants[0].Conditions[0].Value = "oen";
        Assert.Throws<TranslationError>(() => Build(row));
    }

    [Fact]
    public void FractionalExactConditionsAreCheckedAtCompileTime()
    {
        var row = Row("Count", "{n} things");
        row.Parameters = new[] { Parameter("n", "int", "plural"), Parameter("relation", "string", "select") };
        row.Variants = new[] { Variant("Special", When("n", "exact", "1.5")) };
        Assert.Throws<TranslationError>(() => Build(row));
        row.Parameters[0].Type = "decimal";
        row.Variants = new[] { Variant("One", When("n", "exact", "1")),
            Variant("{n} things", When("n", "plural", "other"), When("relation", "select", "Friend")) };
        Assert.Throws<TranslationError>(() => Build(row));
    }

    [Fact]
    public void LegacyFallbackKeepsRequestedCulture()
    {
        var row = Row("Count", "{0}", "");
        row.Extended = false;
        var catalog = new TextCatalog(new TranslationTable { Languages = new[] { "en", "fr" }, Rows = new[] { row } });
        Assert.Equal("1,5", catalog.Get("fr", "Count", 1.5m));
    }

    [Fact]
    public void InvalidDataAndExponentialExpansionAreRejected()
    {
        var row = Row("Test", "hello");
        row.Parameters = new TextParameter[] { null! };
        Assert.Throws<TranslationError>(() => Build(row));
        var rows = new TranslationRow[24];
        rows[0] = Row("N0", "X");
        for (int i = 1; i < rows.Length; i++)
        {
            string nested = "{@N" + (i - 1) + "}";
            rows[i] = Row("N" + i, nested + nested);
        }
        var catalog = Build(rows);
        Assert.Throws<FormatException>(() => catalog.Get("en", "N23"));
    }
}
