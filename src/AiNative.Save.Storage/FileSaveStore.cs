using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

namespace AiNative.Save.Storage
{
    public enum PublishStage { BlocksWritten, BeforePublish, Published, BothHeadsInstalled }

    public sealed partial class FileSaveStore : ISaveStore
    {
        private readonly string _root;
        private readonly Action<PublishStage>? _checkpoint;

        private readonly Func<string, long?> _available;
        private readonly StoragePolicy _policy;
        private readonly Func<DateTimeOffset> _utcNow;
        private long _writtenBytes;

        /// <summary>此实例已完成的逻辑文件写入字节，含发布证据与备份，不随回收减少。</summary>
        public long WrittenBytes => Interlocked.Read(ref _writtenBytes);

        public FileSaveStore(string root, Action<PublishStage>? checkpoint = null, Func<string, long?>? availableBytes = null,
            StoragePolicy? policy = null, Func<DateTimeOffset>? utcNow = null)
        {
            _root = Path.GetFullPath(root);
            _checkpoint = checkpoint;
            _available = availableBytes ?? FreeSpace;
            _policy = policy ?? new StoragePolicy();
            _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
        }

        private static long? FreeSpace(string directory)
        {
            try
            { return new DriveInfo(directory).AvailableFreeSpace; }
            catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException or NotSupportedException)
            {
                // Some Unity platforms cannot report the free space. Actual write errors still take precedence.
                return null;
            }
        }

        private static long Estimate(ProfileImage image, IReadOnlyDictionary<string, string>? unchanged)
        {
            long bytes = 4096;
            foreach (var entry in image.Blocks)
            {
                bytes += 256L + 6L * entry.Key.Length;
                if (unchanged == null || !unchanged.ContainsKey(entry.Key))
                { bytes += entry.Value.Size; }
            }
            return bytes;
        }

        // On restore or first creation the reusable data can come from multiple revisions.
        private static long AdditionalBytes(string dir, ProfileImage candidate, HashSet<string> keep)
        {
            long bytes = Estimate(candidate, null);
            foreach (var block in candidate.Blocks.Values)
            {
                string hash = SaveManifest.Digest(block.CopyBytes());
                if (!keep.Add(hash))
                { bytes -= block.Size; continue; }
                string path = Path.Combine(dir, hash);
                if (!File.Exists(path))
                { continue; }
                try
                {
                    SaveManifest.VerifyFile(path, hash);
                    bytes -= block.Size;
                }
                catch (InvalidDataException) { /* A damaged block still needs a replacement. */ }
            }
            return bytes;
        }

        private string Folder(string id) => Path.Combine(_root, "profile-" + SaveId.Check(id));

        public SaveResult Read(string profileId)
        {
            string dir = Folder(profileId);
            try
            {
                using (var read = Acquire(dir, false))
                {
                    string? unresolved = Unresolved(dir);
                    if (unresolved == null)
                    {
                        return ReadCurrent(dir, profileId);
                    }
                    if (Path.GetFileName(unresolved) == "pending")
                    {
                        ReadIntent(unresolved);
                        return ReadCurrent(dir, profileId);
                    }
                }
                // 读取时已拿到共享租约，仍有 publishing 说明写入者退出时没给出回执。
                using var lease = Acquire(dir, true);
                string path = Path.Combine(dir, "publishing");
                if (File.Exists(path))
                {
                    SaveResult resolution = Reconcile(dir, profileId, path);
                    if (resolution.Status == SaveStatus.OutcomeUnknown)
                    {
                        return resolution;
                    }
                }
                return ReadCurrent(dir, profileId);
            }
            catch (DirectoryNotFoundException)
            {
                return new SaveResult(SaveStatus.NotFound);
            }
            catch (Exception error) when (IsStorageError(error))
            {
                return new SaveResult(Classify(error));
            }
        }

