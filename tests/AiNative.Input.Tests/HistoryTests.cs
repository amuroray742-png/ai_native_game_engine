using System;
using System.Linq;
using System.Numerics;
using System.Text.Json;
using Xunit;

namespace AiNative.Input.Tests;

public sealed class HistoryTests
{
    private readonly ButtonAction _jump = new("jump");
    private readonly VectorAction _move = new("move");

    private PlayerInputState Create(out InputBinding move, out InputBinding jump)
    {
        var player = new PlayerInputState();
        player.Define(_move, "game");
        player.Define(_jump, "game");
        move = player.Bind(_move, "pad");
        jump = player.Bind(_jump, "button", InputSource.Test);
        return player;
    }

    [Fact]
    public void ManualRecordingPreservesSequencePermissionsAndStepsWithoutDiscardingLiveInputs()
    {
        using var player = Create(out var move, out var jump);
        player.SetControl(InputSource.Test, ControlMode.Exclusive, _jump);
        jump.Set(true, 1);
        var history = new InputHistory(50);
        Assert.Throws<InvalidOperationException>(() => player.BeginRecording(history));
        player.Sample(1);
        Assert.Throws<InvalidOperationException>(() => player.BeginRecording(history));
        jump.Set(false, 2);
        player.Sample(2);
        Assert.Throws<InvalidOperationException>(() => player.BeginRecording(history));
        Assert.True(player.Buffer.TryConsume(_jump));
        player.Buffer.EndSteps(13);
        using var context = player.SetContext("pause", "game", 1, false, _move);
        player.Sample(3);
        player.BeginRecording(history);
        move.Set(Vector2.UnitX, 4);
        jump.Set(true, 4);
        player.Sample(4);
        Assert.True(player.Buffer.TryConsume(_jump));
        var tape = new InputRecording { Start = "Neutral", Configuration = "a", Records = history.Copy() };
        Assert.True(Replay(tape).Matched);
        tape.Records[0].Sequence++;
        Assert.False(Replay(tape).Matched);
    }

    [Fact]
    public void ManualRecordingRestoresPointerPositionBeforeTheFirstCancellation()
    {
        var point = new PointerAction("point");
        using var player = new PlayerInputState();
        player.Define(point, "game");
        var mouse = player.Bind(point, "mouse");
        mouse.Set(new PointerSample(1, "Scene", ContactPhase.Up, Vector2.One, 1), 1);
        player.Sample(1);
        player.BeginRecording(new InputHistory(50));
        mouse.Set(new PointerSample(1, "Scene", ContactPhase.Down, Vector2.One, 2), 2);
        Assert.Equal(InputChange.Unchanged, player.Sample(2).EventAt(0).Change);
        using var scope = player.SetContext("menu", "game", 1, false);
        Assert.Equal(InputChange.Canceled, player.Sample(3).EventAt(0).Change);
        var tape = new InputRecording { Start = "Neutral", Configuration = "a", Records = player.History!.Copy() };
        using var fresh = new PlayerInputState();
        fresh.Define(point, "game");
        fresh.Bind(point, "mouse");
        Assert.True(InputReplay.Actions(tape, fresh, "a").Matched);
    }

    [Fact]
    public void DeviceComparisonRejectsStalePointerBeforeReplayingAtTheSamePosition()
    {
        var point = new PointerAction("point");
        using var player = new PlayerInputState();
        player.Define(point, "game");
        var mouse = player.Bind(point, "mouse");
        player.BeginRecording(new InputHistory(50));
        player.History!.Add(new InputRecord { Stage = InputStage.Device, Action = "Mouse", X = 100, Y = 100 });
        mouse.Set(new PointerSample(-1, "Scene", ContactPhase.Down, new Vector2(100), 1), 1);
        mouse.Set(new PointerSample(-1, "Scene", ContactPhase.Up, new Vector2(100), 1), 1);
        player.Sample(1);
        var tape = new InputRecording { Start = "Neutral", Configuration = "a", Records = player.History.Copy() };
        player.BeginRecording(new InputHistory(50));
        var current = new InputRecording { Start = "Neutral", Configuration = "a", Records = player.History.Copy() };
        Assert.Equal("InitialValue", InputReplay.CheckDeviceOrigin(tape, current).Reason);
        Assert.True(InputReplay.CheckDeviceOrigin(current, current).Matched);
        current.Records = current.Records.Concat(tape.Records.Skip(1)).ToArray();
        Assert.Equal("InitialValue", InputReplay.Devices(tape, current).Reason);
    }

