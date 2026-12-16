using System;
using System.Collections.Generic;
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

    public sealed class ProfileSession
    {
        private readonly ISaveStore _store;
        private readonly SemaphoreSlim _writer = new SemaphoreSlim(1, 1);
        private readonly Dictionary<string, long> _versions = new Dictionary<string, long>();
        private readonly Dictionary<string, long> _saved = new Dictionary<string, long>();
        private volatile ProfileImage _image;
        private volatile bool _closed;
        internal SaveRegistry Registry { get; }
        public ProfileImage Image => _image;
        internal bool IsClosed => _closed;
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
                var empty = new ProfileImage(id, Guid.NewGuid(), Guid.Empty, 1, new Dictionary<string, SaveBlock>());
                result = store.Publish(empty, Durability.Normal, CancellationToken.None);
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

        public IReadOnlyList<PointSummary> ListPoints()
        {
            var points = new List<PointSummary>();
            foreach (var entry in _image.Blocks)
            {
                if (entry.Key.StartsWith("points/", StringComparison.Ordinal) && entry.Key.EndsWith("/@summary", StringComparison.Ordinal))
                {
                    points.Add(new PointSummary(ParsePoint(entry.Key), Encoding.UTF8.GetString(entry.Value.CopyBytes())));
                }
            }
            return points;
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
                _versions[key] = checked(Version(key) + 1);
            }
        }

        public bool IsDirty(SavePoint point, SaveModule module)
        {
            string key = module.Key(point);
            lock (_versions)
            {
                _saved.TryGetValue(key, out long saved);
                return Version(key) != saved;
            }
        }

        /// <summary>Consumes the capture once. A stale capture cannot overwrite the current revision.</summary>
        public async Task<SaveResult> CommitAsync(SaveChange change, CancellationToken cancellation = default,
            Durability durability = Durability.Normal)
        {
            if (change.Owner != this || change.Sealed)
            {
                return new SaveResult(SaveStatus.Invalid);
            }
            ProfileImage candidate = change.Seal();
            if (change.Status != SaveStatus.Success)
            {
                return new SaveResult(change.Status);
            }
            await _writer.WaitAsync().ConfigureAwait(false);
            try
            {
                if (_closed)
                {
                    return new SaveResult(SaveStatus.Closed);
                }
                if (change.Baseline != _image)
                {
                    return new SaveResult(SaveStatus.Conflict);
                }
                SaveResult result = await Task.Run(() => _store.Publish(candidate, durability, cancellation)).ConfigureAwait(false);
                if (result.Succeeded)
                {
                    _image = candidate;
                    lock (_versions)
                    {
                        foreach (var capture in change.Captured)
                        {
                            _saved[capture.Key] = capture.Value;
                        }
                    }
                }
                return result;
            }
            finally
            {
                _writer.Release();
            }
        }

        public async Task CloseAsync()
        {
            await _writer.WaitAsync().ConfigureAwait(false);
            _closed = true;
            _writer.Release();
        }
    }
}
