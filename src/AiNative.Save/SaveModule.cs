using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace AiNative.Save
{
    public enum SaveScope { Point, Shared, Preference }

    public abstract class SaveModule
    {
        public string Id { get; }
        public int Version { get; }
        public SaveScope Scope { get; }

        private protected SaveModule(string id, int version, SaveScope scope)
        {
            Id = SaveId.Check(id);
            Version = version > 0 ? version : throw new ArgumentOutOfRangeException(nameof(version));
            Scope = scope;
        }

        public abstract void Validate(SaveBlock block);

        public string Key(SavePoint point) => Scope switch
        {
            SaveScope.Shared => "shared/" + Id,
            SaveScope.Preference => "preference/" + Id,
            _ => point.Prefix + Id
        };
    }

    public sealed class SaveModule<T> : SaveModule
    {
        private readonly Func<T, byte[]> _encode;
        private readonly Func<byte[], T> _decode;
        private readonly Predicate<T> _valid;

        public SaveModule(string id, int version, SaveScope scope, Func<T, byte[]> encode,
            Func<byte[], T> decode, Predicate<T> valid) : base(id, version, scope)
        {
            _encode = encode;
            _decode = decode;
            _valid = valid;
        }

        public SaveBlock Encode(T value)
        {
            Check(value);
            return new SaveBlock(Version, _encode(value));
        }

        public T Decode(SaveBlock block)
        {
            if (block.Version != Version)
            {
                throw new InvalidOperationException("Migration required: " + Id);
            }
            T value = _decode(block.CopyBytes());
            Check(value);
            return value;
        }

        public override void Validate(SaveBlock block) => Decode(block);

        private void Check(T value)
        {
            if (value is null || !_valid(value))
            {
                throw new ArgumentException("Invalid save module: " + Id);
            }
        }

        private static readonly JsonSerializerOptions Options = new JsonSerializerOptions { IncludeFields = true };

        public static SaveModule<T> Json(string id, int version, SaveScope scope, Predicate<T> valid) =>
            new SaveModule<T>(id, version, scope, x => JsonSerializer.SerializeToUtf8Bytes(x, Options),
                bytes => JsonSerializer.Deserialize<T>(bytes, Options) ?? throw new JsonException(id), valid);
    }

    public sealed class SaveRegistry
    {
        private readonly Dictionary<string, SaveModule> _modules = new Dictionary<string, SaveModule>();

        public int StructureVersion { get; }

        public SaveRegistry(params SaveModule[] modules) : this(1, modules) { }

        private readonly Predicate<ProfileImage>? _validate;

        public SaveRegistry(int structureVersion, params SaveModule[] modules) : this(structureVersion, null, modules) { }

        public SaveRegistry(int structureVersion, Predicate<ProfileImage>? validate, params SaveModule[] modules)
        {
            _validate = validate;
            StructureVersion = structureVersion > 0 ? structureVersion : throw new ArgumentOutOfRangeException(nameof(structureVersion));
            foreach (SaveModule module in modules)
            {
                _modules.Add(module.Id, module);
            }
        }

        public IEnumerable<SaveModule> Modules => _modules.Values;

        // Admission covers the whole profile. A client that cannot interpret a newer
        // point must not update shared progress through a different, older point.
        public bool CanOpen(ProfileImage image)
        {
            return AcceptsBlocks(image.Blocks);
        }

        public bool HasCurrentProfileStructure(ProfileImage image) => ProfileVersion(image.Blocks) == StructureVersion;

        internal int ProfileVersion(IReadOnlyDictionary<string, SaveBlock> blocks)
        {
            if (blocks.TryGetValue("@schema", out var schema))
            { return schema.Version; }
            // Older clients could create an empty profile and rename it before the first save.
            return blocks.Keys.All(k => k == "@display") ? StructureVersion : 1;
        }

        internal static bool IsProfileData(string key) => key.StartsWith("shared/", StringComparison.Ordinal) ||
            key.StartsWith("preference/", StringComparison.Ordinal);

        internal bool AcceptsBlocks(IReadOnlyDictionary<string, SaveBlock> blocks)
        {
            foreach (var pair in blocks)
            {
                string key = pair.Key;
                if (key == "@schema" || key.EndsWith("/@structure", StringComparison.Ordinal))
                {
                    if (pair.Value.Version > StructureVersion)
                    { return false; }
                    continue;
                }
                if (key.StartsWith("@", StringComparison.Ordinal) || key.IndexOf("/@", StringComparison.Ordinal) >= 0)
                {
                    if (pair.Value.Version != 1)
                    { return false; }
                    continue;
                }
                bool profile = IsProfileData(key);
                if (!profile && !key.StartsWith("points/", StringComparison.Ordinal) &&
                    !key.StartsWith("trash/", StringComparison.Ordinal))
                { continue; }
                int separator = key.LastIndexOf('/') + 1;
                string name = key.Substring(separator);
                SaveScope scope = !profile ? SaveScope.Point :
                    key.StartsWith("shared/", StringComparison.Ordinal) ? SaveScope.Shared : SaveScope.Preference;
                if (_modules.TryGetValue(name, out var module) && module.Scope == scope)
                {
                    if (pair.Value.Version > module.Version)
                    { return false; }
                    continue;
                }
                // Each point (including a recycled one) can still be at a previous version.
                string versionKey = profile ? "@schema" : key.Substring(0, separator) + "@structure";
                int version = blocks.TryGetValue(versionKey, out var versionBlock) ? versionBlock.Version : 1;
                if (version >= StructureVersion)
                { return false; }
            }
            return true;
        }

        public bool ValidSubmission(ProfileImage image)
        {
            if (!CanOpen(image))
            { return false; }
            try
            { return _validate == null || _validate(image); }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException or
                KeyNotFoundException or JsonException or FormatException or OverflowException)
            { return false; }
        }

        internal bool SameModules(SaveRegistry registry)
        {
            if (_validate != registry._validate || StructureVersion != registry.StructureVersion || _modules.Count != registry._modules.Count)
            {
                return false;
            }
            foreach (var item in _modules)
            {
                if (!registry._modules.TryGetValue(item.Key, out var module) || module != item.Value)
                {
                    return false;
                }
            }
            return true;
        }

        public void Require(SaveModule module)
        {
            if (!_modules.TryGetValue(module.Id, out SaveModule registered) || registered != module)
            {
                throw new ArgumentException("Unregistered module: " + module.Id);
            }
        }
    }
}
