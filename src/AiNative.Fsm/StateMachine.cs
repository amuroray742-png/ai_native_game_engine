using System;
using System.Collections.Generic;

namespace AiNative.Fsm
{
    /// <summary>
    /// 由单个所有者同步驱动。状态标识必须具有稳定的相等性，状态行为通过上下文或独立对象的方法传入。
    /// 回调中可读取当前状态，禁止嵌套驱动或再次调用转换条件。未处理的回调异常原样传播并使实例永久故障。
    /// </summary>
    public sealed class StateMachine<TState, TContext> where TState : notnull where TContext : class
    {
        private sealed class State
        {
            internal readonly TState Id;
            internal readonly Action<TContext>? Enter;
            internal readonly Action<TContext>? Update;
            internal readonly Action<TContext>? Exit;

            internal State(TState id, Action<TContext>? enter, Action<TContext>? update, Action<TContext>? exit)
            {
                Id = id;
                Enter = enter;
                Update = update;
                Exit = exit;
            }
        }

        private readonly TContext _context;
        private readonly Func<TState, TState, bool>? _allowed;
        private readonly Dictionary<TState, State> _states = new Dictionary<TState, State>();
        private State? _current;
        private bool _inCallback;

        /// <summary>所有者管理上下文与外部资源。可选转换条件须为无副作用的同步判断。</summary>
        public StateMachine(TContext context, Func<TState, TState, bool>? allowed = null)
        {
            _context = context ?? throw new ArgumentNullException(nameof(context));
            _allowed = allowed;
        }

        public bool IsFaulted
        {
            get; private set;
        }
        public bool IsRunning => _current != null && !IsFaulted;

        /// <summary>退出回调期间仍返回原状态，进入时已切换到目标。未启动、停止或故障时拒绝访问。</summary>
        public TState Current => Active.Id;

        private State Active => IsRunning ? _current! : throw new InvalidOperationException("State machine is not running.");

        /// <summary>停止时显式注册。省略回调即可使用简单状态。重复标识会抛出 ArgumentException。</summary>
        public void Define(TState id, Action<TContext>? enter = null, Action<TContext>? update = null,
            Action<TContext>? exit = null)
        {
            RequireStopped();
            _states.Add(id, new State(id, enter, update, exit));
        }

        /// <summary>从已定义的状态启动并执行一次进入回调。</summary>
        public void Start(TState initial)
        {
            Restore(initial);
            Invoke(Active.Enter);
        }

        /// <summary>仅恢复当前状态，跳过进入回调。所有者先验证并恢复上下文，避免重复发奖或通知。</summary>
        public void Restore(TState saved)
        {
            RequireStopped();
            if (!_states.TryGetValue(saved, out State state))
            {
                throw new ArgumentException("Undefined state.", nameof(saved));
            }
            _current = state;
        }

        /// <summary>不执行进入或退出。未知、同状态或不允许的目标返回 false。</summary>
        public bool CanTransitionTo(TState target)
        {
            RequireAvailable();
            State current = Active;
            if (!_states.TryGetValue(target, out State next) || next == current)
            {
                return false;
            }
            if (_allowed == null)
            {
                return true;
            }
            _inCallback = true;
            try
            {
                return _allowed(current.Id, next.Id);
            }
            catch
            {
                IsFaulted = true;
                throw;
            }
            finally
            {
                _inCallback = false;
            }
        }

        /// <summary>拒绝时返回 false。成功路径按退出、切换、进入顺序执行，不回滚回调已产生的外部效果。</summary>
        public bool TryTransition(TState target)
        {
            if (!CanTransitionTo(target))
            {
                return false;
            }
            State next = _states[target];
            Invoke(Active.Exit);
            _current = next;
            Invoke(next.Enter);
            return true;
        }

        /// <summary>仅驱动当前状态一次，不读取时钟，也不自动切换状态。</summary>
        public void Update()
        {
            RequireAvailable();
            Invoke(Active.Update);
        }

        /// <summary>退出当前状态并停止。正常停止可重复调用，之后允许重新启动或恢复。</summary>
        public void Stop()
        {
            RequireAvailable();
            if (_current != null)
            {
                Invoke(_current.Exit);
                _current = null;
            }
        }

        private void RequireStopped()
        {
            RequireAvailable();
            if (_current != null)
            {
                throw new InvalidOperationException("Stop the state machine first.");
            }
        }

        private void RequireAvailable()
        {
            if (_inCallback || IsFaulted)
            {
                throw new InvalidOperationException("State machine is executing a callback or has faulted.");
            }
        }

        private void Invoke(Action<TContext>? callback)
        {
            if (callback == null)
            {
                return;
            }
            _inCallback = true;
            try
            {
                callback(_context);
            }
            catch
            {
                IsFaulted = true;
                throw;
            }
            finally
            {
                _inCallback = false;
            }
        }
    }
}
