using System;
using System.Collections.Generic;
using System.Threading;

namespace AiNative.Save
{
    public enum SaveStatus
    {
        Success, NotFound, AlreadyExists, Conflict, Invalid, Incompatible, Corrupt, Unavailable,
        InsufficientSpace, UnsupportedDurability, Cancelled, OutcomeUnknown, Closed, Busy, Merged
    }

    public enum Durability { Normal, Strong }

    public sealed class SaveResult
    {
        public SaveStatus Status { get; }
        public Guid CommitId { get; }
        public ProfileImage? Image { get; }
        public bool Succeeded => Status == SaveStatus.Success;

        public SaveResult(ProfileImage image)
        {
            Image = image;
            CommitId = image.CommitId;
            Status = SaveStatus.Success;
        }

        public SaveResult(SaveStatus status, Guid commitId = default)
        {
            if (status == SaveStatus.Success)
            {
                throw new ArgumentException("A successful commit requires an image.");
            }
            Status = status;
            CommitId = commitId;
        }
    }

    /// <summary>Publish only when the parent is still current. Never report cancellation after publication.</summary>
    public interface ISaveStore
    {
        SaveResult Read(string profileId);
        SaveResult Publish(ProfileImage candidate, Durability durability, CancellationToken cancellation);
    }

    public sealed class MemorySaveStore : ISaveStore, ICommitResolutionStore
    {
        private readonly Dictionary<string, ProfileImage> _profiles = new Dictionary<string, ProfileImage>();
        private readonly Dictionary<string, Guid> _pending = new();
        private readonly Dictionary<string, Guid> _unpublished = new();
        private readonly object _gate = new object();

        public Func<ProfileImage, SaveStatus>? BeforePublish { get; set; }

        public SaveResult Read(string profileId)
        {
            lock (_gate)
            {
                return _profiles.TryGetValue(SaveId.Check(profileId), out ProfileImage image)
                    ? new SaveResult(image) : new SaveResult(SaveStatus.NotFound);
            }
        }

        public SaveResult Publish(ProfileImage candidate, Durability durability, CancellationToken cancellation)
        {
            if (durability != Durability.Normal)
            {
                return new SaveResult(SaveStatus.UnsupportedDurability);
            }
            SaveStatus status;
            try
            {
                status = BeforePublish?.Invoke(candidate) ?? SaveStatus.Success;
            }
            catch
            {
                // 回调只在发布前运行，即使调用方收到异常也能按原标识查证。
                lock (_gate)
                {
                    _pending.TryAdd(candidate.ProfileId, candidate.CommitId);
                }
                throw;
            }
            lock (_gate)
            {
                if (_pending.ContainsKey(candidate.ProfileId))
                {
                    return new SaveResult(SaveStatus.Busy, candidate.CommitId);
                }
                if (_unpublished.TryGetValue(candidate.ProfileId, out Guid failed) && failed == candidate.CommitId)
                {
                    return new SaveResult(SaveStatus.Conflict, candidate.CommitId);
                }
                if (status == SaveStatus.OutcomeUnknown)
                {
                    _pending.Add(candidate.ProfileId, candidate.CommitId);
                }
                if (status != SaveStatus.Success)
                {
                    return new SaveResult(status, candidate.CommitId);
                }
                _profiles.TryGetValue(candidate.ProfileId, out ProfileImage? current);
                if ((current?.CommitId ?? Guid.Empty) != candidate.ParentId ||
                    (current?.Revision ?? 0) != candidate.Revision - 1)
                {
                    return new SaveResult(SaveStatus.Conflict);
                }
                if (cancellation.IsCancellationRequested)
                {
                    return new SaveResult(SaveStatus.Cancelled);
                }
                _profiles[candidate.ProfileId] = candidate;
                return new SaveResult(candidate);
            }
        }

        public Guid? PendingCommit(string profileId)
        {
            lock (_gate)
            {
                return _pending.TryGetValue(SaveId.Check(profileId), out Guid id) ? id : null;
            }
        }

        public SaveResult ResolveCommit(string profileId, Guid commitId)
        {
            lock (_gate)
            {
                if (_pending.TryGetValue(SaveId.Check(profileId), out Guid pending) && pending == commitId)
                {
                    _pending.Remove(profileId);
                    _unpublished[profileId] = pending;
                }
                if (_unpublished.TryGetValue(profileId, out Guid failed) && failed == commitId)
                {
                    return new SaveResult(SaveStatus.NotFound, commitId);
                }
                return _profiles.TryGetValue(profileId, out ProfileImage image) && image.CommitId == commitId
                    ? new SaveResult(image) : new SaveResult(SaveStatus.OutcomeUnknown, commitId);
            }
        }
    }
}
