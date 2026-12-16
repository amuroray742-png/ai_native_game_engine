using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace AiNative.Save.Storage
{
    public sealed class RecoveryOption
    {
        internal string Directory { get; }
        internal string Source { get; }
        internal string ManifestHash { get; }
        internal string Fingerprint { get; }
        public ProfileImage Image { get; }
        public bool Independent { get; }

        internal RecoveryOption(string directory, string source, string fingerprint, SaveManifest manifest)
        {
            Directory = directory;
            Source = source;
            ManifestHash = manifest.Hash;
            Fingerprint = fingerprint;
            Image = manifest.Open(source);
            Independent = source != directory;
        }
    }

    public sealed partial class FileSaveStore
    {
        private static IEnumerable<string> Heads(string dir) =>
            Directory.EnumerateFiles(dir, "head-*").Where(p => Path.GetFileName(p) is "head-0" or "head-1")
                .OrderBy(p => p, StringComparer.Ordinal);

        private static string Fingerprint(string dir) => string.Join("/", Heads(dir)
            .Select(path => Path.GetFileName(path) + SaveManifest.Digest(File.ReadAllBytes(path))));

        private static List<SaveManifest> ReadableManifests(string dir, string id)
        {
            var roots = new List<SaveManifest>();
            foreach (string path in Heads(dir))
            {
                try
                {
                    roots.Add(ReadHead(path, dir, id));
                }
                catch (Exception error) when (Classify(error) == SaveStatus.Corrupt)
                {
                    // Keep the damaged head for explicit recovery. Permission/version failures propagate.
                }
            }
            return roots.OrderByDescending(root => root.Revision).ToList();
        }

        private static IEnumerable<SaveManifest> History(string dir, SaveManifest root)
        {
            SaveManifest current = root;
            yield return current;
            for (int generation = 1; generation < 3 && current.Previous.Length != 0; generation++)
            {
                SaveManifest previous = SaveManifest.Load(dir, root.ProfileId, current.Previous);
                if (previous.CommitId != current.ParentId || previous.Revision != current.Revision - 1)
                {
                    throw new InvalidDataException("Broken history.");
                }
                yield return previous;
                current = previous;
            }
        }

        /// <summary>Reads verified sources only. The caller must confirm any rollback of shared rewards.</summary>
        public IReadOnlyList<RecoveryOption> InspectRecovery(string profileId)
        {
            string dir = Folder(profileId);
            using var lease = Acquire(dir, false);
            return Inspect(dir, profileId);
        }

        private static List<RecoveryOption> Inspect(string dir, string profileId)
        {
            string fingerprint = Fingerprint(dir);
            var options = new List<RecoveryOption>();
            SaveManifest? latest = ReadableManifests(dir, profileId).FirstOrDefault();
            if (latest != null)
            {
                try
                {
                    foreach (SaveManifest entry in History(dir, latest))
                    {
                        try
                        {
                            var option = new RecoveryOption(dir, dir, fingerprint, entry);
                            // 有正式进度后不把空的建档记录显示为可恢复进度。
                            if (entry.Revision != 1 || latest.Revision == 1 || option.Image.Blocks.Count != 0)
                            {
                                options.Add(option);
                            }
                        }
                        catch (Exception error) when (Classify(error) == SaveStatus.Corrupt)
                        {
                            // 本代正文损坏，已验证的父清单引用仍可用于寻找旧进度。
                        }
                    }
                }
                catch (Exception error) when (Classify(error) == SaveStatus.Corrupt)
                {
                    // 无法证明的父链不能继续追溯。
                }
            }
            foreach (string path in Directory.EnumerateDirectories(dir, "backup-*"))
            {
                try
                {
                    SaveManifest backup = ReadHead(Path.Combine(path, "head-0"), path, profileId);
                    options.Add(new RecoveryOption(dir, path, fingerprint, backup));
                }
                catch (Exception error) when (Classify(error) == SaveStatus.Corrupt)
                {
                    // Never offer a damaged backup.
                }
            }
            return options;
        }

        /// <summary>确认回退前重新验证来源。游戏可用 compatible 拒绝无法装配的版本。</summary>
        public SaveResult RestoreConfirmed(RecoveryOption option, Func<ProfileImage, bool>? compatible = null)
        {
            string id = option.Image.ProfileId;
            string dir = Folder(id);
            if (dir != option.Directory)
            {
                return new SaveResult(SaveStatus.Conflict);
            }
            Guid commit = Guid.NewGuid();
            try
            {
                using var lease = Acquire(dir, true);
                if (Unresolved(dir) != null)
                {
                    return new SaveResult(SaveStatus.Busy, commit);
                }
                List<RecoveryOption> options = Inspect(dir, id);
                RecoveryOption? source = options.FirstOrDefault(entry => entry.Fingerprint == option.Fingerprint &&
                    entry.Source == option.Source && entry.ManifestHash == option.ManifestHash);
                if (source == null)
                {
                    return new SaveResult(SaveStatus.Conflict);
                }
                if (compatible != null && !compatible(source.Image))
                {
                    return new SaveResult(SaveStatus.Incompatible);
                }
                List<SaveManifest> heads = ReadableManifests(dir, id);
                SaveManifest? parent = heads.FirstOrDefault();
                if (parent != null && options.Any(entry => !entry.Independent && entry.ManifestHash == parent.Hash))
                {
                    Backup(dir, parent);
                }
                string quarantine = Path.Combine(dir, "damage-" + commit.ToString("N"));
                Directory.CreateDirectory(quarantine);
                if (heads.Count < 2 || heads.Any(h => !options.Any(o => !o.Independent && o.ManifestHash == h.Hash)))
                {
                    foreach (string file in Directory.EnumerateFiles(dir))
                    {
                        string name = Path.GetFileName(file);
                        if (name.Length == 64 && name.All(Uri.IsHexDigit))
                        {
                            File.Copy(file, Path.Combine(quarantine, name));
                        }
                    }
                }
                foreach (string path in Heads(dir))
                {
                    File.Copy(path, Path.Combine(quarantine, Path.GetFileName(path)));
                }
                var candidate = new ProfileImage(id, commit, parent?.CommitId ?? Guid.Empty,
                    checked((parent?.Revision ?? 0) + 1), source.Image.Blocks);
                byte[] content = SaveManifest.Encode(candidate, parent?.Hash ?? string.Empty, (key, bytes) =>
                {
                    string path = Path.Combine(dir, key);
                    if (File.Exists(path) && SaveManifest.Digest(File.ReadAllBytes(path)) != key)
                    {
                        File.Replace(WriteTemp(dir, bytes), path, Path.Combine(quarantine, key + ".original"));
                    }
                    WriteObject(dir, key, bytes);
                });
                string hash = SaveManifest.Digest(content);
                WriteObject(dir, hash, content);
                SaveManifest.Load(dir, id, hash).Open(dir);
                return PublishHeads(dir, candidate, hash, restore: true, default);
            }
            catch (Exception error) when (IsStorageError(error))
            {
                return new SaveResult(Classify(error), commit);
            }
        }

        private static void ReplaceHead(string dir, string hash, long index) =>
            InstallRecord(dir, Path.Combine(dir, "head-" + index), hash);

        private static void InstallRecord(string dir, string head, string hash) =>
            InstallFile(WriteTemp(dir, Record(hash)), head);

        private static void InstallFile(string temp, string head)
        {
            if (File.Exists(head))
            {
                File.Replace(temp, head, null);
            }
            else
            {
                File.Move(temp, head);
            }
        }

        private static byte[] Record(string hash) =>
            Encoding.ASCII.GetBytes(hash + SaveManifest.Digest(Encoding.ASCII.GetBytes(hash)));

        private static void Backup(string dir, SaveManifest current)
        {
            string path = Path.Combine(dir, "backup-" + current.CommitId.ToString("N"));
            Directory.CreateDirectory(path);
            foreach (string key in current.References.Distinct())
            {
                WriteObject(path, key, File.ReadAllBytes(Path.Combine(dir, key)));
            }
            ReplaceHead(path, current.Hash, 0);
            ReadHead(Path.Combine(path, "head-0"), path, current.ProfileId).Open(path);
        }

        public void CreateBackup(string profileId)
        {
            string dir = Folder(profileId);
            using var lease = Acquire(dir, true);
            if (Unresolved(dir) != null)
            {
                throw new InvalidOperationException("Resolve the pending commit before backing up.");
            }
            Backup(dir, Current(dir, profileId) ?? throw new FileNotFoundException());
        }

        /// <summary>Deletes only unreferenced content. Any broken history stops collection before deletion.</summary>
        public long Collect(string profileId)
        {
            string dir = Folder(profileId);
            using var lease = Acquire(dir, true);
            if (Unresolved(dir) != null)
            {
                return 0;
            }
            SaveManifest latest = Current(dir, profileId) ?? throw new FileNotFoundException();
            var live = new HashSet<string>();
            foreach (SaveManifest manifest in History(dir, latest))
            {
                manifest.Open(dir);
                live.UnionWith(manifest.References);
            }
            foreach (string head in Heads(dir))
            {
                live.UnionWith(ReadHead(head, dir, profileId).References);
            }
            string proof = Path.Combine(dir, "verified");
            if (File.Exists(proof))
            {
                var record = ReadIntent(proof);
                live.UnionWith(VerifiedCandidate(dir, profileId, record.Id, record.Hash).References);
            }
            long released = 0;
            foreach (string file in Directory.EnumerateFiles(dir))
            {
                string name = Path.GetFileName(file);
                if (!live.Contains(name) && ((name.Length == 64 && name.All(Uri.IsHexDigit)) ||
                    (name.EndsWith(".tmp", StringComparison.Ordinal) && Guid.TryParseExact(Path.GetFileNameWithoutExtension(name), "N", out _))))
                {
                    long size = new FileInfo(file).Length;
                    File.Delete(file);
                    released += size;
                }
            }
            return released;
        }
    }
}
