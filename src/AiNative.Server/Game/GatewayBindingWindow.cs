using System.Threading.Tasks;

namespace AiNative.Server.Game;

/// <summary>一条 Gateway 链路断开时，先封住新 Bind，再等已经送入房间的 Bind 返回，最后发布断线事实。</summary>
internal sealed class GatewayBindingWindow
{
    private readonly object _gate = new();
    private readonly TaskCompletionSource _drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _closing;
    private int _active;

    internal bool TryEnter()
    {
        lock (_gate)
        {
            if (_closing)
            { return false; }
            _active++;
            return true;
        }
    }

    internal void Exit()
    {
        lock (_gate)
        { if (--_active == 0 && _closing) { _drained.TrySetResult(); } }
    }

    internal Task End()
    {
        lock (_gate)
        {
            _closing = true;
            if (_active == 0)
            { _drained.TrySetResult(); }
            return _drained.Task;
        }
    }
}
