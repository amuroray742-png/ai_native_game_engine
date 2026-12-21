using System;
using System.IO;
using System.Linq;
using System.Text;
using UnityEditor;
using UnityEditor.Build.Player;
using UnityEngine;

// 仅复制到隔离工程的 Editor 目录。对同一份源码编译两种 Player，不依赖宿主机器的图形设备。
public static class DemoPlayerAudit
{
    public static void Verify()
    {
        string demo = Directory.GetParent(Application.dataPath).Name;
        Check(demo, false);
        Check(demo, true);
    }

    private static void Check(string demo, bool acceptance)
    {
        BuildTarget target = EditorUserBuildSettings.activeBuildTarget;
        var settings = new ScriptCompilationSettings
        {
            target = target,
            group = BuildPipeline.GetBuildTargetGroup(target),
            extraScriptingDefines = acceptance ? new[] { "AINATIVE_ACCEPTANCE" } : Array.Empty<string>()
        };
        string output = Path.GetFullPath("Library/DemoPlayerAudit/" + (acceptance ? "Acceptance" : "Release"));
        Directory.CreateDirectory(output);
        var assemblies = PlayerBuildInterface.CompilePlayerScripts(settings, output).assemblies.Select(Path.GetFileName).ToArray();
        if (!assemblies.Contains(demo + ".dll") ||
            assemblies.Contains("UIDemo.Acceptance.dll") != (demo == "UIDemo" && acceptance) ||
            assemblies.Any(name => name.EndsWith(".Editor.dll", StringComparison.Ordinal) ||
                name.EndsWith("Tests.dll", StringComparison.Ordinal) || name == "AiNative.UnityCore.TestSupport.dll"))
        {
            throw new InvalidOperationException($"Unexpected {demo} Player assemblies, acceptance={acceptance}.");
        }
        byte[] assembly = File.ReadAllBytes(Path.Combine(output, demo + ".dll"));
        string[] arguments = demo == "UIDemo"
            ? new[] { "-uiSmoke", "-uiNativeResult", "-uiResult" }
            : new[] { "-assetsSmoke", "-assetsFailAt", "-assetsResult", "-assetsShaderProbe", "-assetsDestroyAfterFirstLoad", "-variantResult" };
        foreach (string argument in arguments)
        {
            if ((assembly.AsSpan().IndexOf(Encoding.Unicode.GetBytes(argument)) >= 0) != acceptance)
            {
                throw new InvalidOperationException($"Unexpected argument {argument}, acceptance={acceptance}.");
            }
        }
        Debug.Log($"DEMO_AUDIT_OK {demo} {target} acceptance={acceptance}");
    }
}
