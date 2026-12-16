using System;

namespace AiNative.Save
{
    public enum FieldAccess { ReadOnly, Editable, Operation, Derived, Sensitive }

    [AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct)]
    public sealed class SaveContractAttribute : Attribute
    {
        public string Id { get; }
        public int Version { get; }
        public SaveScope Scope { get; }
        public SaveContractAttribute(string id, int version, SaveScope scope)
        {
            Id = SaveId.Check(id);
            Version = version > 0 ? version : throw new ArgumentOutOfRangeException(nameof(version));
            Scope = scope;
        }
    }

    // Only explicitly annotated public properties participate in code generation.
    [AttributeUsage(AttributeTargets.Property)]
    public sealed class SaveFieldAttribute : Attribute
    {
        public string Name { get; }
        public FieldAccess Access { get; }
        public string FormerName { get; set; } = "";
        public string Description { get; set; } = "";
        public string Reference { get; set; } = "";
        public long Min { get; set; } = long.MinValue;
        public long Max { get; set; } = long.MaxValue;
        public SaveFieldAttribute(string name, FieldAccess access = FieldAccess.ReadOnly)
        {
            Name = SaveId.Check(name);
            Access = access;
        }
    }
}
