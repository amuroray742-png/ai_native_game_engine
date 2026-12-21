using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

namespace AiNative.Save.Storage
{
    public sealed partial class FileSaveStore : ICommitResolutionStore
    {
        private static readonly string[] ProtocolNames =
            { "pending", "publishing", "verified", "unpublished", "creating", "paired", "head-0", "head-1", "lease" };

        private static void ValidateNames(string dir)
        {
            foreach (var path in Directory.EnumerateFileSystemEntries(dir))
            {
                string name = Path.GetFileName(path);
                if (name.Length == 64)
                { continue; }
                if (ProtocolNames.Contains(name, StringComparer.OrdinalIgnoreCase) &&
                    (!ProtocolNames.Contains(name, StringComparer.Ordinal) || Directory.Exists(path)))
                { throw new InvalidDataException("Unexpected save protocol entry: " + name); }
            }
        }

        private static string? Unresolved(string dir)
        {
            // 枚举失败要上报，不能把权限错误解释为没有待核对的提交。
            ValidateNames(dir);
            string[] paths = Directory.EnumerateFiles(dir, "p*")
                .Where(path => Path.GetFileName(path) is "publishing" or "pending").ToArray();
            if (paths.Length > 1)
            {
                throw new InvalidDataException("Multiple pending commits.");
            }
            return paths.FirstOrDefault();
        }

        /// <summary>查询档案级待核对标识。访问或校验失败时保留现场并抛出文件异常。</summary>
        public Guid? PendingCommit(string profileId)
        {
            string dir = Folder(profileId);
            try
            {
                using var lease = Acquire(dir, false);
                string? path = Unresolved(dir);
                return path == null ? null : ReadIntent(path).Id;
            }
            catch (DirectoryNotFoundException)
            {
                return null;
            }
        }

        private static string HeadDigest(string dir) =>
            SaveManifest.Digest(Encoding.ASCII.GetBytes(Fingerprint(dir) + (File.Exists(Path.Combine(dir, "paired")) ? "/paired" : "")));

        private static byte[] Intent(string dir, Guid id, string hash, bool restore)
        {
            string text = id.ToString("N") + hash + HeadDigest(dir) + (restore ? "R" : "P");
            return Encoding.ASCII.GetBytes(text + SaveManifest.Digest(Encoding.ASCII.GetBytes(text)));
        }

        private static (Guid Id, string Hash, string Before, bool Restore) ReadIntent(string path)
        {
            string record = File.ReadAllText(path);
            const int length = 32 + 64 + 64 + 1;
            if (record.Length != length + 64 || !Guid.TryParseExact(record.Substring(0, 32), "N", out Guid id) ||
                SaveManifest.Digest(Encoding.ASCII.GetBytes(record.Substring(0, length))) != record.Substring(length) ||
                record[length - 1] is not ('R' or 'P'))
            {
                throw new InvalidDataException("Damaged publication evidence.");
            }
            return (id, SaveManifest.CheckedHash(record.Substring(32, 64)), record.Substring(96, 64), record[length - 1] == 'R');
        }

        // 发布的证据先于入口切换落盘。正常回执清除它，进程退出则留给下一次打开。
        private SaveResult PublishHeads(string dir, ProfileImage candidate, string hash, bool restore, CancellationToken token)
        {
            string intent = Path.Combine(dir, "publishing");
            string temp = candidate.Revision == 1 && !restore ? Path.Combine(dir, "creating") : WriteTemp(dir, Record(hash));
            File.Move(WriteTemp(dir, Intent(dir, candidate.CommitId, hash, restore)), intent);
            bool publishing = false;
            try
            {
                _checkpoint?.Invoke(PublishStage.BeforePublish);
                token.ThrowIfCancellationRequested();
                publishing = true;
                long index = candidate.Revision % 2;
                InstallFile(temp, Path.Combine(dir, "head-" + index));
                if (restore)
                {
                    ReplaceHead(dir, hash, 1 - index);
                    _checkpoint?.Invoke(PublishStage.BothHeadsInstalled);
                    ArchiveDamagedProof(dir, candidate);
                }
                if (candidate.Revision == 2)
                {
                    WritePairMarker(dir);
                }
                _checkpoint?.Invoke(PublishStage.Published);
                File.Delete(intent);
                return new SaveResult(candidate);
            }
            catch (Exception error) when (publishing && (IsStorageError(error) || error is OperationCanceledException))
            {
                // 调用者将得到明确的待确认回执。其他会话不得仅因读取而解除这一保护。
                try
                {
                    File.Move(intent, Path.Combine(dir, "pending"));
                }
                catch (Exception move) when (IsStorageError(move))
                {
                    // 改名失败时仍有 publishing，重开时必须按提交证据核对。
                    return new SaveResult(SaveStatus.OutcomeUnknown, candidate.CommitId);
                }
                return new SaveResult(SaveStatus.OutcomeUnknown, candidate.CommitId);
            }
            finally
            {
                if (!publishing)
                {
                    File.Delete(intent);
                }
            }
        }

