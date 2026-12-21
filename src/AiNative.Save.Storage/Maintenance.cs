using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace AiNative.Save.Storage
{
    public sealed partial class FileSaveStore
    {
        private int _lastMaintenanceStatus = -1;

        /// <summary>最近一次维护结果。回收失败不改变已经生效的提交回执。</summary>
        public SaveStatus? LastMaintenanceStatus
        {
            get
            {
                int status = Volatile.Read(ref _lastMaintenanceStatus);
                return status < 0 ? null : (SaveStatus)status;
            }
        }

        private bool EnsureSpace(string dir, long required, SaveManifest? backup, SaveManifest? parent)
        {
            if (HasSpace(dir, required, backup))
            {
                return true;
            }
            return parent != null && TryMaintain(dir, parent, backup) && HasSpace(dir, required, backup);
        }

        private bool HasSpace(string dir, long required, SaveManifest? backup)
        {
            long extraBackup = backup == null ? 0 : BackupEstimate(dir, backup);
            if (extraBackup > 0 && _policy.BackupBytes != long.MaxValue)
            {
                long occupied = Directory.EnumerateDirectories(dir, "backup-*").Sum(OccupiedBytes);
                if (extraBackup > _policy.BackupBytes - occupied)
                {
                    return false;
                }
            }
            long extra = checked(required + extraBackup);
            if (_policy.MaximumBytes != long.MaxValue && extra > _policy.MaximumBytes - OccupiedBytes(dir))
            {
                return false;
            }
            long? available = _available(dir);
            return !available.HasValue ||
                (available.Value >= _policy.ReserveBytes && extra <= available.Value - _policy.ReserveBytes);
        }

        private static long OccupiedBytes(string dir)
        {
            long size = 0;
            foreach (FileSystemInfo entry in new DirectoryInfo(dir).EnumerateFileSystemInfos())
            {
                if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    throw new InvalidDataException("Cannot measure storage through a link.");
                }
                size = checked(size + (entry is FileInfo file ? file.Length : OccupiedBytes(entry.FullName)));
            }
            return size;
        }

        private bool TryMaintain(string dir, SaveManifest latest, SaveManifest? protect = null)
        {
            try
            {
                Reclaim(dir, latest, protect);
                return true;
            }
            catch (Exception error) when (IsStorageError(error))
            {
                Volatile.Write(ref _lastMaintenanceStatus, (int)Classify(error));
                return false;
            }
        }

        /// <summary>独占租约内验证完整引用集合后回收。待核对时返回 0，访问或验证失败向调用方报告文件异常。</summary>
        public long Collect(string profileId)
        {
            string dir = Folder(profileId);
            try
            {
                using var lease = Acquire(dir, true);
                if (Unresolved(dir) != null)
                {
                    Volatile.Write(ref _lastMaintenanceStatus, (int)SaveStatus.Busy);
                    return 0;
                }
                var current = Current(dir, profileId);
                if (current != null)
                { return Reclaim(dir, current); }
                if (!File.Exists(Path.Combine(dir, "creating")))
                { throw new FileNotFoundException(); }
                return ReclaimCreation(dir, profileId, new HashSet<string>());
            }
            catch (Exception error) when (IsStorageError(error))
            {
                Volatile.Write(ref _lastMaintenanceStatus, (int)Classify(error));
                throw;
            }
        }

        // Caller holds the exclusive lease and has checked that no published head or unresolved receipt exists.
        private long ReclaimCreation(string dir, string id, HashSet<string> keep, bool retry = false)
        {
            string creating = Path.Combine(dir, "creating");
            if (!File.Exists(creating))
            { return 0; }
            if (File.Exists(Path.Combine(dir, "verified")) || Directory.EnumerateDirectories(dir).Any())
            { throw new InvalidDataException("Unexpected evidence in an unfinished creation."); }
            string hash = ReadRecord(creating);
            if (!File.Exists(Path.Combine(dir, hash)))
            { return 0; }
            SaveManifest abandoned = SaveManifest.Load(dir, id, hash);
            if (abandoned.Revision != 1)
            { throw new InvalidDataException("Invalid initial revision."); }
            long released = 0;
            // Delete the manifest last so a second interruption can resume collection.
            foreach (string key in abandoned.References.Distinct().OrderBy(key => key == hash))
            {
                string path = Path.Combine(dir, key);
                if ((retry && key == hash) || keep.Contains(key) || !File.Exists(path))
                { continue; }
                SaveManifest.VerifyFile(path, key);
                released += new FileInfo(path).Length;
                File.Delete(path);
            }
            Volatile.Write(ref _lastMaintenanceStatus, (int)SaveStatus.Success);
            return released;
        }

        private static bool IsObject(string path)
        {
            string name = Path.GetFileName(path);
            return name.Length == 64 && name.All(Uri.IsHexDigit);
        }

        private static bool IsTemporary(string path) =>
            path.EndsWith(".tmp", StringComparison.Ordinal) &&
            Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "N", out _);

        private static HashSet<string> LiveObjects(string dir, SaveManifest latest)
        {
            // 只在本次独占维护内复用校验结果。清单在加载时已核对，正文按精确摘要逐个验证。
            var live = new HashSet<string>(StringComparer.Ordinal);
            void VerifyReferences(SaveManifest manifest)
            {
                foreach (string hash in manifest.References)
                {
                    if (live.Add(hash) && hash != manifest.Hash)
                    { SaveManifest.VerifyFile(Path.Combine(dir, hash), hash); }
                }
            }

            foreach (SaveManifest manifest in History(dir, latest))
            {
                VerifyReferences(manifest);
            }
            foreach (string head in Heads(dir))
            {
                SaveManifest manifest = ReadHead(head, dir, latest.ProfileId);
                if (manifest.Hash != latest.Hash && manifest.Hash != latest.Previous)
                {
                    throw new InvalidDataException("The published heads do not share a lineage.");
                }
            }
            string proof = Path.Combine(dir, "verified");
            if (File.Exists(proof))
            {
                var record = ReadIntent(proof);
                VerifyReferences(VerifiedCandidate(dir, latest.ProfileId, record.Id, record.Hash));
            }
            // 仅删除时忽略文件名大小写，避免误删可用其他大小写打开的对象。
            return new HashSet<string>(live, StringComparer.OrdinalIgnoreCase);
        }

        // 调用者持独占租约，写入时在生成候选之前或交付完整回执之后才允许维护。
        private long Reclaim(string dir, SaveManifest latest, SaveManifest? protect = null)
        {
            HashSet<string> live = LiveObjects(dir, latest);
            string[] expired = ExpiredBackups(dir, latest.ProfileId, protect).ToArray();
            long released = 0;
            foreach (string file in Directory.EnumerateFiles(dir))
            {
                if (!live.Contains(Path.GetFileName(file)) && (IsObject(file) || IsTemporary(file)))
                {
                    long size = new FileInfo(file).Length;
                    File.Delete(file);
                    released += size;
                }
            }
            foreach (string backup in expired)
            {
                released += RetireBackup(dir, backup);
            }
            Volatile.Write(ref _lastMaintenanceStatus, (int)SaveStatus.Success);
            return released;
        }
    }
}
