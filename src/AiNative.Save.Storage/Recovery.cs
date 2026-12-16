using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace AiNative.Save.Storage
{
    public sealed class RecoveryOption
    {
        internal string Fingerprint { get; }
        public ProfileImage Image { get; }
        public bool Independent { get; }

        internal RecoveryOption(string fingerprint, ProfileImage image, bool independent)
        {
            Fingerprint = fingerprint;
            Image = image;
            Independent = independent;
        }
    }

    public sealed partial class FileSaveStore
    {
        private static IEnumerable<string> Heads(string dir) =>
            Directory.EnumerateFiles(dir, "head-*").Where(p => Path.GetFileName(p) is "head-0" or "head-1")
                .OrderBy(p => p, StringComparer.Ordinal);

        private static string Fingerprint(string dir) => string.Join("/", Heads(dir)
            .Select(path => Path.GetFileName(path) + SaveManifest.Digest(File.ReadAllBytes(path))));

        private static List<SaveManifest> IntactHeads(string dir, string id)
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
            return roots.OrderByDescending(root => root.Image.Revision).ToList();
        }

        private static IEnumerable<SaveManifest> History(string dir, SaveManifest root)
        {
            SaveManifest current = root;
            yield return current;
            for (int generation = 1; generation < 3 && current.Previous.Length != 0; generation++)
            {
                SaveManifest previous = SaveManifest.Load(dir, root.Image.ProfileId, current.Previous);
                if (previous.Image.CommitId != current.Image.ParentId || previous.Image.Revision != current.Image.Revision - 1)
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
            string fingerprint = Fingerprint(dir);
            var options = new List<RecoveryOption>();
            var seen = new HashSet<Guid>();
            foreach (SaveManifest root in IntactHeads(dir, profileId))
            {
                try
                {
                    foreach (SaveManifest entry in History(dir, root))
                    {
                        if (seen.Add(entry.Image.CommitId))
                        {
                            options.Add(new RecoveryOption(fingerprint, entry.Image, false));
                        }
                    }
                }
                catch (Exception error) when (Classify(error) == SaveStatus.Corrupt)
                {
                    // This branch ends at the first unverifiable link.
                }
            }
            foreach (string path in Directory.EnumerateDirectories(dir, "backup-*"))
            {
                try
                {
                    SaveManifest backup = ReadHead(Path.Combine(path, "head-0"), path, profileId);
                    options.Add(new RecoveryOption(fingerprint, backup.Image, true));
                }
                catch (Exception error) when (Classify(error) == SaveStatus.Corrupt)
                {
                    // Never offer a damaged backup.
                }
            }
            return options;
        }

        public SaveResult RestoreConfirmed(RecoveryOption option)
        {
            string id = option.Image.ProfileId;
            string dir = Folder(id);
            Guid commit = Guid.NewGuid();
            bool publishing = false;
            try
            {
                using var lease = Acquire(dir, true);
                if (Fingerprint(dir) != option.Fingerprint)
                {
                    return new SaveResult(SaveStatus.Conflict);
                }
                List<SaveManifest> valid = IntactHeads(dir, id);
                SaveManifest? parent = valid.FirstOrDefault();
                if (parent != null)
                {
                    Backup(dir, parent);
                }
                string quarantine = Path.Combine(dir, "damage-" + commit.ToString("N"));
                Directory.CreateDirectory(quarantine);
                if (valid.Count < 2)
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
                var candidate = new ProfileImage(id, commit, parent?.Image.CommitId ?? Guid.Empty,
                    checked((parent?.Image.Revision ?? 0) + 1), option.Image.Blocks);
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
                SaveManifest.Load(dir, id, hash);
                publishing = true;
                ReplaceHead(dir, hash, candidate.Revision % 2);
                ReplaceHead(dir, hash, 1 - candidate.Revision % 2);
                return new SaveResult(candidate);
            }
            catch (Exception error) when (IsStorageError(error))
            {
                return new SaveResult(publishing ? SaveStatus.OutcomeUnknown : Classify(error), commit);
            }
        }

        private static void ReplaceHead(string dir, string hash, long index)
        {
            string head = Path.Combine(dir, "head-" + index);
            string temp = WriteTemp(dir, Record(hash));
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
            string path = Path.Combine(dir, "backup-" + current.Image.CommitId.ToString("N"));
            Directory.CreateDirectory(path);
            foreach (string key in current.References.Distinct())
            {
                WriteObject(path, key, File.ReadAllBytes(Path.Combine(dir, key)));
            }
            ReplaceHead(path, current.Hash, 0);
            ReadHead(Path.Combine(path, "head-0"), path, current.Image.ProfileId);
        }

        public void CreateBackup(string profileId)
        {
            string dir = Folder(profileId);
            using var lease = Acquire(dir, true);
            Backup(dir, Current(dir, profileId) ?? throw new FileNotFoundException());
        }

        /// <summary>Deletes only unreferenced content. Any broken history stops collection before deletion.</summary>
        public long Collect(string profileId)
        {
            string dir = Folder(profileId);
            using var lease = Acquire(dir, true);
            SaveManifest latest = Current(dir, profileId) ?? throw new FileNotFoundException();
            var live = new HashSet<string>(History(dir, latest).SelectMany(m => m.References));
            foreach (string head in Heads(dir))
            {
                live.UnionWith(ReadHead(head, dir, profileId).References);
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
