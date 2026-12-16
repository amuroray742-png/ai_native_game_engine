using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace AiNative.Save.Storage
{
    public sealed partial class FileSaveStore
    {
        private static string BackupDirectory(string dir, SaveManifest manifest) =>
            Path.Combine(dir, "backup-" + manifest.CommitId.ToString("N"));

        private static long BackupEstimate(string dir, SaveManifest manifest)
        {
            string path = BackupDirectory(dir, manifest);
            if (File.Exists(Path.Combine(path, "head-0")))
            {
                return 0;
            }
            // 独立记录 128 字节，预留到期时间和校验信息，已复制完成的对象可在重试时复用。
            long bytes = 256;
            foreach (string hash in manifest.References.Distinct())
            {
                if (!File.Exists(Path.Combine(path, hash)))
                {
                    bytes += new FileInfo(Path.Combine(dir, hash)).Length;
                }
            }
            return bytes;
        }

        /// <summary>创建独立备份。未指定保留期时一直保留。待核对或空间不足时不创建。</summary>
        public void CreateBackup(string profileId)
        {
            string dir = Folder(profileId);
            using var lease = Acquire(dir, true);
            if (Unresolved(dir) != null)
            {
                throw new InvalidOperationException("Resolve the pending commit before backing up.");
            }
            SaveManifest current = Current(dir, profileId) ?? throw new FileNotFoundException();
            current.Open(dir);
            long renewalBytes = _policy.BackupRetention.HasValue &&
                File.Exists(Path.Combine(BackupDirectory(dir, current), "expires")) ? 128 : 0;
            if (!EnsureSpace(dir, renewalBytes, current, current))
            {
                throw new IOException("Insufficient space for an independent backup.", unchecked((int)0x80070070));
            }
            Backup(dir, current, protect: false);
        }

        private void Backup(string dir, SaveManifest current, bool protect)
        {
            string path = BackupDirectory(dir, current);
            Directory.CreateDirectory(path);
            string head = Path.Combine(path, "head-0");
            string expires = Path.Combine(path, "expires");
            bool creating = !File.Exists(head);
            if (creating)
            {
                foreach (string key in current.References.Distinct())
                {
                    WriteObject(path, key, File.ReadAllBytes(Path.Combine(dir, key)));
                }
                ReplaceHead(path, current.Hash, 0);
            }
            SaveManifest copy = ReadHead(head, path, current.ProfileId);
            if (copy.Hash != current.Hash)
            {
                throw new InvalidDataException("Backup identity mismatch.");
            }
            copy.Open(path);
            if (protect || !_policy.BackupRetention.HasValue)
            {
                File.Delete(expires);
            }
            else if (creating || File.Exists(expires))
            {
                // 续期只延长已有期限。没有到期标记的永久副本不能降级为限时副本。
                long deadline = _utcNow().Add(_policy.BackupRetention.Value).ToUnixTimeMilliseconds();
                if (creating || deadline > ReadExpiry(current, expires))
                {
                    InstallFile(WriteTemp(dir, ExpiryRecord(current, deadline)), expires);
                }
            }
        }

        private static byte[] ExpiryRecord(SaveManifest backup, long deadline)
        {
            string value = deadline.ToString(CultureInfo.InvariantCulture);
            string check = SaveManifest.Digest(Encoding.ASCII.GetBytes(backup.Hash + "/" + value));
            return Encoding.ASCII.GetBytes(value + "/" + check);
        }

        private static long ReadExpiry(SaveManifest backup, string expires)
        {
            byte[] record = File.ReadAllBytes(expires);
            string text = Encoding.ASCII.GetString(record).Split('/')[0];
            if (!long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out long deadline) ||
                !record.SequenceEqual(ExpiryRecord(backup, deadline)))
            {
                throw new InvalidDataException("Backup retention could not be verified.");
            }
            return deadline;
        }

        private IEnumerable<string> ExpiredBackups(string dir, string profileId, SaveManifest? protect)
        {
            long? now = null;
            foreach (string path in Directory.EnumerateDirectories(dir, "backup-*"))
            {
                string expires = Path.Combine(path, "expires");
                if (!File.Exists(expires) || (protect != null && path == BackupDirectory(dir, protect)))
                {
                    continue;
                }
                if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                {
                    throw new InvalidDataException("Cannot retire a linked backup.");
                }
                SaveManifest backup = ReadHead(Path.Combine(path, "head-0"), path, profileId);
                if (BackupDirectory(dir, backup) != path)
                {
                    throw new InvalidDataException("Backup identity mismatch.");
                }
                long deadline = ReadExpiry(backup, expires);
                now ??= _utcNow().ToUnixTimeMilliseconds();
                if (deadline > now.Value)
                {
                    continue;
                }
                backup.Open(path);
                var expected = new HashSet<string>(backup.References) { "head-0", "expires" };
                if (Directory.EnumerateFileSystemEntries(path).Any(entry =>
                    !expected.Contains(Path.GetFileName(entry)) ||
                    (File.GetAttributes(entry) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0))
                {
                    throw new InvalidDataException("Unrecognized files in an expiring backup.");
                }
                yield return path;
            }
        }

        private static long RetireBackup(string dir, string backup)
        {
            long size = OccupiedBytes(backup);
            string retired = Path.Combine(dir, "retired-" + Guid.NewGuid().ToString("N"));
            Directory.Move(backup, retired);
            foreach (string file in Directory.EnumerateFiles(retired))
            {
                File.Delete(file);
            }
            Directory.Delete(retired);
            return size;
        }
    }
}
