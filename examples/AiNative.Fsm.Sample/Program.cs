using System;
using AiNative.Fsm;

var round = new Round();
var running = new Running();
var machine = new StateMachine<Phase, Round>(round, (from, to) =>
    (from, to) is (Phase.Ready, Phase.Playing) or (Phase.Playing, Phase.Completed));
machine.Define(Phase.Ready);
machine.Define(Phase.Playing, update: running.Advance);
machine.Define(Phase.Completed, enter: state => state.Rewards++);
machine.Start(Phase.Ready);
if (machine.TryTransition(Phase.Completed) || !machine.TryTransition(Phase.Playing))
{
    throw new InvalidOperationException("Invalid start sequence.");
}
machine.Update();
if (round.Steps != 1 || !machine.TryTransition(Phase.Completed))
{
    throw new InvalidOperationException("Round did not finish.");
}

Phase checkpoint = machine.Current;
machine.Stop();
// 上下文中的已发奖励随检查点保留。恢复状态不得再次执行进入回调。
machine.Restore(checkpoint);
if (round.Rewards != 1)
{
    throw new InvalidOperationException("Reward must be granted exactly once.");
}
Console.WriteLine($"{machine.Current}, steps={round.Steps}, rewards={round.Rewards}");
machine.Stop();

internal enum Phase
{
    Ready,
    Playing,
    Completed
}

internal sealed class Round
{
    internal int Steps;
    internal int Rewards;
}

internal sealed class Running
{
    internal void Advance(Round round)
    {
        round.Steps++;
    }
}
