using System;
using System.Collections.Generic;

namespace AiNative.Save
{
    public sealed class MigrationDraft
    {
        private readonly SavePoint _point;
        private readonly string _versionKey;
        private bool _frozen;
        private bool _profile;
        private bool _compensating;
        internal Dictionary<string, SaveBlock> Blocks { get; }
        internal bool Changed { get; private set; }
        internal int StructureVersion => Blocks.TryGetValue(_versionKey, out SaveBlock block) ? block.Version : 1;

        internal MigrationDraft(ProfileImage image, SavePoint point)
        {
            _point = point;
            _versionKey = point.Prefix + "@structure";
            Blocks = new Dictionary<string, SaveBlock>(image.Blocks);
        }

        internal void EnterProfile() => _profile = true;
        internal void EnterPoint() => _profile = false;

        private string ReadKey(SaveModule module)
        {
            if (_profile && module.Scope == SaveScope.Point)
            {
                throw new InvalidOperationException("Profile steps cannot depend on a particular point.");
            }
            return module.Key(_point);
        }

        private string WriteKey(SaveModule module)
        {
            if (!_profile && module.Scope != SaveScope.Point && !_compensating)
            {
                throw new InvalidOperationException("Use RestructureProfile or CompensateOnce for shared changes.");
            }
            return ReadKey(module);
        }

        public bool Has(SaveModule module) => Blocks.ContainsKey(ReadKey(module));

        public T Get<T>(SaveModule<T> module) => module.Decode(Blocks[ReadKey(module)]);

        public void Set<T>(SaveModule<T> module, T value) => Put(module, module.Encode(value));

        // Use the same conditional rename in a later repair step for prematurely advanced profiles.
        public void RenameProfileModule<T>(SaveModule<T> previous, SaveModule<T> current)
        {
            RequireMutable();
            if (!_profile || previous.Scope == SaveScope.Point || current.Scope == SaveScope.Point ||
                ReadKey(previous) == ReadKey(current))
            {
                throw new InvalidOperationException("Expected distinct profile keys.");
            }
            if (!Has(previous))
            { return; }
            if (Has(current))
            { throw new InvalidOperationException("Conflicting profile values: " + current.Id); }
            Set(current, Get(previous));
            Remove(previous);
        }

        public void Remove(SaveModule module)
        {
            RequireMutable();
            string key = WriteKey(module);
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
            bool previous = _compensating;
            _compensating = true;
            try
            { apply(this); }
            finally { _compensating = previous; }
            Changed = true;
            return true;
        }

        internal void Put(SaveModule module, SaveBlock block)
        {
            RequireMutable();
            string key = WriteKey(module);
            if (Blocks.TryGetValue(key, out SaveBlock old) && old.Version > block.Version)
            {
                throw new InvalidOperationException("Newer input: " + module.Id);
            }
            Blocks[key] = block;
            Changed = true;
        }

        internal void Advance(int version)
        {
            Blocks[_profile ? "@schema" : _versionKey] = new SaveBlock(version, Array.Empty<byte>());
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
