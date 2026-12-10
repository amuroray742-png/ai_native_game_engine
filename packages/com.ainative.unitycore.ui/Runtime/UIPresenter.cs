namespace AiNative.UnityCore.UI
{
    /// <summary>
    /// 同步窗口绑定。Suspend 和 Unbind 是相互独立且幂等的清理步骤。
    /// 部分失败或 View 已销毁后，两者都可重试。
    /// Unbind 成功后仍可重试 Suspend。清理不能依赖后续帧。
    /// </summary>
    public abstract class UIPresenter
    {
        public abstract void Bind();
        public abstract void Resume();
        public abstract void Suspend();
        public abstract void Unbind();
    }
}
