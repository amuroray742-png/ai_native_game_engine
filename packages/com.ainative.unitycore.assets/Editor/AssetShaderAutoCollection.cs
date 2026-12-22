using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;

namespace AiNative.UnityCore.Assets.Editor
{
    [Serializable]
    public sealed class AssetShaderGenerationReport
    {
        public int FormatVersion = 1;
        public string UnityVersion = Application.unityVersion;
        public int MaterialVariants;
        public int RecordedVariants;
        public int RejectedRecordedVariants;
        public int ManualVariants;
        public int MaterialCompletions;
        public int RecordedCompletions;
        public int Duplicates;
        public int Variants;
        public string[] Notes;
    }

    // 只在 Editor 生成收集结果，无需依赖 URP，也不创建着色器剥离白名单。
    public static class AssetShaderAutoCollection
    {
        public static ShaderVariantCollection Generate(AssetGroups groups, string assetPath)
        {
            if (groups == null || groups.Shaders == null)
            {
                throw new ArgumentException("Assign Shader Settings to the resource groups first.");
            }
            ValidateNewPath(assetPath);
            AssetShaderBuildSession.Validate(groups.Shaders);
            var contexts = groups.Shaders.KeywordContexts;
            if (contexts.Any(x => x == null || x.Shader == null || x.Keywords == null))
            {
                throw new AssetException("InvalidShaderContext", "Each keyword context needs a shader and a keyword list.");
            }
            var targets = contexts.ToLookup(x => (x.Shader, x.PassType), x => Normalize(x.Keywords));
            var notes = new List<string>();
            var report = new AssetShaderGenerationReport();
            var collection = new ShaderVariantCollection();
            void Collect(ShaderVariantCollection.ShaderVariant variant, string source, bool recorded = false, bool required = false)
            {
                CheckExclusions(variant, groups.Shaders);
                foreach (var completed in Complete(variant, targets[(variant.shader, variant.passType)], required))
                {
                    if (completed.keywords.Length != variant.keywords.Length)
                    {
                        CheckExclusions(completed, groups.Shaders);
                        if (recorded) { report.RecordedCompletions++; }
                        else { report.MaterialCompletions++; }
                        notes.Add("Completed " + source + " " + variant.shader.name + "/" + variant.passType + ": [" +
                            string.Join(" ", variant.keywords) + "] -> [" + string.Join(" ", completed.keywords) + "]");
                    }
                    Add(collection, completed, report);
                }
            }
            bool writingReport = false;
            try
            {
                var plan = AssetBuildPlan.Create(groups);
                foreach (string path in plan.Owners.Keys.OrderBy(x => x, StringComparer.Ordinal))
                {
                    if (AssetDatabase.GetMainAssetTypeAtPath(path) == typeof(SceneAsset)) { continue; }
                    foreach (var material in AssetDatabase.LoadAllAssetsAtPath(path).OfType<Material>())
                    {
                        int accepted = 0;
                        string[] keywords = Normalize(material.shaderKeywords);
                        // SVC 的原生构造函数会对实际着色器校验 PassType。
                        // 枚举有限的 PassType 即可验证，无需根据 URP 着色器名称或 LightMode 推测。
                        foreach (PassType pass in Enum.GetValues(typeof(PassType)))
                        {
                            ShaderVariantCollection.ShaderVariant variant;
                            try { variant = new ShaderVariantCollection.ShaderVariant(material.shader, pass, keywords); }
                            catch (ArgumentException) { continue; }
                            Collect(variant, "material " + path + "/" + material.name);
                            report.MaterialVariants++;
                            accepted++;
                        }
                        if (accepted == 0) { notes.Add("No valid static variant: " + path + "/" + material.name); }
                    }
                }
                foreach (var recording in groups.Shaders.RuntimeCollections)
                {
                    if (recording == null) { throw new ArgumentException("Runtime Collections contains a missing collection."); }
                    foreach (var variant in Read(recording))
                    {
                        report.RecordedVariants++;
                        ShaderVariantCollection.ShaderVariant validated;
                        try { validated = new ShaderVariantCollection.ShaderVariant(variant.shader, variant.passType, variant.keywords); }
                        catch (ArgumentException error)
                        {
                            report.RejectedRecordedVariants++;
                            notes.Add("Rejected recording " + AssetDatabase.GetAssetPath(recording) + ": " + variant.shader.name +
                                "/" + variant.passType + "/" + string.Join(" ", variant.keywords) + ": " + error.Message);
                            continue;
                        }
                        Collect(validated, "recording " + AssetDatabase.GetAssetPath(recording), recorded: true);
                    }
                }
                foreach (var declaration in groups.Shaders.RequiredVariants)
                {
                    Collect(new ShaderVariantCollection.ShaderVariant(declaration.Shader,
                        declaration.PassType, Normalize(declaration.Keywords)), "requirement", required: true);
                    report.ManualVariants++;
                }
                report.Variants = collection.variantCount;
                notes.Add("Static material combinations are candidates, not proof of runtime coverage. Record each renderer/quality configuration you use.");
                notes.Add("Recordings include all Editor rendering since Begin, including Scene view and shaders outside the resource groups.");
                notes.Add("SVC stores PassType, not PassName; variants with identical shader/type/keywords are merged.");
                report.Notes = notes.Distinct(StringComparer.Ordinal).ToArray();
                AssetDatabase.CreateAsset(collection, assetPath);
                AssetDatabase.SaveAssetIfDirty(collection);
                writingReport = true;
                File.WriteAllText(assetPath + ".generation.json", JsonUtility.ToJson(report, true));
                AssetDatabase.ImportAsset(assetPath + ".generation.json");
                Debug.Log("Generated " + collection.variantCount + " shader variants; rejected recorded combinations: " +
                    report.RejectedRecordedVariants + ". See " + assetPath + ".generation.json");
                return collection;
            }
            catch
            {
                if (writingReport)
                {
                    string reportPath = assetPath + ".generation.json";
                    if (!AssetDatabase.DeleteAsset(reportPath)) { File.Delete(reportPath); }
                }
                if (AssetDatabase.GetAssetPath(collection) == assetPath) { AssetDatabase.DeleteAsset(assetPath); }
                else { UnityEngine.Object.DestroyImmediate(collection); }
                throw;
            }
        }

