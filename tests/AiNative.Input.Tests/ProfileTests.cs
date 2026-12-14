using System;
using System.Linq;
using System.Text.Json;
using Xunit;

namespace AiNative.Input.Tests;

public sealed class ProfileTests
{
    private static InputDocument Defaults() => new()
    {
        SchemaVersion = 1,
        Actions = new[]
        {
            new ActionDefinition { Id = "jump", Symbol = "Jump", Context = "play", Kind = "Button" },
            new ActionDefinition { Id = "dash", Symbol = "Dash", Context = "play", Kind = "Button" },
            new ActionDefinition { Id = "move", Symbol = "Move", Context = "play", Kind = "Vector2" }
        },
        Bindings = new[]
        {
            new BindingDefinition { ActionId = "jump", BindingId = "jump.key", Device = "Keyboard", Control = "Space" },
            new BindingDefinition { ActionId = "dash", BindingId = "dash.key", Device = "Keyboard", Control = "D" },
            new BindingDefinition { ActionId = "move", BindingId = "move.pad", Device = "Gamepad", Control = "LeftStick" }
        },
        Parameters = new[] { new DeviceParameters { ActionId = "move", Device = "Gamepad", Sensitivity = 1 } }
    };

    [Fact]
    public void KeyboardPathsAndDigitNamesConflict()
    {
        var profile = new InputProfiles(Defaults());
        profile.Rebind("jump.key", "<Keyboard>/1");
        Assert.Throws<BindingError>(() => profile.Rebind("dash.key", "Digit1"));
        Assert.Throws<BindingError>(() => profile.Rebind("dash.key", "<Keyboard>/digit1"));
    }

    [Fact]
    public void PreferencesSurviveJsonRoundTripAndDefaultUpgrade()
    {
        var profile = new InputProfiles(Defaults());
        profile.Rebind("jump.key", "K");
        profile.Clear("move.pad");
        var options = new JsonSerializerOptions { IncludeFields = true };
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(profile.Save(), options);
        InputDocument upgraded = Defaults();
        upgraded.Bindings[0].Control = "J";
        var restored = new InputProfiles(upgraded);
        restored.Load(JsonSerializer.Deserialize<InputPreferences>(json, options)!);
        Assert.Equal("K", restored.Effective.Bindings[0].Control);
        Assert.Empty(restored.Effective.Parameters);
        Assert.Equal(2, restored.Effective.Bindings.Length);
        restored.Reset(device: "Gamepad");
        Assert.Single(restored.Effective.Parameters);
        restored.Reset(actionId: "jump");
        Assert.Equal("J", restored.Effective.Bindings[0].Control);
    }

    [Fact]
    public void InvalidatedBindingIsKeptAndCanBeRestored()
    {
        var profile = new InputProfiles(Defaults());
        profile.Rebind("jump.key", "K");
        profile.Rebind("dash.key", "F");
        InputDocument next = Defaults();
        next.Bindings[0].BindingId = "jump.new";
        profile.Reload(next);
        Assert.Equal("RemovedBinding", profile.Issue("jump.key"));
        Assert.Equal("F", profile.Effective.Bindings[1].Control);
        Assert.Equal(2, profile.Save().Overrides.Length);
        profile.Reload(Defaults());
        Assert.Equal("K", profile.Effective.Bindings[0].Control);
        Assert.Null(profile.Issue("jump.key"));
    }

    [Fact]
    public void ConflictRevertsOnlyAffectedOverrideAndRetainsRecord()
    {
        var profile = new InputProfiles(Defaults());
        profile.Rebind("jump.key", "K");
        InputDocument next = Defaults();
        next.Bindings[1].Control = "K";
        profile.Reload(next);
        Assert.Equal("ControlConflict", profile.Issue("jump.key"));
        Assert.Equal("Space", profile.Effective.Bindings[0].Control);
        Assert.Equal("K", profile.Save().Overrides[0].Control);
        profile.Reset(bindingId: "jump.key");
        Assert.Empty(profile.Save().Overrides);
    }

    [Fact]
    public void MultipleTrialsReturnToOriginalAndFailuresAreAtomic()
    {
        var profile = new InputProfiles(Defaults());
        InputDocument candidate = Defaults();
        candidate.Bindings[0].Control = "X";
        profile.Reload(candidate, trial: true);
        candidate.Bindings[0].Control = "Y";
        profile.Reload(candidate, trial: true);
        candidate.Bindings[0].Control = "D";
        Assert.Throws<BindingError>(() => profile.Reload(candidate));
        Assert.Equal("Y", profile.Defaults.Bindings[0].Control);
        candidate = Defaults();
        candidate.Actions[0].Symbol = "NewName";
        Assert.Throws<InvalidOperationException>(() => profile.Reload(candidate));
        profile.Revert();
        Assert.Equal("Space", profile.Effective.Bindings[0].Control);
        Assert.False(profile.InTrial);
    }

    [Fact]
    public void PlayerCanClearOneCompositePartWhileSourceRequiresFullDirections()
    {
        InputDocument source = Defaults();
        source.Bindings = source.Bindings.Concat(new[] { "Up", "Down", "Left", "Right" }.Select((part, i) =>
            new BindingDefinition
            {
                BindingId = part,
                ActionId = "move",
                Device = "Keyboard",
                Control = "UIOP"[i].ToString(),
                Group = "arrows",
                Part = part
            })).ToArray();
        var profile = new InputProfiles(source);
        profile.Clear("Up");
        Assert.Equal(3, profile.Effective.Bindings.Count(b => b.Group == "arrows"));
        Assert.Throws<BindingError>(() => InputValidation.CheckDefaults(profile.Effective));
        using var player = new PlayerInputState();
        profile.Effective.Configure(player, source.Actions.Select(a => a.Key()).ToArray());
        profile.Reset();
        Assert.Equal(4, profile.Effective.Bindings.Count(b => b.Group == "arrows"));
    }

    [Theory]
    [InlineData("D")]
    [InlineData("<Keyboard>/d")]
    [InlineData("LeftStick")]
    public void RejectedControlDoesNotReplacePreviouslyValidSetting(string control)
    {
        var profile = new InputProfiles(Defaults());
        profile.Rebind("jump.key", "J");
        Assert.Throws<BindingError>(() => profile.Rebind("jump.key", control));
        Assert.Equal("J", profile.Effective.Bindings[0].Control);
    }

    [Fact]
    public void NativePathDoesNotBypassValueKind()
    {
        InputDocument source = Defaults();
        source.Bindings[0].Device = "Gamepad";
        source.Bindings[0].Control = "<Gamepad>/leftStick";
        Assert.Throws<BindingError>(() => InputValidation.CheckDefaults(source));
    }
}
