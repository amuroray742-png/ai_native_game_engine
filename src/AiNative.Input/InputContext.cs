using System;

namespace AiNative.Input
{
    /// <summary>持有者释放令牌时恢复下一个有效的上下文。相同优先级采用最后申请的规则。</summary>
    public sealed class InputContext : IDisposable
    {
        private PlayerInputState? _player;
        internal readonly string Target;
        internal readonly bool Allow;
        internal readonly int Priority;
        internal readonly string Owner;
        internal readonly InputActionKey? Action;

        internal InputContext(PlayerInputState player, string owner, string target, int priority, bool allow, InputActionKey? action)
        {
            _player = player;
            Owner = owner;
            Target = target;
            Priority = priority;
            Allow = allow;
            Action = action;
        }

        public void Dispose()
        {
            _player?.Remove(this);
            _player = null;
        }
    }
}
