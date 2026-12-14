using System;
using System.Globalization;
using Xunit;

namespace AiNative.Localization.Tests;

public sealed class TextCatalogTests
{
    private static TranslationTable Table(string chinese, string english) => new()
    {
        Languages = new[] { "zh-CN", "en" },
        Rows = new[] { new TranslationRow { Key = "Turn", Values = new[] { chinese, english } } }
    };

    [Fact]
    public void Fallback_ReportsMissingCellsAndRetainsUnknownKeys()
    {
        var catalog = new TextCatalog(Table("第 {0} 回合", "  "));
        Assert.Equal(new[] { "Turn/en" }, catalog.MissingTranslations);
        Assert.Equal("第 3 回合", catalog.Get("en", "Turn", 3));
        Assert.Equal("[[Lost]]", catalog.Get("en", "Lost"));
        Assert.False(catalog.Supports("it"));
    }

    [Theory]
    [InlineData("EN_us", "en")]
    [InlineData("ZH_cn", "zh-CN")]
    [InlineData("es-ES", "zh-CN")]
    [InlineData("", "zh-CN")]
    public void Startup_ResolvesSavedLocaleAndFallsBackToDefault(string saved, string expected)
    {
        Assert.Equal(expected, new TextCatalog(Table("回合", "Turn")).Resolve(saved));
    }

    [Fact]
    public void Format_AllowsReorderingRepetitionAndEscapedBraces()
    {
        var catalog = new TextCatalog(Table("{0} 第 {1} 回合", "{{Turn}} {1} · {0} · {0}"));
        Assert.Equal("{Turn} 2 · A · A", catalog.Get("en", "Turn", "A", 2));
        Assert.Equal("{0}", new TextCatalog(Table("{{0}}", "Text")).Get("zh-CN", "Turn"));
        Assert.Throws<FormatException>(() => catalog.Get("en", "Turn", "A"));
        Assert.Throws<FormatException>(() => catalog.Get("en", "Turn"));
    }

    [Fact]
    public void Format_UsesChosenCultureWithoutChangingProcessCultureOrSource()
    {
        CultureInfo before = CultureInfo.CurrentCulture;
        var table = Table("{0}", "{0}");
        table.Languages[1] = "fr-FR";
        var catalog = new TextCatalog(table);
        table.Languages[1] = "en";
        table.Rows[0].Values[1] = "other";
        Assert.Equal("1,5", catalog.Get("fr-FR", "Turn", 1.5));
        Assert.Equal("fr-FR", catalog.Languages[1]);
        Assert.Same(before, CultureInfo.CurrentCulture);
    }

    [Theory]
    [InlineData(" ", "Turn", 0)]
    [InlineData("{1}", "{1}", 0)]
    [InlineData("回合 {0}", "Turn", 1)]
    [InlineData("回合", "Turn {0}", 1)]
    [InlineData("{0}", "{0} {2}", 1)]
    [InlineData("{0}", "Turn }", 1)]
    [InlineData("回合", "{name}", 1)]
    [InlineData("回合", "{", 1)]
    public void BrokenEntry_ReportsTheKeyAndSourceColumn(string chinese, string english, int column)
    {
        var error = Assert.Throws<TranslationError>(() => new TextCatalog(Table(chinese, english)));
        Assert.Equal("Turn", error.Key);
        Assert.Equal(column, error.Column);
    }

    [Fact]
    public void InvalidShapeAndDuplicates_AreRejectedBeforePublication()
    {
        var table = Table("回合", "Turn");
        table.Languages[0] = "EN";
        Assert.Throws<FormatException>(() => new TextCatalog(table));
        table.Languages = new[] { "en" };
        Assert.Throws<FormatException>(() => new TextCatalog(table));
        table.Languages = new[] { "zh-CN", "en" };
        table.Rows = new[] { table.Rows[0], table.Rows[0] };
        Assert.Throws<FormatException>(() => new TextCatalog(table));
    }
}
