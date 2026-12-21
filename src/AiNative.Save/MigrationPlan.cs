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
        private readonly bool _profileOnly;
        private readonly MigrationPlan _plan;
        private readonly ProfileImage _source;
        private readonly Dictionary<string, SaveBlock> _blocks;
        private readonly SavePoint _point;
        public SavePoint Point => !_profileOnly ? _point : throw new InvalidOperationException("Profile candidate has no point.");
        public bool IsCurrent => _owner.Matches(_source);
        public Task<bool> IsCurrentAsync(CancellationToken cancellation = default) =>
            _owner.CheckBaselineAsync(_source, cancellation);
        public Guid Baseline => _source.CommitId;
        public bool Migrated { get; }

        internal LoadCandidate(ProfileSession owner, ProfileImage source, SavePoint point, MigrationDraft draft, bool profileOnly, MigrationPlan plan)
        {
            _owner = owner;
            _source = source;
            _point = point;
            _profileOnly = profileOnly;
            _plan = plan;
            _blocks = new Dictionary<string, SaveBlock>(draft.Blocks);
            Migrated = draft.Changed;
        }

        public bool Has(SaveModule module) => _blocks.ContainsKey(Key(module));

        public T Get<T>(SaveModule<T> module) => module.Decode(_blocks[Key(module)]);

        private string Key(SaveModule module)
        {
            _owner.Registry.Require(module);
            if (_profileOnly && module.Scope == SaveScope.Point)
            {
                throw new InvalidOperationException("Choose a point first.");
            }
            return module.Key(_point);
        }

        // Commit checks the exact baseline again after the host prepares its world.
        public SaveChange Accept() => new SaveChange(_owner, _source, _point, Migrated ? _blocks : null, _profileOnly, _plan);
    }

    public sealed class MigrationPlan
    {
        private readonly Dictionary<int, Action<MigrationDraft>> _structure = new Dictionary<int, Action<MigrationDraft>>();
        private readonly Dictionary<(SaveModule, int), Func<byte[], byte[]>> _steps =
            new Dictionary<(SaveModule, int), Func<byte[], byte[]>>();
        private readonly Dictionary<int, Action<MigrationDraft>> _profileSteps = new Dictionary<int, Action<MigrationDraft>>();
        private readonly int _target;
        private readonly Predicate<MigrationDraft>? _validateProfile;
        private readonly Predicate<MigrationDraft> _validate;
        private readonly Func<MigrationDraft, string>? _describePoint;

        public MigrationPlan(int structureVersion = 1, Predicate<MigrationDraft>? validate = null,
            Predicate<MigrationDraft>? validateProfile = null, Func<MigrationDraft, string>? describePoint = null)
        {
            _target = structureVersion > 0 ? structureVersion : throw new ArgumentOutOfRangeException(nameof(structureVersion));
            _validate = validate ?? (_ => true);
            _validateProfile = validateProfile;
            _describePoint = describePoint;
        }

        public MigrationPlan RestructureProfile(int from, Action<MigrationDraft> transform)
        {
            RequireStep(from, _target);
            _profileSteps.Add(from, transform);
            return this;
        }

        public int TargetVersion => _target;
        public bool HasProfileStep(int from) => _profileSteps.ContainsKey(from);
        public bool HasStructureStep(int from) => _structure.ContainsKey(from);
        public bool HasModuleStep(SaveModule module, int from) => _steps.ContainsKey((module, from));

        private static void Unchanged(MigrationDraft draft) { }
        public MigrationPlan KeepProfile(int from) => RestructureProfile(from, Unchanged);
        public MigrationPlan KeepPoints(int from) => Restructure(from, Unchanged);
        public bool ChangesProfile(int from) => _profileSteps.TryGetValue(from, out var step) && step != Unchanged;
        public bool ChangesPoints(int from) => _structure.TryGetValue(from, out var step) && step != Unchanged;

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
            return Task.Run(() => Prepare(session, source, point, false, cancellation), cancellation);
        }

        public Task<PreparedLoad> PrepareProfileAsync(ProfileSession session, CancellationToken cancellation = default)
        {
            ProfileImage source = session.Image;
            // No point is read, created or exposed during profile preparation.
            return Task.Run(() => Prepare(session, source, new SavePoint("profile", "settings"), true, cancellation), cancellation);
        }

        private PreparedLoad Prepare(ProfileSession session, ProfileImage source, SavePoint point,
            bool profileOnly, CancellationToken cancellation)
        {
            if (session.IsClosed)
            {
                return new PreparedLoad(SaveStatus.Closed, "closed");
            }
            if (!profileOnly && !source.Blocks.ContainsKey(point.Prefix + "@summary"))
            {
                return new PreparedLoad(SaveStatus.NotFound, point.Prefix);
            }
            var draft = new MigrationDraft(source, point);
            try
            {
                if (session.Registry.StructureVersion != _target)
                {
                    return Incompatible("structure");
                }
                draft.EnterProfile();
                int version = session.Registry.ProfileVersion(source.Blocks);
                for (int v = version; v < _target; v++)
                {
                    cancellation.ThrowIfCancellationRequested();
                    if (_profileSteps.TryGetValue(v, out var step))
                    {
                        step(draft);
                    }
                    else if (draft.Blocks.Keys.Any(SaveRegistry.IsProfileData) ||
                        session.Registry.Modules.Any(m => m.Scope != SaveScope.Point))
                    {
                        return Incompatible("profile structure " + v);
                    }
                    draft.Advance(v + 1);
                }
                if (_validateProfile == null && source.Blocks.Keys.Any(k => SaveRegistry.IsProfileData(k) && !draft.Blocks.ContainsKey(k)) &&
                    !draft.Blocks.Keys.Any(k => SaveRegistry.IsProfileData(k) && !source.Blocks.ContainsKey(k)))
                {
                    return Incompatible("profile removal without replacement requires validation");
                }
                string? missing = UpgradeModules(session.Registry, draft, point, true, cancellation);
                if (missing != null)
                {
                    return Incompatible(missing);
                }
                if (!profileOnly)
                {
                    draft.EnterPoint();
                    for (int v = draft.StructureVersion; v < _target; v++)
                    {
                        cancellation.ThrowIfCancellationRequested();
                        if (!_structure.TryGetValue(v, out var step))
                        {
                            return Incompatible("structure " + v);
                        }
                        step(draft);
                        draft.Advance(v + 1);
                    }
                    missing = UpgradeModules(session.Registry, draft, point, false, cancellation);
                    if (missing != null || !session.Registry.Modules.Any(m => m.Scope == SaveScope.Point && draft.Has(m)))
                    {
                        return Incompatible(missing ?? "missing point data");
                    }
                }
                if (!session.Registry.AcceptsBlocks(draft.Blocks))
                {
                    return Incompatible("unexpected migration output");
                }
                draft.Freeze();
                foreach (SaveModule module in session.Registry.Modules)
                {
                    if ((!profileOnly || module.Scope != SaveScope.Point) &&
                        draft.Blocks.TryGetValue(module.Key(point), out SaveBlock block))
                    {
                        module.Validate(block);
                    }
                }
                if (!Valid(draft, profileOnly))
                {
                    return Incompatible("game validation");
                }
                cancellation.ThrowIfCancellationRequested();
                if (!profileOnly && draft.Changed)
                {
                    draft.Blocks[point.Prefix + "@summary"] = PointSummary.Encode(_describePoint?.Invoke(draft) ?? string.Empty);
                }
                // A readable point may share a profile with data that invalidates the entire next save.
                var final = draft.Changed ? new ProfileImage(source.ProfileId, source.CommitId,
                    source.ParentId, source.Revision, draft.Blocks) : source;
                if (!session.Registry.ValidSubmission(final))
                {
                    return Incompatible("profile validation");
                }
                var candidate = new LoadCandidate(session, source, point, draft, profileOnly, this);
                return new PreparedLoad(SaveStatus.Success, string.Empty, candidate);
            }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException or
                KeyNotFoundException or JsonException or FormatException or OverflowException)
            {
                return new PreparedLoad(SaveStatus.Invalid, error.Message);
            }
        }

        private bool Valid(MigrationDraft draft, bool profileOnly)
        {
            draft.EnterProfile();
            if (_validateProfile?.Invoke(draft) == false)
            {
                return false;
            }
            draft.EnterPoint();
            return profileOnly || _validate(draft);
        }

        internal SaveStatus CheckSubmission(ProfileImage image, SavePoint point, bool profileOnly)
        {
            var draft = new MigrationDraft(image, point);
            draft.Freeze();
            try
            {
                return Valid(draft, profileOnly) ? SaveStatus.Success : SaveStatus.Incompatible;
            }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException or
                KeyNotFoundException or JsonException or FormatException or OverflowException)
            {
                return SaveStatus.Invalid;
            }
        }

        private static PreparedLoad Incompatible(string reason) => new PreparedLoad(SaveStatus.Incompatible, reason);

        private string? UpgradeModules(SaveRegistry registry, MigrationDraft draft, SavePoint point,
            bool profile, CancellationToken cancellation)
        {
            foreach (SaveModule module in registry.Modules)
            {
                cancellation.ThrowIfCancellationRequested();
                if ((module.Scope != SaveScope.Point) != profile ||
                    !draft.Blocks.TryGetValue(module.Key(point), out SaveBlock block))
                {
                    continue;
                }
                if (block.Version > module.Version)
                {
                    return module.Id;
                }
                while (block.Version < module.Version)
                {
                    if (!_steps.TryGetValue((module, block.Version), out var transform))
                    {
                        return module.Id + "@" + block.Version;
                    }
                    block = new SaveBlock(block.Version + 1, transform(block.CopyBytes()));
                    draft.Put(module, block);
                }
            }
            return null;
        }
    }
}
