using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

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
        public IReadOnlyList<string> OmittedKeys { get; }
        public bool CopyOnly => OmittedKeys.Count != 0;
        public IReadOnlyList<string> Points { get; }
        public IReadOnlyList<string> Shared { get; }
        public IReadOnlyList<string> Preferences { get; }
        public bool Empty => Points.Count + Shared.Count + Preferences.Count == 0;

        // Validate all playable points on an isolated image before asking for confirmation.
        public Task<SaveStatus> PreviewAsync(SaveRegistry registry, MigrationPlan plan) =>
            PreviewAsync(registry, plan, Image.ProfileId);

        internal async Task<SaveStatus> PreviewAsync(SaveRegistry registry, MigrationPlan plan, string destination)
        {
            var memory = new MemorySaveStore();
            var copy = new ProfileImage(destination, Guid.NewGuid(), Guid.Empty, 1, Image.Blocks);
            var saved = memory.Publish(copy, Durability.Normal, default);
            if (!saved.Succeeded)
            { return saved.Status; }
            var opened = await ProfileSession.OpenProfileAsync(memory, registry, destination).ConfigureAwait(false);
            if (opened.Session == null)
            { return opened.Status; }
            var profile = await plan.PrepareProfileAsync(opened.Session).ConfigureAwait(false);
            if (profile.Candidate == null)
            { return profile.Status; }
            if (profile.Candidate.Migrated)
            {
                var result = await opened.Session.CommitAsync(profile.Candidate.Accept()).ConfigureAwait(false);
                if (!result.Succeeded)
                { return result.Status; }
            }
            foreach (var point in opened.Session.ListPoints())
            {
                var load = await plan.PrepareLoadAsync(opened.Session, point.Point).ConfigureAwait(false);
                if (load.Candidate == null)
                { return load.Status; }
                if (!load.Candidate.Migrated)
                { continue; }
                var result = await opened.Session.CommitAsync(load.Candidate.Accept()).ConfigureAwait(false);
                if (!result.Succeeded)
                { return result.Status; }
            }
            foreach (var point in opened.Session.ListPoints())
            {
                var prepared = await plan.PrepareLoadAsync(opened.Session, point.Point).ConfigureAwait(false);
                if (prepared.Candidate == null)
                { return prepared.Status; }
            }
            return SaveStatus.Success;
        }

        internal RecoveryOption(string directory, string source, string fingerprint, SaveManifest manifest, bool omitTrash = false)
        {
            Directory = directory;
            Source = source;
            ManifestHash = manifest.Hash;
            Fingerprint = fingerprint;
            Image = manifest.Open(source, omitTrash);
            OmittedKeys = Array.AsReadOnly(omitTrash ? manifest.Trash : Array.Empty<string>());
            Points = Array.AsReadOnly(Image.Blocks.Keys.Where(k => k.StartsWith("points/", StringComparison.Ordinal) &&
                k.EndsWith("/@summary", StringComparison.Ordinal)).Select(k => k.Substring(7, k.Length - 16)).ToArray());
            Shared = Array.AsReadOnly(Image.Blocks.Keys.Where(k => k.StartsWith("shared/", StringComparison.Ordinal)).ToArray());
            Preferences = Array.AsReadOnly(Image.Blocks.Keys.Where(k => k.StartsWith("preference/", StringComparison.Ordinal)).ToArray());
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
            var heads = ReadableManifests(dir, profileId);
            var seen = new HashSet<string>();
            foreach (SaveManifest latest in heads)
            {
                if (seen.Contains(latest.Hash))
                { continue; }
                try
                {
                    foreach (SaveManifest entry in History(dir, latest))
                    {
                        if (!seen.Add(entry.Hash))
                        { continue; }
                        try
                        {
                            var option = new RecoveryOption(dir, dir, fingerprint, entry);
                            // 有正式进度后不把空的建档记录显示为可恢复进度。
                            if (entry.Revision != 1 || latest.Revision == 1 || !option.Empty)
                            {
                                options.Add(option);
                            }
                        }
                        catch (Exception error) when (Classify(error) == SaveStatus.Corrupt)
                        {
                            if (entry.Trash.Length == 0)
                            { continue; }
                            try
                            { options.Add(new RecoveryOption(dir, dir, fingerprint, entry, omitTrash: true)); }
                            catch (Exception active) when (Classify(active) == SaveStatus.Corrupt)
                            {
                                // Damage outside the recycle bin disqualifies this revision even for rescue.
                                continue;
                            }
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
                    try
                    { options.Add(new RecoveryOption(dir, path, fingerprint, backup)); }
                    catch (Exception error) when (backup.Trash.Length > 0 && Classify(error) == SaveStatus.Corrupt)
                    {
                        options.Add(new RecoveryOption(dir, path, fingerprint, backup, omitTrash: true));
                    }
                }
                catch (Exception error) when (Classify(error) == SaveStatus.Corrupt)
                {
                    // The manifest or active data could not be verified.
                }
            }
            return options.OrderByDescending(x => x.Points.Count > 0).ThenBy(x => x.Empty)
                .ThenByDescending(x => x.Image.Revision).ThenBy(x => x.CopyOnly).ThenBy(x => x.Independent).ToList();
        }

        /// <summary>Portable, fixed-length namespace for copies of one source profile.</summary>
        public static string RescuePrefix(string profileId) => "rescue-" +
            SaveManifest.Digest(Encoding.ASCII.GetBytes(SaveId.Check(profileId))).Substring(0, 32).ToLowerInvariant() + "-";

        public async Task<SaveResult> RescueConfirmedAsync(RecoveryOption option, string destination, SaveRegistry registry, MigrationPlan plan)
        {
            var status = await option.PreviewAsync(registry, plan, destination).ConfigureAwait(false);
            if (status != SaveStatus.Success)
            { return new SaveResult(status); }
            return await Task.Run(() => RescueConfirmed(option, destination, registry.CanOpen)).ConfigureAwait(false);
        }

        /// <summary>Copy a verified revision to a fresh profile without publishing or resolving anything in the source.</summary>
        public SaveResult RescueConfirmed(RecoveryOption option, string destination, Func<ProfileImage, bool> validate)
        {
            string id = option.Image.ProfileId;
            string dir = Folder(id);
            if (destination == id || dir != option.Directory)
            { return new SaveResult(SaveStatus.Conflict); }
            try
            {
                using var lease = Acquire(dir, false);
                var source = Inspect(dir, id).FirstOrDefault(o => o.Source == option.Source && o.ManifestHash == option.ManifestHash &&
                    o.Fingerprint == option.Fingerprint && o.CopyOnly == option.CopyOnly);
                if (source == null)
                { return new SaveResult(SaveStatus.Conflict); }
                var copy = new ProfileImage(destination, Guid.NewGuid(), Guid.Empty, 1, source.Image.Blocks);
                if (!validate(copy))
                { return new SaveResult(SaveStatus.Incompatible); }
                return Publish(copy, Durability.Normal, default);
            }
            catch (Exception error) when (IsStorageError(error)) { return new SaveResult(Classify(error)); }
        }

        /// <summary>Check current game rules, then recheck the selected revision under the lease.</summary>
        public async Task<SaveResult> RestoreConfirmedAsync(RecoveryOption option, SaveRegistry registry, MigrationPlan plan)
        {
            if (option.CopyOnly)
            { return new SaveResult(SaveStatus.Incompatible); }
            var status = await option.PreviewAsync(registry, plan).ConfigureAwait(false);
            if (status != SaveStatus.Success)
            { return new SaveResult(status); }
            return await Task.Run(() => Restore(option, registry.CanOpen, registry)).ConfigureAwait(false);
        }

        /// <summary>Storage-only recovery. Games should use RestoreConfirmedAsync for migration and validation.</summary>
        public SaveResult RestoreConfirmed(RecoveryOption option, Func<ProfileImage, bool>? compatible = null) =>
            Restore(option, compatible, null);

        private SaveResult Restore(RecoveryOption option, Func<ProfileImage, bool>? compatible, SaveRegistry? registry)
        {
            string id = option.Image.ProfileId;
            string dir = Folder(id);
            if (option.CopyOnly)
            { return new SaveResult(SaveStatus.Incompatible); }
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
                    !entry.CopyOnly && entry.Source == option.Source && entry.ManifestHash == option.ManifestHash);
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
                // Don't overwrite an intact newer-format destination with an older backup.
                if (registry != null && options.Any(o => !o.Independent && o.ManifestHash == parent?.Hash && !registry.CanOpen(o.Image)))
                { return new SaveResult(SaveStatus.Incompatible); }
                var candidate = new ProfileImage(id, commit, parent?.CommitId ?? Guid.Empty,
                    checked((parent?.Revision ?? 0) + 1), source.Image.Blocks);
                var intact = new HashSet<string>(options.Where(o => !o.Independent && !o.CopyOnly).Select(o => o.ManifestHash));
                SaveManifest? backup = parent != null && intact.Contains(parent.Hash) ? parent : null;
                bool quarantineObjects = DamagedProof(dir, id) || heads.Count < 2 || heads.Any(h => !intact.Contains(h.Hash)) ||
                    (heads.Count == 2 && heads[0].Hash != heads[1].Hash && !IsParent(heads[0], heads[1]));
                string[] originals = Directory.EnumerateFiles(dir).Where(path =>
                    Path.GetFileName(path) is "head-0" or "head-1" || (quarantineObjects && IsObject(path))).ToArray();
                long required = AdditionalBytes(dir, candidate, new HashSet<string>()) + originals.Sum(path => new FileInfo(path).Length);
                // 恢复来源可能正是已到期的备份，恢复期间不能触发清理。
                if (!HasSpace(dir, required, backup))
                {
                    return new SaveResult(SaveStatus.InsufficientSpace, commit);
                }
                if (backup != null)
                {
                    Backup(dir, backup, protect: true);
                }
                string quarantine = Path.Combine(dir, "damage-" + commit.ToString("N"));
                Directory.CreateDirectory(quarantine);
                foreach (string path in originals)
                {
                    File.Copy(path, Path.Combine(quarantine, Path.GetFileName(path)));
                    Interlocked.Add(ref _writtenBytes, new FileInfo(path).Length);
                }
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

        private void ReplaceHead(string dir, string hash, long index) =>
            InstallRecord(dir, Path.Combine(dir, "head-" + index), hash);

        private void InstallRecord(string dir, string head, string hash) =>
            InstallFile(WriteTemp(dir, Record(hash)), head);

        private static void InstallFile(string temp, string head)
        {
            if (!File.Exists(head))
            {
                File.Move(temp, head);
                return;
            }
            // A Windows reader can briefly prevent replacement. Keep the same lease, intent,
            // temporary file and commit ID. Never repeat the game operation or the receipt.
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    File.Replace(temp, head, null);
                    return;
                }
                catch (IOException error) when (Path.DirectorySeparatorChar == '\\' &&
                    (error.HResult & 0xffff) is 32 or 33 && attempt < 5 && File.Exists(temp) && File.Exists(head))
                {
                    Thread.Sleep(5 << attempt);
                }
            }
        }

        private static byte[] Record(string hash) =>
            Encoding.ASCII.GetBytes(hash + SaveManifest.Digest(Encoding.ASCII.GetBytes(hash)));
    }
}
