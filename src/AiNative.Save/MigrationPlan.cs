using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace AiNative.Save
{
    public sealed class PreparedLoad
    {
        public SaveStatus Status { get; }
        public string Reason { get; }
        public LoadCandidate? Candidate { get; }

        internal PreparedLoad(SaveStatus status, string reason, LoadCandidate? candidate = null)
        {
            Status = status;
            Reason = reason;
            Candidate = candidate;
        }
    }

    public sealed class LoadCandidate
    {
        private readonly ProfileSession _owner;
        private readonly ProfileImage _source;
        private readonly Dictionary<string, SaveBlock> _blocks;
        public SavePoint Point { get; }
        public bool IsCurrent => _owner.Image == _source && !_owner.IsClosed;
        public Guid Baseline => _source.CommitId;
        public bool Migrated { get; }

        internal LoadCandidate(ProfileSession owner, ProfileImage source, SavePoint point, MigrationDraft draft)
        {
            _owner = owner;
            _source = source;
            Point = point;
            _blocks = new Dictionary<string, SaveBlock>(draft.Blocks);
            Migrated = draft.Changed;
        }

        public T Get<T>(SaveModule<T> module)
        {
            _owner.Registry.Require(module);
            return module.Decode(_blocks[module.Key(Point)]);
        }

        // Commit checks the exact baseline again after the host prepares its world.
        public SaveChange Accept() => new SaveChange(_owner, _source, Point, Migrated ? _blocks : null);
    }

    public sealed class MigrationPlan
    {
        private readonly Dictionary<int, Action<MigrationDraft>> _structure = new Dictionary<int, Action<MigrationDraft>>();
        private readonly Dictionary<(SaveModule, int), Func<byte[], byte[]>> _steps =
            new Dictionary<(SaveModule, int), Func<byte[], byte[]>>();
        private readonly int _target;
        private readonly Predicate<MigrationDraft> _validate;

        public MigrationPlan(int structureVersion = 1, Predicate<MigrationDraft>? validate = null)
        {
            _target = structureVersion > 0 ? structureVersion : throw new ArgumentOutOfRangeException(nameof(structureVersion));
            _validate = validate ?? (_ => true);
        }

        public MigrationPlan Restructure(int from, Action<MigrationDraft> transform)
        {
            RequireStep(from, _target);
            _structure.Add(from, transform);
            return this;
        }

        public MigrationPlan Upgrade(SaveModule module, int from, Func<byte[], byte[]> transform)
        {
            RequireStep(from, module.Version);
            _steps.Add((module, from), transform);
            return this;
        }

        private static void RequireStep(int from, int target)
        {
            if (from < 1 || from >= target)
            {
                throw new ArgumentOutOfRangeException(nameof(from));
            }
        }

        public Task<PreparedLoad> PrepareLoadAsync(ProfileSession session, SavePoint point, CancellationToken cancellation = default)
        {
            ProfileImage source = session.Image;
            return Task.Run(() => Prepare(session, source, point, cancellation), cancellation);
        }

        private PreparedLoad Prepare(ProfileSession session, ProfileImage source, SavePoint point, CancellationToken cancellation)
        {
            if (session.IsClosed)
            {
                return new PreparedLoad(SaveStatus.Closed, "closed");
            }
            if (!source.Blocks.ContainsKey(point.Prefix + "@summary"))
            {
                return new PreparedLoad(SaveStatus.NotFound, point.Prefix);
            }
            var draft = new MigrationDraft(source, point);
            try
            {
                if (draft.StructureVersion > _target || session.Registry.StructureVersion != _target ||
                    (source.Blocks.TryGetValue("@schema", out SaveBlock schema) && schema.Version > _target))
                {
                    return new PreparedLoad(SaveStatus.Incompatible, "newer structure");
                }
                for (int v = draft.StructureVersion; v < _target; v++)
                {
                    cancellation.ThrowIfCancellationRequested();
                    if (!_structure.TryGetValue(v, out Action<MigrationDraft> step))
                    {
                        return new PreparedLoad(SaveStatus.Incompatible, "structure " + v);
                    }
                    step(draft);
                    draft.Advance(v + 1);
                }
                foreach (SaveModule module in session.Registry.Modules)
                {
                    cancellation.ThrowIfCancellationRequested();
                    if (!draft.Blocks.TryGetValue(module.Key(point), out SaveBlock block))
                    {
                        continue;
                    }
                    if (block.Version > module.Version)
                    {
                        return new PreparedLoad(SaveStatus.Incompatible, module.Id);
                    }
                    while (block.Version < module.Version)
                    {
                        if (!_steps.TryGetValue((module, block.Version), out Func<byte[], byte[]> transform))
                        {
                            return new PreparedLoad(SaveStatus.Incompatible, module.Id + "@" + block.Version);
                        }
                        block = new SaveBlock(block.Version + 1, transform(block.CopyBytes()));
                        draft.Put(module, block);
                    }
                }
                if (!session.Registry.Modules.Any(m => m.Scope == SaveScope.Point && draft.Has(m)))
                {
                    return new PreparedLoad(SaveStatus.Incompatible, "missing point data");
                }
                if (draft.Changed)
                {
                    draft.Blocks[point.Prefix + "@summary"] = new SaveBlock(1, Array.Empty<byte>());
                }
                draft.Freeze();
                foreach (SaveModule module in session.Registry.Modules)
                {
                    if (draft.Blocks.TryGetValue(module.Key(point), out SaveBlock block))
                    {
                        module.Validate(block);
                    }
                }
                if (!_validate(draft))
                {
                    return new PreparedLoad(SaveStatus.Incompatible, "game validation");
                }
                cancellation.ThrowIfCancellationRequested();
                return new PreparedLoad(SaveStatus.Success, string.Empty, new LoadCandidate(session, source, point, draft));
            }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException or
                KeyNotFoundException or JsonException or FormatException or OverflowException)
            {
                return new PreparedLoad(SaveStatus.Invalid, error.Message);
            }
        }
    }
}
