#nullable enable
using System;
using AiNative.UnityCore.Assets.Editor;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;

// 只在两个 Player 都已构建的隔离副本中，给双渲染器实录制作独立对照包。
public static class AssetsMetalRecording
{
    public static void Build()
    {
        var recording = AssetDatabase.LoadAssetAtPath<ShaderVariantCollection>("Assets/MetalRecording.shadervariants");
        var probe = AssetDatabase.LoadAssetAtPath<GameObject>("Assets/Rendering/ShaderProbe.prefab");
        var plus = AssetDatabase.LoadAssetAtPath<RenderPipelineAsset>("Assets/Rendering/ForwardPlus.asset");
        if (recording == null || recording.variantCount <= 0 || probe == null || plus == null)
        {
            throw new InvalidOperationException("Missing AssetsDemo recording, probe or Forward+ pipeline.");
        }
        CheckProbeVariants(recording);
        int variants = recording.variantCount;
        int active = QualitySettings.GetQualityLevel();
        if (QualitySettings.names.Length < 2)
        {
            throw new InvalidOperationException("Two quality levels are required for the dual-renderer recording.");
        }
        int other = active == 0 ? 1 : 0;
        var original = QualitySettings.GetRenderPipelineAssetAt(other);
        var groups = ScriptableObject.CreateInstance<AssetGroups>();
        try
        {
            // 保留当前 Forward。URP 根据构建目标可用的质量档决定要保留的变体。
            QualitySettings.SetQualityLevel(other, false);
            QualitySettings.renderPipeline = plus;
            QualitySettings.SetQualityLevel(active, false);
            groups.BuildBackend = AssetBuildBackend.ScriptableBuildPipeline;
            groups.Groups = new[] { new ResourceGroup
            {
                Id = "Probe",
                Assets = new[] { new ResourceAddress { Asset = probe }, new ResourceAddress { Asset = recording } }
            } };
            AssetBuilder.Build(groups, "TestResults/MetalRecording",
                new AssetBuildOptions { Target = BuildTarget.StandaloneOSX, UseCache = false });
            Debug.Log($"METAL_RECORDING variants={variants}");
        }
        finally
        {
            QualitySettings.SetQualityLevel(other, false);
            QualitySettings.renderPipeline = original;
            QualitySettings.SetQualityLevel(active, false);
            UnityEngine.Object.DestroyImmediate(groups);
        }
    }

    private static void CheckProbeVariants(ShaderVariantCollection recording)
    {
        // 与本示例实录帧的材质、灯光和运行时关键字一致，防止误用部署包的双变体集合。
        var lit = AssetDatabase.LoadAssetAtPath<Material>("Assets/Rendering/Lit.mat").shader;
        var graph = AssetDatabase.LoadAssetAtPath<Material>("Assets/Rendering/GraphEmission.mat").shader;
        var green = new ShaderVariantCollection.ShaderVariant(Shader.Find("AI Native/Keyword Probe"),
            PassType.ScriptableRenderPipelineDefaultUnlit, "PROBE_GREEN");
        if (!recording.Contains(green)) { throw new InvalidOperationException("Missing recorded PROBE_GREEN."); }
        foreach (string lighting in new[] { "_ADDITIONAL_LIGHTS", "_CLUSTER_LIGHT_LOOP" })
        {
            var forward = new ShaderVariantCollection.ShaderVariant(lit, PassType.ScriptableRenderPipeline,
                "REFLECTION_PROBE_ROTATION", lighting, "_ADDITIONAL_LIGHT_SHADOWS", "_MAIN_LIGHT_SHADOWS");
            var emission = new ShaderVariantCollection.ShaderVariant(graph, PassType.ScriptableRenderPipeline,
                "REFLECTION_PROBE_ROTATION", lighting, "_ADDITIONAL_LIGHT_SHADOWS", "_MAIN_LIGHT_SHADOWS", "_EMISSION");
            if (!recording.Contains(forward) || !recording.Contains(emission))
            {
                throw new InvalidOperationException("Missing recorded Lit or Graph variants for " + lighting);
            }
        }
    }
}
