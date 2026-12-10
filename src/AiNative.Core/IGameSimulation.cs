using System;
using System.Collections.Generic;

namespace AiNative.Core
{
    /// <summary>实例由一个运行时独占。拒绝输入无副作用；观察和状态必须隔离内部可变数据。</summary>
    public interface IGameSimulation<in TCommand, out TObservation, out TState> : IDisposable
        where TCommand : class
    {
        /// <summary>先校验命令，再提交规则变化和事件。拒绝时须保留原状态与随机源。</summary>
        CommandResult Execute(TCommand command, DeterministicRandom random);

        /// <summary>全部待处理输入结算后执行一次步进逻辑，可返回本步产生的事件。</summary>
        IReadOnlyList<GameEvent> Advance(StepContext context);

        /// <summary>生成可由宿主独立保留的只读观察。</summary>
        TObservation GetState();

        /// <summary>导出能复现后续规则执行的完整玩法状态，隔离内部可变数据。</summary>
        TState ExportState();
    }
}