        private static SaveResult ReadCurrent(string dir, string profileId)
        {
            SaveManifest? latest = Current(dir, profileId);
            return latest == null ? new SaveResult(SaveStatus.NotFound) : new SaveResult(latest.Open(dir));
        }

        private static FileStream Acquire(string dir, bool write)
        {
            // Readers keep a shared lease until all referenced blocks have been copied.
            return new FileStream(Path.Combine(dir, "lease"), FileMode.OpenOrCreate,
                write ? FileAccess.ReadWrite : FileAccess.Read, write ? FileShare.None : FileShare.Read);
        }

        private static bool IsParent(SaveManifest later, SaveManifest earlier) =>
            later.Previous == earlier.Hash && later.ParentId == earlier.CommitId && later.Revision - 1 == earlier.Revision;

        private static SaveManifest? Current(string dir, string profileId)
        {
            SaveManifest? current = null;
            string[] heads = Heads(dir).ToArray();
            bool wrongIndex = false;
            bool identicalPair = false;
            foreach (string path in heads)
            {
                SaveManifest manifest = ReadHead(path, dir, profileId);
                wrongIndex |= Path.GetFileName(path) != "head-" + manifest.Revision % 2;
                identicalPair = current?.Hash == manifest.Hash;
                if (current != null && current.Hash != manifest.Hash)
                {
                    var later = current.Revision > manifest.Revision ? current : manifest;
                    var earlier = later == current ? manifest : current;
                    if (!IsParent(later, earlier))
                    {
                        throw new InvalidDataException("Divergent published heads require explicit recovery.");
                    }
                }
                if (current == null || manifest.Revision > current.Revision)
                { current = manifest; }
            }
            if (wrongIndex && !identicalPair)
            {
                throw new InvalidDataException("Misplaced published head.");
            }
            if (heads.Length < 2 && (current?.Revision > 1 || File.Exists(Path.Combine(dir, "paired"))))
            {
                throw new InvalidDataException("Missing head requires explicit recovery.");
            }
            if (current == null && (Directory.EnumerateDirectories(dir, "backup-*").Any() ||
                Directory.EnumerateDirectories(dir, "damage-*").Any() ||
                (!File.Exists(Path.Combine(dir, "creating")) &&
                    Directory.EnumerateFiles(dir).Any(path => Path.GetFileName(path).Length == 64))))
            {
                throw new InvalidDataException("Profile objects without a committed head.");
            }
            if (current == null && File.Exists(Path.Combine(dir, "creating")))
            {
                ReadRecord(Path.Combine(dir, "creating"));
            }
            return current;
        }

        private static SaveManifest ReadHead(string path, string dir, string profileId) =>
            SaveManifest.Load(dir, profileId, ReadRecord(path));

        private static string ReadRecord(string path)
        {
            string record = File.ReadAllText(path);
            if (record.Length != 128 || SaveManifest.Digest(Encoding.ASCII.GetBytes(record.Substring(0, 64))) != record.Substring(64))
            {
                throw new InvalidDataException();
            }
            return SaveManifest.CheckedHash(record.Substring(0, 64));
        }

