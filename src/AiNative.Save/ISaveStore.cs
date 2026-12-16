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

    public sealed class MemorySaveStore : ISaveStore
    {
        private readonly Dictionary<string, ProfileImage> _profiles = new Dictionary<string, ProfileImage>();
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
            SaveStatus status = BeforePublish?.Invoke(candidate) ?? SaveStatus.Success;
            if (status != SaveStatus.Success)
            {
                return new SaveResult(status, candidate.CommitId);
            }
            lock (_gate)
            {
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
    }
}
