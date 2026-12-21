using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace AiNative.Save
{
    public sealed class ProfileOpen
    {
        public SaveStatus Status { get; }
        public ProfileSession? Session { get; }

        internal ProfileOpen(SaveStatus status, ProfileSession? session)
        {
            Status = status;
            Session = session;
        }
    }

    public sealed partial class ProfileSession
    {
        private readonly ISaveStore _store;
        private readonly SemaphoreSlim _writer = new SemaphoreSlim(1, 1);
        private readonly Dictionary<string, long> _versions = new Dictionary<string, long>();
        private readonly Dictionary<string, long> _saved = new Dictionary<string, long>();
        private volatile ProfileImage _image;
        private volatile bool _closed;
        internal SaveRegistry Registry { get; }
        public ProfileImage Image => _image;
        public bool Uses(SaveRegistry registry) => Registry.SameModules(registry);
        internal bool IsClosed => _closed || _closing;

        internal bool Matches(ProfileImage baseline)
        {
            return !IsClosed && _image == baseline && UnresolvedCommit == null &&
                (!(_store is MemorySaveStore) || _store.Read(baseline.ProfileId).CommitId == baseline.CommitId);
        }

        public Task<bool> IsCurrentAsync(CancellationToken cancellation = default) =>
            CheckBaselineAsync(_image, cancellation);

        internal async Task<bool> CheckBaselineAsync(ProfileImage baseline, CancellationToken cancellation)
        {
            if (!Matches(baseline))
            {
                return false;
            }
            SaveResult read = await Task.Run(() => _store.Read(baseline.ProfileId), cancellation).ConfigureAwait(false);
            return read.Succeeded && read.CommitId == baseline.CommitId && Matches(baseline);
        }
        public Guid SessionId { get; } = Guid.NewGuid();

        private ProfileSession(ISaveStore store, SaveRegistry registry, ProfileImage image)
        {
            _store = store;
            _image = image;
            Registry = registry;
        }

        public static Task<ProfileOpen> OpenProfileAsync(ISaveStore store, SaveRegistry registry, string id) =>
            Task.Run(() => Open(store, registry, id, false));

        public static Task<ProfileOpen> CreateProfileAsync(ISaveStore store, SaveRegistry registry, string id) =>
            Task.Run(() => Open(store, registry, id, true));

        private static ProfileOpen Open(ISaveStore store, SaveRegistry registry, string id, bool create)
        {
            SaveResult result = store.Read(SaveId.Check(id));
            if (create && result.Succeeded)
            {
                return new ProfileOpen(SaveStatus.AlreadyExists, null);
            }
            if (create && result.Status == SaveStatus.NotFound)
            {
                var empty = new ProfileImage(id, Guid.NewGuid(), Guid.Empty, 1, new Dictionary<string, SaveBlock>
                {
                    ["@schema"] = new SaveBlock(registry.StructureVersion, Array.Empty<byte>())
                });
                result = store.Publish(empty, Durability.Normal, CancellationToken.None);
            }
            if (result.Image != null && !registry.CanOpen(result.Image))
            {
                return new ProfileOpen(SaveStatus.Incompatible, null);
            }
            return new ProfileOpen(result.Status, result.Image is ProfileImage image
                ? new ProfileSession(store, registry, image) : null);
        }

        public SaveChange Begin(SavePoint point) => new SaveChange(this, _image, point);

        public T Read<T>(SavePoint point, SaveModule<T> module)
        {
            Registry.Require(module);
            return module.Decode(_image.Blocks[module.Key(point)]);
        }

        public SavePoint? ContinuePoint => _image.Blocks.TryGetValue("@continue", out SaveBlock block)
            ? ParsePoint(Encoding.UTF8.GetString(block.CopyBytes())) : null;

        private static SavePoint ParsePoint(string key)
        {
            string[] parts = key.Split('/');
            return new SavePoint(parts[1], parts[2]);
        }

        public IReadOnlyList<PointSummary> ListPoints() => PointSummary.List(_image.Blocks);
        public string DisplayName => ProfileSummary.Name(_image.ProfileId, _image.Blocks);
        public SaveSlot NewSlot() => new SaveSlot(this, Guid.NewGuid().ToString("N"));
        public SaveSlot SelectSlot(string id) => new SaveSlot(this, SaveId.Check(id));

        public Task<SaveResult> RenameAsync(string displayName)
        {
            var change = Begin(new SavePoint("profile", "name"));
            change.Rename(displayName);
            return CommitAsync(change);
        }

        internal long Version(string key)
        {
            lock (_versions)
            {
                return _versions.TryGetValue(key, out long v) ? v : 0;
            }
        }

        public void MarkChanged(SavePoint point, SaveModule module)
        {
            Registry.Require(module);
            string key = module.Key(point);
            lock (_versions)
            {
                if (IsClosed)
                {
                    throw new InvalidOperationException("Session is closing.");
                }
                _versions[key] = checked(Version(key) + 1);
            }
        }

        public bool IsDirty(SavePoint point, SaveModule module)
        {
            string key = module.Key(point);
            lock (_versions)
            {
                _saved.TryGetValue(key, out long saved);
                return _failed.Any(f => f.Keys.ContainsKey(key)) || Version(key) != saved;
            }
        }

        /// <summary>Consumes the capture once. A stale capture cannot overwrite the current revision.</summary>
        public async Task<SaveResult> CommitAsync(SaveChange change, CancellationToken cancellation = default,
            Durability durability = Durability.Normal)
        {
            if (!Reserve(change, out ProfileImage? candidate) || candidate == null)
            {
                return new SaveResult(SaveStatus.Invalid);
            }
            return await Enqueue(change, candidate, false, cancellation, durability).Completion.ConfigureAwait(false);
        }
    }
}
