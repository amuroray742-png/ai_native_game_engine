using System;
using System.Collections.Generic;
using Xunit;

namespace AiNative.Fsm.Tests;

public sealed class StateMachineTests
{
    private enum Phase
    {
        Idle, Active, Reward, Missing
    }

    [Fact]
    public void UnknownAndDuplicateDefinitionsAreRejectedBeforeStarting()
    {
        var machine = new StateMachine<Phase, object>(new object());
        machine.Define(Phase.Idle);
        Assert.Throws<ArgumentException>(() => machine.Define(Phase.Idle));
        Assert.Throws<ArgumentException>(() => machine.Restore(Phase.Missing));
        Assert.Throws<ArgumentException>(() => machine.Start(Phase.Missing));
        Assert.Throws<InvalidOperationException>(() => machine.Update());
        Assert.Throws<InvalidOperationException>(() => machine.Current);
        Assert.Throws<InvalidOperationException>(() => machine.TryTransition(Phase.Idle));
        Assert.Throws<InvalidOperationException>(() => machine.CanTransitionTo(Phase.Idle));
        machine.Stop();
        Assert.False(machine.IsRunning);
        Assert.False(machine.IsFaulted);
    }

    [Fact]
    public void OwnerDrivesUpdatesAndStopExitsExactlyOnce()
    {
        var log = new List<string>();
        var machine = new StateMachine<Phase, List<string>>(log);
        machine.Define(Phase.Idle, enter: x => x.Add("open"), exit: x => x.Add("close"));
        machine.Define(Phase.Active, enter: x => x.Add("begin"), update: x => x.Add("tick"), exit: x => x.Add("finish"));
        machine.Start(Phase.Idle);
        Assert.Throws<InvalidOperationException>(() => machine.Start(Phase.Active));
        Assert.Throws<InvalidOperationException>(() => machine.Define(Phase.Reward));
        Assert.Throws<InvalidOperationException>(() => machine.Restore(Phase.Active));
        Assert.True(machine.CanTransitionTo(Phase.Active));
        Assert.True(machine.TryTransition(Phase.Active));
        Assert.Equal(Phase.Active, machine.Current);
        Assert.Equal(new[] { "open", "close", "begin" }, log);
        machine.Update();
        machine.Stop();
        machine.Stop();
        Assert.False(machine.IsRunning);
        Assert.Equal(new[] { "open", "close", "begin", "tick", "finish" }, log);
        Assert.Throws<InvalidOperationException>(() => machine.Current);
    }

    [Fact]
    public void IllegalDuplicateAndUnknownTransitionsHaveNoEffects()
    {
        var log = new List<string>();
        var machine = new StateMachine<Phase, List<string>>(log, (from, to) => from == Phase.Idle && to == Phase.Active);
        machine.Define(Phase.Idle, enter: x => x.Add("entered"), exit: x => x.Add("exited"));
        machine.Define(Phase.Reward);
        machine.Define(Phase.Active);
        machine.Start(Phase.Idle);
        foreach (var target in new[] { Phase.Reward, Phase.Missing, Phase.Idle })
        {
            Assert.False(machine.CanTransitionTo(target));
            Assert.False(machine.TryTransition(target));
        }
        Assert.Equal(Phase.Idle, machine.Current);
        Assert.Equal(new[] { "entered" }, log);
        Assert.True(machine.TryTransition(Phase.Active));
        Assert.False(machine.TryTransition(Phase.Idle));
        Assert.False(machine.IsFaulted);
    }

    [Fact]
    public void ExitSeesPreviousStateAndEnterSeesNextState()
    {
        var machine = new StateMachine<Phase, object>(new object());
        var seen = new List<Phase>();
        machine.Define(Phase.Idle, exit: _ => seen.Add(machine.Current));
        machine.Define(Phase.Active, enter: _ => seen.Add(machine.Current));
        machine.Start(Phase.Idle);
        machine.TryTransition(Phase.Active);
        Assert.Equal(new[] { Phase.Idle, Phase.Active }, seen);
    }

    [Fact]
    public void RestoreDoesNotRepeatRewardsOrNotifications()
    {
        var log = new List<string>();
        var machine = new StateMachine<Phase, List<string>>(log);
        machine.Define(Phase.Reward, enter: x => x.Add("reward"), update: x => x.Add("drive"));
        machine.Start(Phase.Reward);
        Phase saved = machine.Current;
        machine.Stop();
        machine.Restore(saved);
        Assert.False(machine.TryTransition(saved));
        machine.Update();
        Assert.Equal(new[] { "reward", "drive" }, log);
    }

    [Fact]
    public void ReentryIsRejectedInGuardsAndCallbacksEvenDuringStartupAndStop()
    {
        int checks = 0;
        StateMachine<Phase, object>? machine = null;
        void Probe(object context)
        {
            checks++;
            Assert.Throws<InvalidOperationException>(() => machine!.TryTransition(Phase.Active));
            Assert.Throws<InvalidOperationException>(() => machine!.CanTransitionTo(Phase.Active));
            Assert.Throws<InvalidOperationException>(() => machine!.Start(Phase.Idle));
            Assert.Throws<InvalidOperationException>(() => machine!.Restore(Phase.Active));
            Assert.Throws<InvalidOperationException>(() => machine!.Define(Phase.Missing));
            Assert.Throws<InvalidOperationException>(() => machine!.Update());
            Assert.Throws<InvalidOperationException>(() => machine!.Stop());
        }

        var context = new object();
        machine = new StateMachine<Phase, object>(context, (_, _) =>
        {
            Probe(context);
            return true;
        });
        machine.Define(Phase.Idle, enter: Probe, update: Probe, exit: Probe);
        machine.Define(Phase.Active, exit: Probe);
        machine.Start(Phase.Idle);
        machine.Update();
        Assert.True(machine.TryTransition(Phase.Active));
        machine.Stop();
        Assert.Equal(5, checks);
        Assert.False(machine.IsFaulted);
    }

    [Theory]
    [InlineData("start")]
    [InlineData("enter")]
    [InlineData("update")]
    [InlineData("exit")]
    [InlineData("stop")]
    [InlineData("guard")]
    public void CallbackFaultPropagatesAndCannotBeRetried(string stage)
    {
        var error = new ApplicationException(stage);
        int attempts = 0;
        void FailAt(string point)
        {
            if (stage == point)
            {
                attempts++;
                throw error;
            }
        }
        var machine = new StateMachine<Phase, object>(new object(), (_, _) =>
        {
            FailAt("guard");
            return true;
        });
        machine.Define(Phase.Idle, enter: _ => FailAt("start"), update: _ => FailAt("update"), exit: _ => FailAt("exit"));
        machine.Define(Phase.Active, enter: _ => FailAt("enter"), exit: _ => FailAt("stop"));
        var actual = Assert.Throws<ApplicationException>(() =>
        {
            machine.Start(Phase.Idle);
            machine.Update();
            machine.TryTransition(Phase.Active);
            machine.Stop();
        });
        Assert.Same(error, actual);
        Assert.True(machine.IsFaulted);
        Assert.False(machine.IsRunning);
        Assert.Throws<InvalidOperationException>(() => machine.Current);
        Assert.Throws<InvalidOperationException>(() => machine.Update());
        Assert.Throws<InvalidOperationException>(() => machine.Restore(Phase.Idle));
        Assert.Throws<InvalidOperationException>(() => machine.Start(Phase.Idle));
        Assert.Throws<InvalidOperationException>(() => machine.Stop());
        Assert.Equal(1, attempts);
    }
}