        private static bool DamagedProof(string dir, string id)
        {
            string path = Path.Combine(dir, "verified");
            if (!File.Exists(path))
            { return false; }
            var proof = ReadIntent(path);
            try
            {
                VerifiedCandidate(dir, id, proof.Id, proof.Hash).VerifyBlocks(dir);
                return false;
            }
            catch (Exception error) when (Classify(error) == SaveStatus.Corrupt) { return true; }
        }

        // Only after both restored heads are installed. A crash before the move resumes in Reconcile.
        private static void ArchiveDamagedProof(string dir, ProfileImage restored)
        {
            if (!DamagedProof(dir, restored.ProfileId))
            { return; }
            string folder = Path.Combine(dir, "damage-" + restored.CommitId.ToString("N"));
            string proof = Path.Combine(dir, "verified");
            File.Move(proof, Path.Combine(folder, "verified-" + ReadIntent(proof).Id.ToString("N")));
        }

        private static bool ArchivedCommit(string dir, Guid id)
        {
            foreach (string folder in Directory.EnumerateDirectories(dir, "damage-*"))
            {
                if (File.Exists(Path.Combine(folder, "verified-" + id.ToString("N"))))
                { return true; }
            }
            return false;
        }

        private static bool WasUnpublished(string dir, Guid id)
        {
            string failed = Path.Combine(dir, "unpublished");
            return File.Exists(failed) && ReadIntent(failed).Id == id;
        }

        /// <summary>独占租约中按提交身份核对。未查到历史不会被当成未发布。</summary>
        public SaveResult ResolveCommit(string profileId, Guid commitId)
        {
            string dir = Folder(profileId);
            try
            {
                using var lease = Acquire(dir, true);
                string? path = Unresolved(dir);
                if (path != null && ReadIntent(path).Id == commitId)
                {
                    return Reconcile(dir, profileId, path);
                }
                string proof = Path.Combine(dir, "verified");
                if (File.Exists(proof))
                {
                    var saved = ReadIntent(proof);
                    if (saved.Id == commitId)
                    {
                        return new SaveResult(VerifiedCandidate(dir, profileId, saved.Id, saved.Hash).Open(dir));
                    }
                }
                if (ArchivedCommit(dir, commitId))
                { return new SaveResult(SaveStatus.OutcomeUnknown, commitId); }
                if (WasUnpublished(dir, commitId))
                {
                    return new SaveResult(SaveStatus.NotFound, commitId);
                }
                SaveManifest? current = Current(dir, profileId);
                if (current != null)
                {
                    foreach (SaveManifest previous in History(dir, current))
                    {
                        if (previous.CommitId == commitId)
                        {
                            return new SaveResult(previous.Open(dir));
                        }
                    }
                }
            }
            catch (Exception error) when (IsStorageError(error))
            {
                // 缺少证据时不能重复执行奖励。
                return new SaveResult(SaveStatus.OutcomeUnknown, commitId);
            }
            return new SaveResult(SaveStatus.OutcomeUnknown, commitId);
        }

        private static SaveManifest VerifiedCandidate(string dir, string profileId, Guid id, string hash)
        {
            SaveManifest candidate = SaveManifest.Load(dir, profileId, hash);
            if (candidate.CommitId != id)
            {
                throw new InvalidDataException("Commit identity mismatch.");
            }
            return candidate;
        }

        private void WritePairMarker(string dir)
        {
            File.WriteAllText(Path.Combine(dir, "paired"), "2");
            Interlocked.Increment(ref _writtenBytes);
        }

        private SaveResult Reconcile(string dir, string profileId, string path)
        {
            var record = ReadIntent(path);
            SaveManifest candidate = VerifiedCandidate(dir, profileId, record.Id, record.Hash);
            long index = candidate.Revision % 2;
            string head = Path.Combine(dir, "head-" + index);
            if (HeadDigest(dir) == record.Before)
            {
                // 首次创建的 creating 与 head-1 同时切换，丢失两个入口不能证明未发布。
                if (!record.Restore && candidate.Revision == 1 && !File.Exists(Path.Combine(dir, "creating")))
                {
                    return new SaveResult(SaveStatus.OutcomeUnknown, record.Id);
                }
                InstallFile(path, Path.Combine(dir, "unpublished"));
                return new SaveResult(SaveStatus.NotFound, record.Id);
            }
            if (ReadRecord(head) != record.Hash)
            {
                return new SaveResult(SaveStatus.OutcomeUnknown, record.Id);
            }
            ProfileImage image = candidate.Open(dir);
            if (record.Restore)
            {
                ReplaceHead(dir, record.Hash, 1 - index);
                ArchiveDamagedProof(dir, image);
            }
            if (candidate.Revision == 2)
            {
                WritePairMarker(dir);
            }
            InstallFile(path, Path.Combine(dir, "verified"));
            return new SaveResult(image);
        }
    }
}
