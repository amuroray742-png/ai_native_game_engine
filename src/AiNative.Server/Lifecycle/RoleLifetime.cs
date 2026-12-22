using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Threading;
using System.Threading.Tasks;

namespace AiNative.Server.Lifecycle
{
    public enum RoleState { Starting, Live, Ready, Draining, Stopping, Stopped, Faulted }
    public sealed record RoleStopFailure(string Resource, bool TimedOut)
    {
        // 只供本地宿主诊断。异常正文可能包含路径或连接信息。
        [System.Text.Json.Serialization.JsonIgnore]
        public Exception? Error { get; init; }
    }
    public sealed record RoleStopResult(bool Clean, ReadOnlyCollection<RoleStopFailure> Failures);

    /// <summary>
    /// 进程监督者拥有的生命周期。按注册逆序关闭，全部资源共享同一宽限期限。
    /// stop 回调必须立即返回 Task 且响应取消；不在这里同步等待 Actor 或跨线程释放模拟。
    /// </summary>
    public sealed class RoleLifetime
    {
        private readonly object _gate = new object();
        private readonly List<(string Name, Func<CancellationToken, Task> Stop)> _resources = new List<(string, Func<CancellationToken, Task>)>();
        private RoleState _state = RoleState.Starting;
        private readonly List<RoleStopFailure> _criticalFailures = new();
        private Task<RoleStopResult>? _stop;

        public RoleState State { get { lock (_gate) { return _state; } } }

        public void Register(string name, Func<CancellationToken, Task> stop)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(name);
            ArgumentNullException.ThrowIfNull(stop);
            lock (_gate)
            {
                if (_state != RoleState.Starting || _resources.Count >= 1024)
                { throw new InvalidOperationException("只能在启动阶段登记有界资源组。"); }
                foreach (var resource in _resources)
                {
                    if (resource.Name == name)
                    { throw new ArgumentException("资源名称重复。", nameof(name)); }
                }
                _resources.Add((name, stop));
            }
        }

        public void MarkLive() => Transition(RoleState.Starting, RoleState.Live);
        public void MarkReady() => Transition(RoleState.Live, RoleState.Ready);

        internal bool SetAvailability(bool ready)
        {
            lock (_gate)
            {
                RoleState next = ready ? RoleState.Ready : RoleState.Live;
                if (_state is not (RoleState.Live or RoleState.Ready) || _state == next)
                { return false; }
                _state = next;
                return true;
            }
        }

        public void BeginDrain()
        {
            lock (_gate)
            {
                if (_state == RoleState.Live || _state == RoleState.Ready)
                { _state = RoleState.Draining; }
            }
        }

        public void ReportCriticalFailure() => ReportCriticalFailure("control", null);

        internal void ReportCriticalFailure(string source, Exception? error)
        {
            lock (_gate)
            {
                // 每个来源保留最早的故障，重复通知失败不能无限累积。
                if (!_criticalFailures.Exists(failure => failure.Resource == source))
                {
                    _criticalFailures.Add(new RoleStopFailure(source, false) { Error = error });
                }
                _state = RoleState.Faulted;
            }
        }

        /// <summary>幂等：第一个调用确定关闭宽限。返回不干净结果时部署层仍须终止未退出资源。</summary>
        public Task<RoleStopResult> StopAsync(TimeSpan grace)
        {
            if (grace <= TimeSpan.Zero || grace > TimeSpan.FromMinutes(5))
            { throw new ArgumentOutOfRangeException(nameof(grace)); }
            TaskCompletionSource<RoleStopResult> completion;
            lock (_gate)
            {
                if (_stop != null)
                { return _stop; }
                _state = RoleState.Stopping;
                completion = new TaskCompletionSource<RoleStopResult>(TaskCreationOptions.RunContinuationsAsynchronously);
                _stop = completion.Task;
            }
            _ = StopCoreAsync(grace, completion);
            return completion.Task;
        }

        private void Transition(RoleState expected, RoleState next)
        {
            lock (_gate)
            {
                if (_state != expected)
                { throw new InvalidOperationException("非法角色生命周期转换。"); }
                _state = next;
            }
        }

        private async Task StopCoreAsync(TimeSpan grace, TaskCompletionSource<RoleStopResult> completion)
        {
            using var deadline = new CancellationTokenSource(grace);
            var failures = new List<RoleStopFailure>();
            for (int index = _resources.Count - 1; index >= 0; index--)
            {
                var resource = _resources[index];
                Task? stopping = null;
                try
                {
                    stopping = resource.Stop(deadline.Token);
                    await stopping.WaitAsync(deadline.Token).ConfigureAwait(false);
                }
                catch (Exception error)
                {
                    bool timedOut = error is OperationCanceledException && deadline.IsCancellationRequested;
                    var cause = stopping?.Exception is { InnerExceptions.Count: > 1 } multiple ? multiple : error;
                    failures.Add(new RoleStopFailure(resource.Name, timedOut) { Error = timedOut ? null : cause });
                    if (timedOut && stopping != null)
                    { _ = ObserveLateAsync(stopping); }
                }
            }
            lock (_gate)
            {
                failures.InsertRange(0, _criticalFailures);
                bool clean = failures.Count == 0;
                _state = clean ? RoleState.Stopped : RoleState.Faulted;
                completion.SetResult(new RoleStopResult(clean, failures.AsReadOnly()));
            }
        }

        private static async Task ObserveLateAsync(Task stopping)
        {
            try
            { await stopping.ConfigureAwait(false); }
            catch (Exception) { /* 超时资源已记录失败；只观察迟到异常，不改写为正常退出。 */ }
        }
    }
}