        public SaveResult Publish(ProfileImage candidate, Durability durability, CancellationToken cancellation)
        {
            if (durability != Durability.Normal)
            {
                return new SaveResult(SaveStatus.UnsupportedDurability);
            }
            string dir = Folder(candidate.ProfileId);
            try
            {
                Directory.CreateDirectory(dir);
                using var lease = Acquire(dir, true);
                if (Unresolved(dir) != null)
                {
                    return new SaveResult(SaveStatus.Busy, candidate.CommitId);
                }
                SaveManifest? parent = Current(dir, candidate.ProfileId);
                if (WasUnpublished(dir, candidate.CommitId) || ArchivedCommit(dir, candidate.CommitId) ||
                    (parent?.CommitId ?? Guid.Empty) != candidate.ParentId ||
                    (parent?.Revision ?? 0) != candidate.Revision - 1)
                {
                    return new SaveResult(SaveStatus.Conflict);
                }
                cancellation.ThrowIfCancellationRequested();
                SaveManifest? backup = candidate.RequiresBackup ? parent : null;
                Dictionary<string, string>? unchanged = null;
                if (parent == null)
                {
                    var keep = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    long required = AdditionalBytes(dir, candidate, keep);
                    string creating = Path.Combine(dir, "creating");
                    string? original = File.Exists(creating) ? ReadRecord(creating) : null;
                    ReclaimCreation(dir, candidate.ProfileId, keep, retry: true);
                    if (!HasSpace(dir, required, null))
                    { return new SaveResult(SaveStatus.InsufficientSpace, candidate.CommitId); }
                    // Preserve the old list until its replacement can account for all reused blocks.
                    byte[] first = SaveManifest.Encode(candidate, string.Empty, null);
                    string firstHash = SaveManifest.Digest(first);
                    if (original == null)
                    { InstallRecord(dir, creating, firstHash); }
                    WriteObject(dir, firstHash, first);
                    if (original != null && original != firstHash)
                    {
                        InstallRecord(dir, creating, firstHash);
                        if (!keep.Contains(original))
                        { File.Delete(Path.Combine(dir, original)); }
                    }
                }
                else
                {
                    unchanged = parent.VerifyForPublish(dir, candidate);
                    if (!EnsureSpace(dir, Estimate(candidate, unchanged), backup, parent))
                    {
                        return new SaveResult(SaveStatus.InsufficientSpace, candidate.CommitId);
                    }
                }
                if (backup != null)
                {
                    Backup(dir, backup, protect: true);
                }
                byte[] manifest = SaveManifest.Encode(candidate, parent?.Hash ?? string.Empty,
                    (key, bytes) => WriteObject(dir, key, bytes), unchanged, cancellation);
                _checkpoint?.Invoke(PublishStage.BlocksWritten);
                string hash = SaveManifest.Digest(manifest);
                WriteObject(dir, hash, manifest);
                SaveManifest next = SaveManifest.Load(dir, candidate.ProfileId, hash);
                next.VerifyBlocks(dir);
                SaveResult result = PublishHeads(dir, candidate, hash, restore: false, cancellation);
                if (result.Succeeded && next.Revision > 1 && (next.Revision - 1) % _policy.MaintenanceInterval == 0)
                {
                    TryMaintain(dir, next);
                }
                return result;
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                return new SaveResult(SaveStatus.Cancelled, candidate.CommitId);
            }
            catch (Exception error) when (IsStorageError(error))
            {
                return new SaveResult(Classify(error), candidate.CommitId);
            }
        }

        private void WriteObject(string dir, string key, byte[] bytes)
        {
            string path = Path.Combine(dir, key);
            if (File.Exists(path))
            {
                SaveManifest.VerifyFile(path, key);
                return;
            }
            File.Move(WriteTemp(dir, bytes), path);
        }

        private string WriteTemp(string dir, byte[] bytes)
        {
            string path = Path.Combine(dir, Guid.NewGuid().ToString("N") + ".tmp");
            using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            stream.Write(bytes, 0, bytes.Length);
            stream.Flush(true);
            Interlocked.Add(ref _writtenBytes, bytes.Length);
            return path;
        }

        private static bool IsStorageError(Exception error) =>
            error is IOException || error is InvalidDataException || error is UnauthorizedAccessException ||
            error is System.Text.Json.JsonException || error is NotSupportedException;

        private static SaveStatus Classify(Exception error) => error switch
        {
            NotSupportedException => SaveStatus.Incompatible,
            FileNotFoundException or InvalidDataException or System.Text.Json.JsonException => SaveStatus.Corrupt,
            IOException io when (io.HResult & 0xffff) is 112 or 39 or 28 => SaveStatus.InsufficientSpace,
            _ => SaveStatus.Unavailable
        };
    }
}
