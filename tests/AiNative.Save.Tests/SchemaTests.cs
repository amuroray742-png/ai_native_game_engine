using System;
using System.IO;
using AiNative.Save.Tools;
using GameClient;
using SaveAcceptance;
using Xunit;

namespace AiNative.Save.Tests;

public class SchemaTests
{
    private static string Snapshot(int version) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory,
        "save-contracts", $"score-v{version}.json")).ReplaceLineEndings("\n").Trim();

    [Fact]
    public void PublishedScoresMatchRegisteredContractsAndMigrationSteps()
    {
        var recipe = new ScoreRecipe();
        var schema = recipe.Schema;
        Assert.Equal(Snapshot(3), schema.Snapshot().ReplaceLineEndings("\n"));
        var report = schema.Compare(Snapshot(1), recipe.Registry, recipe.Migration);
        Assert.Empty(report.Errors);
        Assert.Contains("Removed module points", report.Changes);
        Assert.Contains("Added module score", report.Changes);
        Assert.Contains("Missing structure migration from 1",
            schema.Compare(Snapshot(1), recipe.Registry, new MigrationPlan(3)).Errors);
        var upgrade = schema.Compare(Snapshot(2), recipe.Registry, recipe.Migration);
        Assert.Empty(upgrade.Errors);
        Assert.Contains("Added module coins", upgrade.Changes);
        Assert.Contains("Added module grants", upgrade.Changes);
        Assert.Empty(schema.Compare(Snapshot(3), recipe.Registry, recipe.Migration).Changes);
        Assert.Contains("Migration target 1 does not match structure 3",
            schema.Compare(Snapshot(2), recipe.Registry, new MigrationPlan(1)).Errors);
    }

    [Fact]
    public void CheckBothSidesOfMovesAndAuditAccessWithoutForcingMigration()
    {
        var balance = SaveModule<int>.Json("balance", 1, SaveScope.Shared, _ => true);
        var registry = new SaveRegistry(2, balance);
        SaveSchema Capture(FieldAccess access) => SaveSchema.Capture(registry,
            SaveCode.Scalar(balance, new SaveFieldAttribute("amount", access)));
        var schema = Capture(FieldAccess.Editable);
        var old = Capture(FieldAccess.Sensitive);
        var profile = new MigrationPlan(2).RestructureProfile(1, _ => { });
        var access = schema.Compare(old.Snapshot(), registry, profile);
        Assert.Empty(access.Errors);
        Assert.Contains("Access balance.amount from Sensitive to Editable", access.Changes);
        old.StructureVersion = 1;
        old.Modules[0].Id = "oldbalance";
        var point = new MigrationPlan(2).Restructure(1, _ => { });
        Assert.Contains("Missing profile migration from 1", schema.Compare(old.Snapshot(), registry, point).Errors);
        Assert.Empty(schema.Compare(old.Snapshot(), registry, profile).Errors);
        Assert.NotEmpty(schema.Compare(old.Snapshot(), registry, new MigrationPlan(2).KeepProfile(1)).Errors);
        old.Modules[0].Scope = "Point";
        Assert.Contains("Missing structure migration from 1", schema.Compare(old.Snapshot(), registry, profile).Errors);
        Assert.Contains("Missing profile migration from 1", schema.Compare(old.Snapshot(), registry, point).Errors);
    }

    [Fact]
    public void GeneratedFieldsRequireBumpsAndEveryIntermediateUpgrade()
    {
        var sample = SaveSampleCodec.Create(_ => true);
        var registry = new SaveRegistry(sample);
        var schema = SaveSchema.Capture(registry, SaveCode.Describe<SaveSample>());
        var published = SaveSchema.Capture(registry, SaveCode.Describe<SaveSample>());
        var old = published.Modules[0];
        old.Fields[0].Name = "points";
        var plan = new MigrationPlan();
        var report = schema.Compare(published.Snapshot(), registry, plan);
        Assert.Contains("Possible rename progress.points to score", report.Changes);
        Assert.Contains("Increase progress version above 2", report.Errors);
        old.Version = 1;
        old.Fields[0].Name = "score";
        old.Fields[0].Type = "Int64";
        old.Fields[0].Max = 10000;
        report = schema.Compare(published.Snapshot(), registry, plan);
        Assert.Contains("Missing progress migration from 1", report.Errors);
        Assert.Contains("Type progress.score from Int64 to Int32", report.Changes);
        Assert.Contains("Changed constraints progress.score", report.Changes);
        plan.Upgrade(sample, 1, bytes => bytes);
        Assert.Empty(schema.Compare(published.Snapshot(), registry, plan).Errors);
        old.Scope = "Shared";
        Assert.Contains("Increase structure version above 1", schema.Compare(published.Snapshot(), registry, plan).Errors);
        Assert.Throws<InvalidDataException>(() => SaveSchema.Capture(ScoreProgress.Registry, SaveCode.Describe<SaveSample>()));
    }
}
