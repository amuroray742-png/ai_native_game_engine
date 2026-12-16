using System;

namespace AiNative.Save
{
    /// <summary>档案级提交核对。只有证明未发布才返回 NotFound，缺少证据仍为 OutcomeUnknown。</summary>
    public interface ICommitResolutionStore
    {
        Guid? PendingCommit(string profileId);
        SaveResult ResolveCommit(string profileId, Guid commitId);
    }
}
