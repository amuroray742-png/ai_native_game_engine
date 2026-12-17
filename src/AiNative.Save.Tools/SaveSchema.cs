using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace AiNative.Save.Tools
{
    // Stored descriptions are reviewed inputs. No game objects or migration code are serialized.
    public sealed class SaveSchema
    {
        public sealed class Field
        {
            public string Name { get; set; } = "";
            public string Type { get; set; } = "";
            public string Access { get; set; } = "";
            public long Min { get; set; } = long.MinValue;
            public long Max { get; set; } = long.MaxValue;
            public string Description { get; set; } = "";
            public string Reference { get; set; } = "";
            public string FormerName { get; set; } = "";
        }

        public sealed class Module
        {
            public string Id { get; set; } = "";
            public int Version { get; set; }
            public string Scope { get; set; } = "";
            public Field[] Fields { get; set; } = Array.Empty<Field>();
        }

        public int StructureVersion { get; set; }
        public Module[] Modules { get; set; } = Array.Empty<Module>();

        public static SaveSchema Capture(SaveRegistry registry, params string[] descriptions)
        {
            var schema = new SaveSchema
            {
                StructureVersion = registry.StructureVersion,
                Modules = descriptions.Select(x => JsonSerializer.Deserialize<Module>(x) ?? throw new JsonException())
                    .OrderBy(m => m.Id, StringComparer.Ordinal).ToArray()
            };
            schema.ValidateRegistry(registry);
            return schema;
        }

        public string Snapshot() => JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true });

        private Dictionary<string, Module> Index()
        {
            if (StructureVersion < 1 || Modules.Length == 0)
            { throw new InvalidDataException("Missing structure version or modules."); }
            foreach (Module module in Modules)
            {
                if (module.Version < 1 || !Enum.GetNames(typeof(SaveScope)).Contains(module.Scope) || module.Fields.Length == 0)
                { throw new InvalidDataException(module.Id); }
                foreach (Field field in module.Fields)
                {
                    SaveId.Check(field.Name);
                    if (field.Type.Length == 0 || field.Min > field.Max ||
                        !Enum.GetNames(typeof(FieldAccess)).Contains(field.Access))
                    { throw new InvalidDataException(module.Id + "." + field.Name); }
                }
                if (module.Fields.Select(f => f.Name).Distinct().Count() != module.Fields.Length)
                { throw new InvalidDataException("Duplicate fields in " + module.Id); }
            }
            return Modules.ToDictionary(m => SaveId.Check(m.Id));
        }

        private void ValidateRegistry(SaveRegistry registry)
        {
            var modules = Index();
            if (StructureVersion != registry.StructureVersion || modules.Count != registry.Modules.Count())
            { throw new InvalidDataException("Registry and schema disagree."); }
            foreach (var module in registry.Modules)
            {
                if (!modules.TryGetValue(module.Id, out var entry) || entry.Scope != module.Scope.ToString()
                    || entry.Version != module.Version)
                { throw new InvalidDataException("Registry mismatch for " + module.Id); }
            }
        }

        public sealed class Report
        {
            public List<string> Changes { get; } = new List<string>();
            public List<string> Errors { get; } = new List<string>();
        }

        public Report Compare(string published, SaveRegistry registry, MigrationPlan plan)
        {
            ValidateRegistry(registry);
            var previous = JsonSerializer.Deserialize<SaveSchema>(published) ?? throw new JsonException();
            var old = previous.Index();
            var current = Index();
            var report = new Report();
            if (plan.TargetVersion != StructureVersion)
            {
                report.Errors.Add($"Migration target {plan.TargetVersion} does not match structure {StructureVersion}");
            }
            var changedScopes = new HashSet<string>();
            foreach (string id in old.Keys.Union(current.Keys).OrderBy(v => v, StringComparer.Ordinal))
            {
                old.TryGetValue(id, out var before);
                current.TryGetValue(id, out var after);
                if (before == null || after == null)
                {
                    changedScopes.Add((before ?? after!).Scope);
                    report.Changes.Add((before == null ? "Added module " : "Removed module ") + id);
                    continue;
                }
                if (before.Scope != after.Scope)
                {
                    changedScopes.Add(before.Scope);
                    changedScopes.Add(after.Scope);
                    report.Changes.Add($"Moved {id} from {before.Scope} to {after.Scope}");
                }
                foreach (var field in before.Fields)
                {
                    var next = after.Fields.FirstOrDefault(f => f.Name == field.Name);
                    if (next != null && next.Access != field.Access)
                    { report.Changes.Add($"Access {id}.{field.Name} from {field.Access} to {next.Access}"); }
                }
                int count = report.Changes.Count;
                CompareFields(report, before, after);
                if (after.Version < before.Version || count != report.Changes.Count && before.Version == after.Version)
                { report.Errors.Add($"Increase {id} version above {before.Version}"); }
                var registered = registry.Modules.Single(module => module.Id == id);
                for (int version = before.Version; version < after.Version; version++)
                {
                    if (!plan.HasModuleStep(registered, version))
                    { report.Errors.Add($"Missing {id} migration from {version}"); }
                }
            }
            if (previous.StructureVersion > StructureVersion || changedScopes.Count != 0 && previous.StructureVersion == StructureVersion)
            { report.Errors.Add($"Increase structure version above {previous.StructureVersion}"); }
            var scopes = previous.Modules.Concat(Modules).Select(m => m.Scope).ToArray();
            bool hasProfile = scopes.Any(scope => scope != nameof(SaveScope.Point));
            bool hasPoints = scopes.Contains(nameof(SaveScope.Point));
            bool changedProfile = false;
            bool changedPoints = false;
            for (int version = previous.StructureVersion; version < StructureVersion; version++)
            {
                changedProfile |= plan.ChangesProfile(version);
                changedPoints |= plan.ChangesPoints(version);
                if (hasProfile && !plan.HasProfileStep(version))
                { report.Errors.Add($"Missing profile migration from {version}"); }
                if (hasPoints && !plan.HasStructureStep(version))
                { report.Errors.Add($"Missing structure migration from {version}"); }
            }
            if (StructureVersion > previous.StructureVersion)
            {
                if (!changedProfile && changedScopes.Any(scope => scope != nameof(SaveScope.Point)))
                { report.Errors.Add("Changed profile modules require a profile transformation"); }
                if (!changedPoints && changedScopes.Contains(nameof(SaveScope.Point)))
                { report.Errors.Add("Changed point modules require a point transformation"); }
            }
            return report;
        }

        private static void CompareFields(Report report, Module before, Module after)
        {
            var old = before.Fields.ToDictionary(f => f.Name);
            var added = after.Fields.Where(f => !old.ContainsKey(f.Name)).ToArray();
            foreach (Field field in added)
            { report.Changes.Add($"Added {after.Id}.{field.Name} ({field.Type})"); }
            foreach (Field field in before.Fields)
            {
                string path = before.Id + "." + field.Name;
                Field? next = after.Fields.FirstOrDefault(f => f.Name == field.Name);
                if (next == null)
                {
                    report.Changes.Add("Removed " + path);
                    var hints = added.Where(f => f.FormerName == field.Name ||
                        f.FormerName.Length == 0 && f.Type == field.Type);
                    foreach (Field hint in hints)
                    { report.Changes.Add($"Possible rename {path} to {hint.Name}"); }
                    continue;
                }
                if (field.Type != next.Type)
                { report.Changes.Add($"Type {path} from {field.Type} to {next.Type}"); }
                if (field.Min != next.Min || field.Max != next.Max || field.Reference != next.Reference)
                { report.Changes.Add("Changed constraints " + path); }
            }
        }
    }
}