    private InputRecording Game()
    {
        using var player = Create(out var move, out var jump);
        var history = new InputHistory { Request = 12 };
        history.Add(new InputRecord { Stage = InputStage.Device });
        player.History = history;
        player.SetControl(InputSource.Test, ControlMode.Exclusive, _jump);
        using (player.SetContext("Menu", "game", 3, false))
        {
            jump.Set(true, .1);
            player.Sample(.2);
        }
        jump.Set(false, .2);
        move.Set(Vector2.UnitX, .25);
        jump.Set(true, .3);
        jump.Set(false, .3);
        player.Sample(.4);
        Assert.True(player.Buffer.TryConsume(_jump));
        history.Add(new InputRecord { Stage = InputStage.Decision, Action = "jump", Flag = true });
        history.Add(new InputRecord { Stage = InputStage.Command, X = 1, Flag = true, Detail = "play" });
        player.Buffer.EndSteps(4);
        player.Interrupt("Focus");
        player.Sample(.5);
        Assert.Empty(history.Copy(11));
        Assert.Equal(history.Count, history.Copy(12).Length);
        return new InputRecording { Start = "Neutral", Configuration = "a", Records = history.Copy() };
    }

    private InputComparison Replay(InputRecording tape)
    {
        using var player = Create(out _, out _);
        return InputReplay.Actions(tape, player, "a", (frame, _) =>
            new InputRecord { Detail = "play", X = frame.Read(_move).X, Flag = frame.WasPressed(_jump) });
    }

    [Fact]
    public void ReplaysBeforePermissionsThroughConsumptionAndCommand()
    {
        var options = new JsonSerializerOptions { IncludeFields = true };
        InputRecording tape = JsonSerializer.Deserialize<InputRecording>(JsonSerializer.Serialize(Game(), options), options)!;
        InputComparison result = Replay(tape);
        Assert.True(result.Matched, result.Reason + result.Index);
        Assert.Contains(tape.Records, e => e.Change == InputChange.Blocked && e.Detail == "Menu");
        Assert.Contains(tape.Records, e => e.Change == InputChange.Canceled && e.Detail == "Focus");
    }

    [Theory]
    [InlineData(InputStage.Action)]
    [InlineData(InputStage.Consume)]
    [InlineData(InputStage.Command)]
    public void ReportsFirstDifference(InputStage stage)
    {
        var tape = Game();
        int i = Array.FindIndex(tape.Records, e => e.Stage == stage);
        if (stage == InputStage.Consume)
        { tape.Records[i].Flag = false; }
        else
        { tape.Records[i].X = -1; }
        var result = Replay(tape);
        Assert.False(result.Matched);
        Assert.Equal("L2", result.Layer);
        Assert.Equal(i, result.Index);
    }

    [Fact]
    public void TruncatedAndMismatchedTapesRemainInspectableOnly()
    {
        InputRecording tape = Game();
        tape.Truncated = true;
        Assert.Equal("MissingStart", Replay(tape).Reason);
        tape.Truncated = false;
        tape.Configuration = "b";
        Assert.Equal("Configuration", Replay(tape).Reason);
        var actual = Game();
        Assert.Equal("Configuration", InputReplay.Devices(tape, actual).Reason);
        Assert.True(InputReplay.Devices(tape, actual, true).Experiment);
        actual.Width++;
        Assert.Equal("DeviceLayout", InputReplay.Devices(tape, actual, true).Reason);
    }