        internal static void ValidateNewPath(string path)
        {
            if (string.IsNullOrEmpty(path) || !path.StartsWith("Assets/", StringComparison.Ordinal) ||
                path.Contains("..") || path.Contains('\\') || !path.EndsWith(".shadervariants", StringComparison.Ordinal))
            {
                throw new ArgumentException("Choose a new Assets/*.shadervariants path.");
            }
            if (new[] { path, path + ".meta", path + ".generation.json", path + ".generation.json.meta" }.Any(x => File.Exists(x) || Directory.Exists(x)))
            {
                throw new IOException("Output already exists; choose a new path: " + path);
            }
        }

        private static string[] Normalize(IEnumerable<string> keywords)
            => keywords.Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToArray();

        private static IEnumerable<ShaderVariantCollection.ShaderVariant> Complete(
            ShaderVariantCollection.ShaderVariant variant, IEnumerable<string[]> targets, bool required)
        {
            if (!targets.Any())
            {
                yield return variant;
                yield break;
            }
            // 仅补齐显式声明的管线关键字。已有管线关键字必须属于同一组，
            // 例如不能把 Forward 的附加灯光和 Forward+ 的灯光循环拼在一起。
            var active = variant.keywords.Intersect(targets.SelectMany(x => x)).ToArray();
            bool matched = false;
            foreach (var target in targets)
            {
                if (active.Except(target).Any() || (required && active.Length != target.Length)) { continue; }
                matched = true;
                if (active.Length == target.Length)
                {
                    yield return variant;
                    continue;
                }
                yield return new ShaderVariantCollection.ShaderVariant(variant.shader, variant.passType,
                    Normalize(variant.keywords.Concat(target)));
            }
            if (!matched)
            {
                throw new AssetException("ShaderContextConflict", "No compatible keyword context for " +
                    variant.shader.name + "/" + variant.passType + " [" + string.Join(" ", variant.keywords) + "]");
            }
        }

        private static void CheckExclusions(ShaderVariantCollection.ShaderVariant variant, AssetShaderSettings settings)
        {
            // 指名规则可能只移除同一 SVC 条目下的多个 Pass 之一。
            // 这种冲突无法用条目粒度表达，因此明确拒绝。
            foreach (var rule in settings.Exclusions)
            {
                if (AssetShaderBuildSession.Matches(rule, variant.shader, variant.passType, rule.PassName, variant.keywords))
                {
                    throw new AssetException("CollectedShaderExcluded", "Collected variant conflicts with exclusion: " +
                        variant.shader.name + "/" + variant.passType + "/" + string.Join(" ", variant.keywords));
                }
            }
        }

        private static void Add(ShaderVariantCollection collection, ShaderVariantCollection.ShaderVariant variant,
            AssetShaderGenerationReport report)
        {
            if (collection.Contains(variant)) { report.Duplicates++; }
            else if (!collection.Add(variant))
            {
                throw new AssetException("ShaderVariantAddFailed", "Unity refused a validated variant: " + variant.shader.name);
            }
        }

        internal static IEnumerable<ShaderVariantCollection.ShaderVariant> Read(ShaderVariantCollection collection)
        {
            // SVC 没有公开的枚举接口。这里按 Unity Inspector 使用的序列化结构读取。
            using var serialized = new SerializedObject(collection);
            var shaders = serialized.FindProperty("m_Shaders");
            if (shaders == null || !shaders.isArray) { throw new NotSupportedException("Unsupported ShaderVariantCollection serialization in " + Application.unityVersion); }
            for (int i = 0; i < shaders.arraySize; i++)
            {
                var entry = shaders.GetArrayElementAtIndex(i);
                var shader = entry.FindPropertyRelative("first").objectReferenceValue as Shader;
                if (shader == null) { throw new ArgumentException("Recording contains a missing Shader: " + collection.name); }
                var variants = entry.FindPropertyRelative("second.variants");
                for (int j = 0; j < variants.arraySize; j++)
                {
                    var variant = variants.GetArrayElementAtIndex(j);
                    yield return new ShaderVariantCollection.ShaderVariant
                    {
                        shader = shader,
                        passType = (PassType)variant.FindPropertyRelative("passType").intValue,
                        keywords = Normalize(variant.FindPropertyRelative("keywords").stringValue.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries))
                    };
                }
            }
        }
    }
}
