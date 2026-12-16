using System;
using System.Collections.Generic;

namespace AiNative.Save
{
    public sealed class MigrationDraft
    {
        private readonly SavePoint _point;
        private readonly string _versionKey;
        private bool _frozen;
        internal Dictionary<string, SaveBlock> Blocks { get; }
        internal bool Changed { get; private set; }
        internal int StructureVersion => Blocks.TryGetValue(_versionKey, out SaveBlock block) ? block.Version : 1;

        internal MigrationDraft(ProfileImage image, SavePoint point)
        {
            _point = point;
            _versionKey = point.Prefix + "@structure";
            Blocks = new Dictionary<string, SaveBlock>(image.Blocks);
        }

        public bool Has(SaveModule module) => Blocks.ContainsKey(module.Key(_point));

        public T Get<T>(SaveModule<T> module) => module.Decode(Blocks[module.Key(_point)]);

        public void Set<T>(SaveModule<T> module, T value) => Put(module, module.Encode(value));

        public void Remove(SaveModule module)
        {
            RequireMutable();
            string key = module.Key(_point);
            if (!Blocks.TryGetValue(key, out SaveBlock old) || old.Version != module.Version)
            {
                throw new InvalidOperationException("Unexpected input: " + module.Id);
            }
            Blocks.Remove(key);
            Changed = true;
        }

        public bool CompensateOnce(string rewardId, Action<MigrationDraft> apply)
        {
            RequireMutable();
            string key = "@awards/" + SaveId.Check(rewardId);
            if (Blocks.ContainsKey(key))
            {
                return false;
            }
            Blocks.Add(key, new SaveBlock(1, Array.Empty<byte>()));
            apply(this);
            Changed = true;
            return true;
        }

        internal void Put(SaveModule module, SaveBlock block)
        {
            RequireMutable();
            string key = module.Key(_point);
            if (Blocks.TryGetValue(key, out SaveBlock old) && old.Version > block.Version)
            {
                throw new InvalidOperationException("Newer input: " + module.Id);
            }
            Blocks[key] = block;
            Changed = true;
        }

        internal void Advance(int version)
        {
            Blocks[_versionKey] = new SaveBlock(version, Array.Empty<byte>());
            Changed = true;
        }

        internal void Freeze() => _frozen = true;

        private void RequireMutable()
        {
            if (_frozen)
            {
                throw new InvalidOperationException("Validation cannot modify a migration.");
            }
        }
    }
}
