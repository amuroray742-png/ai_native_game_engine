using System;
using System.Threading;
using System.Threading.Tasks;
using AiNative.Server.Actors;

namespace AiNative.Server.Game
{
    /// <summary>游戏适配在房间线程上处理消息、期限及最终清理。</summary>
    public interface IRoomBehavior<TState> : IActorBehavior<Action<TState>>
    {
        void CheckDeadline();
        void Terminate(string reason, bool faulted);
    }

    /// <summary>为一个房间提供有界请求邮箱、专用线程及退出后的未决请求结算。</summary>
    public sealed class RoomActor<TState> where TState : IRoomBehavior<TState>
    {
        private readonly DedicatedThreadActor<Action<TState>> _actor;
        private readonly CancellationTokenSource _exited = new();
        private int _overloaded;

        public RoomActor(Guid roomId, Func<TState> createState)
        {
            _actor = new DedicatedThreadActor<Action<TState>>("room-" + roomId, 64, 256 * 1024,
                () => createState(), 16, 64 * 1024);
            _ = ObserveExitAsync();
        }

        public Task Started => _actor.Started;
        public Task Completion => _actor.Completion;
        public bool Overloaded => Volatile.Read(ref _overloaded) != 0;
        public void RequestStop() => _actor.RequestStop();
        public Task StopAsync(CancellationToken cancellationToken = default) => _actor.StopAsync(cancellationToken);

        private async Task ObserveExitAsync()
        {
            try
            { await Completion.ConfigureAwait(false); }
            catch { /* Completion 由 Worker 监督，房间调用方只需唤醒。 */ }
            finally { _exited.Cancel(); }
        }

        public void WakeDeadline()
        {
            // 定时器只唤醒邮箱；到期判断及资源释放始终由房间线程执行。
            if (_actor.Reference.TryPostControl(room => room.CheckDeadline(), 32) == PostResult.Full)
            {
                Interlocked.Exchange(ref _overloaded, 1);
                RequestStop();
            }
        }

        public Task<T> Ask<T>(Func<TState, T> operation, bool control = true, int bytes = 256,
            Func<PostResult, T>? onRejected = null)
        {
            var reply = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            void Handle(TState room)
            {
                try
                {
                    room.CheckDeadline();
                    reply.SetResult(operation(room));
                }
                catch (RoomAdmissionException error)
                {
                    reply.SetException(error);
                }
                catch (Exception error)
                {
                    room.Terminate("SimulationFaulted", faulted: true);
                    reply.SetException(new RoomAdmissionException("OutcomeUnknown", error));
                }
            }
            PostResult result = control ? _actor.Reference.TryPostControl(Handle, bytes) : _actor.Reference.TryPost(Handle, bytes);
            if (result != PostResult.Accepted)
            {
                if (result == PostResult.Full && control)
                {
                    Interlocked.Exchange(ref _overloaded, 1);
                    RequestStop();
                }
                if (onRejected != null)
                { reply.SetResult(onRejected(result)); }
                else
                { reply.SetException(new RoomAdmissionException(result == PostResult.Full ? "Busy" : "RoomLost")); }
            }
            return AwaitReplyAsync(reply.Task);
        }

        /// <summary>房间可在后续逻辑步结算命令。退出时若游戏未能结清已接收的命令，调用方得到 OutcomeUnknown。</summary>
        public async Task<T> AskDeferred<T>(Func<TState, Task<T>> operation, bool control, int bytes, Func<PostResult, T> onRejected)
        {
            Task<T> completion = await Ask(operation, control, bytes, result => Task.FromResult(onRejected(result))).ConfigureAwait(false);
            return await AwaitReplyAsync(completion).ConfigureAwait(false);
        }

        private async Task<T> AwaitReplyAsync<T>(Task<T> reply)
        {
            // 执行器本身发生异常时可能丢弃已接纳消息，不能让调用方无限等待或认定未执行。
            try
            { return await reply.WaitAsync(_exited.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (_exited.IsCancellationRequested)
            {
                // 退出令牌可能先唤醒 WaitAsync，已完成的业务回复仍然有效。
                if (reply.IsCompleted)
                { return await reply.ConfigureAwait(false); }
                throw new RoomAdmissionException("OutcomeUnknown");
            }
        }
    }

    public sealed class RoomAdmissionException : InvalidOperationException
    {
        public RoomAdmissionException(string code, Exception? cause = null) : base(code, cause) => Code = code;
        public string Code { get; }
    }
}
