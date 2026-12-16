using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace AiNative.Save
{
    public sealed class SaveChange
    {
        private readonly Dictionary<string, SaveBlock> _blocks;
        internal readonly Dictionary<string, long> Captured = new Dictionary<string, long>();
        internal ProfileSession Owner { get; }
        internal ProfileImage Baseline { get; }
        public SavePoint Point { get; }
        internal bool Sealed { get; private set; }
        internal SaveStatus Status { get; private set; } = SaveStatus.Success;
        private bool _described;
        private bool _continue;

        internal SaveChange(ProfileSession owner, ProfileImage baseline, SavePoint point)
        {
            Owner = owner;
            Baseline = baseline;
            Point = point;
            _blocks = new Dictionary<string, SaveBlock>(baseline.Blocks);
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
            _described = true;
            _blocks[Point.Prefix + "@summary"] = new SaveBlock(1, Encoding.UTF8.GetBytes(summary));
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
            if ((_described || _continue) && !_blocks.Keys.Any(k =>
                k.StartsWith(Point.Prefix, StringComparison.Ordinal) && k != Point.Prefix + "@summary"))
            {
                Status = SaveStatus.Invalid;
            }
            return Baseline.Next(_blocks);
        }

        private void EnsureMutable()
        {
            if (Sealed)
            {
                throw new InvalidOperationException("Capture already submitted.");
            }
        }
    }

    public sealed class PointSummary
    {
        public SavePoint Point { get; }
        public string Text { get; }

        internal PointSummary(SavePoint point, string text)
        {
            Point = point;
            Text = text;
        }
    }
}
