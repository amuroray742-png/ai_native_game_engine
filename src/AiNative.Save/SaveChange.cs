using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace AiNative.Save
{
    public sealed partial class SaveChange
    {
        private readonly Dictionary<string, SaveBlock> _blocks;
        internal readonly Dictionary<string, long> Captured = new Dictionary<string, long>();
        internal ProfileSession Owner { get; }
        internal ProfileImage Baseline { get; }
        public SavePoint Point { get; }
        internal bool Mergeable => !_continue && !_backup && !Management && Captured.Count > 0;
        private readonly bool _profileOnly;
        private readonly MigrationPlan? _plan;
        private readonly Dictionary<string, long> _operations = new Dictionary<string, long>();
        internal string Target => _profileOnly || _operations.ContainsKey("@display") ? "@profile" :
            _operations.ContainsKey("points/" + Point.Slot + "/@recycle") ? "points/" + Point.Slot + "/" : Point.Prefix;
        private bool Management => _operations.Count != 0;
        internal bool Sealed { get; private set; }
        internal SaveStatus Status { get; private set; } = SaveStatus.Success;
        private bool _described;
        internal bool HasSummary => _described;
        private bool _continue;

        internal SaveChange(ProfileSession owner, ProfileImage baseline, SavePoint point,
            IReadOnlyDictionary<string, SaveBlock>? migrated = null, bool profileOnly = false, MigrationPlan? plan = null)
        {
            _plan = plan;
            _profileOnly = profileOnly;
            Owner = owner;
            Baseline = baseline;
            Point = point;
            _backup = migrated != null;
            _blocks = new Dictionary<string, SaveBlock>(migrated ?? baseline.Blocks);
        }

        public SaveChange Set<T>(SaveModule<T> module, T value)
        {
            EnsureMutable();
            Owner.Registry.Require(module);
            string key = module.Key(Point);
            if (_blocks.TryGetValue(key, out SaveBlock old) && old.Version != module.Version)
            {
                Status = SaveStatus.Incompatible;
                return this;
            }
            long version = Owner.Version(key);
            _blocks[key] = module.Encode(value);
            Captured[key] = version;
            if (module.Scope == SaveScope.Point && !_described)
            {
                Describe(string.Empty);
            }
            return this;
        }

        public SaveChange Describe(string summary)
        {
            EnsureMutable();
            _blocks[Point.Prefix + "@summary"] = PointSummary.Encode(summary);
            _described = true;
            return this;
        }

        public SaveChange ContinueHere()
        {
            EnsureMutable();
            _continue = true;
            _blocks["@continue"] = new SaveBlock(1, Encoding.UTF8.GetBytes(Point.Prefix));
            return this;
        }

        internal ProfileImage Seal()
        {
            EnsureMutable();
            Sealed = true;
            bool edits = _continue || _described || Captured.Count != 0;
            if ((Management && (edits || _plan != null)) || (_profileOnly && edits))
            {
                Status = SaveStatus.Invalid;
            }
            if (_profileOnly || Management)
            {
                return CheckFinalImage();
            }
            IReadOnlyDictionary<string, SaveBlock> versionSource = _blocks.ContainsKey("@schema") ? _blocks : Baseline.Blocks;
            if (Owner.Registry.ProfileVersion(versionSource) != Owner.Registry.StructureVersion)
            {
                Status = SaveStatus.Incompatible;
            }
            _blocks["@schema"] = new SaveBlock(Owner.Registry.StructureVersion, Array.Empty<byte>());
            if (Captured.Keys.Any(k => k.StartsWith(Point.Prefix, StringComparison.Ordinal)))
            {
                long timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                var time = new SaveBlock(1, Encoding.ASCII.GetBytes(timestamp.ToString(System.Globalization.CultureInfo.InvariantCulture)));
                if (!Baseline.Blocks.ContainsKey(Point.Prefix + "@summary"))
                {
                    _blocks[Point.Prefix + "@created"] = time;
                }
                _blocks[Point.Prefix + "@updated"] = time;
            }
            string structure = Point.Prefix + "@structure";
            if (_blocks.ContainsKey(Point.Prefix + "@summary"))
            {
                if (!Baseline.Blocks.ContainsKey(Point.Prefix + "@summary"))
                {
                    _blocks[structure] = new SaveBlock(Owner.Registry.StructureVersion, Array.Empty<byte>());
                }
                int version = _blocks.TryGetValue(structure, out SaveBlock metadata) ? metadata.Version : 1;
                if (version != Owner.Registry.StructureVersion)
                {
                    Status = SaveStatus.Incompatible;
                }
            }
            if ((_described || _continue) && !_blocks.Keys.Any(k =>
                k.StartsWith(Point.Prefix, StringComparison.Ordinal) && !k.StartsWith(Point.Prefix + "@", StringComparison.Ordinal)))
            {
                Status = SaveStatus.Invalid;
            }
            return CheckFinalImage();
        }

        private ProfileImage CheckFinalImage()
        {
            if (!Management && Baseline.Revision % 10 == 0)
            {
                RemoveExpired(DateTimeOffset.UtcNow);
            }
            ProfileImage image = Baseline.Next(_blocks, _backup);
            if (Status == SaveStatus.Success && !Owner.Registry.ValidSubmission(image))
            {
                Status = SaveStatus.Incompatible;
            }
            if (Status == SaveStatus.Success && _plan != null)
            {
                Status = _plan.CheckSubmission(image, Point, _profileOnly);
            }
            return image;
        }

        internal Dictionary<string, long> PendingKeys()
        {
            var keys = new Dictionary<string, long>(Captured);
            foreach (var operation in _operations)
            {
                keys.Add(operation.Key, operation.Value);
            }
            if (_backup)
            {
                keys.Add(_profileOnly ? "@profile-migration" : Point.Prefix + "@migration", 0);
            }
            if (_continue)
            {
                keys.Add("@continue", 0);
            }
            string summary = Point.Prefix + "@summary";
            if (_described && !Captured.Keys.Any(k => k.StartsWith(Point.Prefix, StringComparison.Ordinal)) &&
                (!_continue || !Baseline.Blocks.TryGetValue(summary, out var previous) || !previous.SameContent(_blocks[summary])))
            {
                keys.Add(summary, 0);
            }
            if (keys.Count == 0)
            {
                keys.Add(Point.Prefix + "@transaction", 0);
            }
            return keys;
        }

        private void EnsureMutable()
        {
            if (Sealed)
            {
                throw new InvalidOperationException("Capture already submitted.");
            }
        }
    }
}
