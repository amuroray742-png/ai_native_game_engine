using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;

namespace AiNative.Save
{
    public static class SaveId
    {
        // Stable ASCII segments also keep file-backed stores portable.
        public static string Check(string value)
        {
            if (string.IsNullOrEmpty(value) || value.Length > 80)
            {
                throw new ArgumentException("Invalid save identifier.");
            }
            foreach (char c in value)
            {
                if (!(c >= 'a' && c <= 'z' || c >= '0' && c <= '9' || c == '-' || c == '_'))
                {
                    throw new ArgumentException("Invalid save identifier: " + value);
                }
            }
            return value;
        }
    }

    public sealed class SavePoint
    {
        public string Slot { get; }
        public string Id { get; }
        public string Prefix => "points/" + Slot + "/" + Id + "/";

        public SavePoint(string slot, string id)
        {
            Slot = SaveId.Check(slot);
            Id = SaveId.Check(id);
        }
    }

    public sealed class SaveBlock
    {
        private readonly byte[] _bytes;
        public int Version { get; }
        public int Size => _bytes.Length;

        public SaveBlock(int version, byte[] bytes)
        {
            Version = version > 0 ? version : throw new ArgumentOutOfRangeException(nameof(version));
            _bytes = (byte[])bytes.Clone();
        }

        public bool SameContent(SaveBlock other) =>
            SameContent(other.Version, other._bytes);

        /// <summary>按版本和完整正文比较，不持有调用方的缓冲区。</summary>
        public bool SameContent(int version, ReadOnlySpan<byte> bytes) =>
            Version == version && _bytes.AsSpan().SequenceEqual(bytes);

        public byte[] CopyBytes() => (byte[])_bytes.Clone();
    }

    // Unchanged blocks are immutable and can be shared across revisions.
    public sealed class ProfileImage
    {
        public string ProfileId { get; }
        public Guid CommitId { get; }
        public Guid ParentId { get; }
        public long Revision { get; }
        public bool RequiresBackup { get; private set; }
        public IReadOnlyDictionary<string, SaveBlock> Blocks { get; }

        public ProfileImage(string profileId, Guid commitId, Guid parentId, long revision,
            IReadOnlyDictionary<string, SaveBlock> blocks)
        {
            ProfileId = SaveId.Check(profileId);
            if (revision < 1 || commitId == Guid.Empty || commitId == parentId || (revision == 1) != (parentId == Guid.Empty))
            {
                throw new ArgumentException("Invalid commit lineage.");
            }
            CommitId = commitId;
            ParentId = parentId;
            Revision = revision;
            Blocks = new ReadOnlyDictionary<string, SaveBlock>(new Dictionary<string, SaveBlock>(blocks, StringComparer.Ordinal));
        }

        public ProfileImage Next(IReadOnlyDictionary<string, SaveBlock> blocks, bool backup = false) =>
            new ProfileImage(ProfileId, Guid.NewGuid(), CommitId, checked(Revision + 1), blocks) { RequiresBackup = backup };
    }
}
