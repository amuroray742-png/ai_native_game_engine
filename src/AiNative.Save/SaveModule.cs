using System;
using System.Collections.Generic;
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

        public SaveRegistry(int structureVersion, params SaveModule[] modules)
        {
            StructureVersion = structureVersion > 0 ? structureVersion : throw new ArgumentOutOfRangeException(nameof(structureVersion));
            foreach (SaveModule module in modules)
            {
                _modules.Add(module.Id, module);
            }
        }

        public IEnumerable<SaveModule> Modules => _modules.Values;

        public void Require(SaveModule module)
        {
            if (!_modules.TryGetValue(module.Id, out SaveModule registered) || registered != module)
            {
                throw new ArgumentException("Unregistered module: " + module.Id);
            }
        }
    }
}