    [Fact]
    public void DeviceMismatchStartsAtHitBeforeLaterAction()
    {
        var expected = Game();
        expected.Records = new[] { new InputRecord { Stage = InputStage.Hit, Detail = "Start" } }.Concat(expected.Records).ToArray();
        var actual = Game();
        InputComparison result = InputReplay.Devices(expected, actual);
        Assert.Equal(0, result.Index);
        Assert.Equal("Hit", result.Reason);
    }

    [Fact]
    public void BoundedWindowAndLongRecordingPreserveLoss()
    {
        var history = new InputHistory(3, 30);
        for (int i = 1; i <= 4; i++)
        { history.Add(new InputRecord { Stage = InputStage.Device, Time = i }); }
        Assert.Equal(3, history.Count);
        Assert.Equal(2, history[0].Time);
        history.Add(new InputRecord { Stage = InputStage.Overflow, Time = 34 });
        Assert.Equal(2, history.Count);
        Assert.Equal(3, history.Dropped);
        var extended = new InputHistory(12, 100);
        extended.Import(history);
        extended.Add(new InputRecord { Stage = InputStage.Sample, Time = 80 });
        Assert.True(extended.Incomplete);
        Assert.Equal(3, extended.Count);
        Assert.Equal(3, extended.Dropped);
        Assert.Equal(1, extended.Overflows);
    }

    [Theory]
    [InlineData(InputStage.Command, "MissingCommand")]
    [InlineData(InputStage.Consume, "MissingConsumption")]
    public void MissingStageFails(InputStage removed, string reason)
    {
        var tape = Game();
        tape.Records = tape.Records.Where(e => e.Stage != removed).ToArray();
        Assert.Equal(reason, Replay(tape).Reason);
    }

    [Fact]
    public void HostDependentCommandsAreNotReportedAsInputDifferences()
    {
        InputRecording tape = Game();
        tape.Records = tape.Records.Where(e => e.Stage != InputStage.Decision).ToArray();
        Assert.Equal("MissingHostState", Replay(tape).Reason);
    }

    [Fact]
    public void EmptyAndIncompleteRecordingsAreNotEvidence()
    {
        InputRecording tape = Game();
        tape.Records = new[] { new InputRecord { Stage = InputStage.Request } };
        Assert.Equal("NoSamples", Replay(tape).Reason);
        tape.Records = new[] { new InputRecord { Stage = InputStage.Sample } };
        Assert.Equal("NoDevices", InputReplay.Devices(tape, tape).Reason);
        tape.Records = Game().Records.Append(new InputRecord { Stage = InputStage.Mapped, Action = "move", Binding = "pad", Time = 2 }).ToArray();
        Assert.Equal("UnprocessedInput", Replay(tape).Reason);
    }

    [Fact]
    public void RequestsAreLocalToOneSession()
    {
        var history = new InputHistory(10);
        history.Session = 1;
        history.Add(new InputRecord { Request = 1, X = 10 });
        history.Session = 2;
        history.Add(new InputRecord { Request = 1, X = 20 });
        Assert.Equal(20, Assert.Single(history.Copy(1, 2)).X);
    }

    [Fact]
    public void RedactionAndLossCannotBecomeSuccess()
    {
        var tape = Game();
        tape.Records[0].Stage = InputStage.Redacted;
        Assert.Equal("Incomplete", Replay(tape).Reason);
        using var player = new PlayerInputState(1);
        player.Define(_jump, "play");
        var source = player.Bind(_jump, "key");
        player.History = new InputHistory();
        source.Set(true, 0);
        source.Set(false, 0);
        player.Sample(0);
        Assert.True(player.History.Incomplete);
        Assert.Equal(1, player.History.Overflows);
    }
}
