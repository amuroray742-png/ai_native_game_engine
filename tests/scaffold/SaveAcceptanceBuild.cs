using System;
using System.IO;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;

public static class SaveAcceptanceBuild
{
    public static void Build()
    {
        string[] args = Environment.GetCommandLineArgs();
        int index = Array.IndexOf(args, "-buildOutput");
        if (index < 0) { throw new ArgumentException("Missing -buildOutput"); }
        PlayerSettings.SetScriptingBackend(NamedBuildTarget.Standalone, ScriptingImplementation.IL2CPP);
        var options = new BuildPlayerOptions
        {
            target = BuildTarget.StandaloneWindows64,
            locationPathName = Path.GetFullPath(args[index + 1]),
            scenes = new[] { "Assets/Scenes/Main.unity" },
            extraScriptingDefines = Environment.GetEnvironmentVariable("AINATIVE_SAVE_BUILD") == "acceptance"
                ? new[] { "AINATIVE_SAVE_ACCEPTANCE" } : Array.Empty<string>()
        };
        string original = PlayerSettings.productName;
        try
        {
            string prefix = options.extraScriptingDefines.Length == 0 ? "SaveSmoke-" : "SaveProbe-";
            PlayerSettings.productName = prefix + Guid.NewGuid().ToString("N");
            BuildReport report = BuildPipeline.BuildPlayer(options);
            if (report.summary.result != BuildResult.Succeeded) { throw new InvalidOperationException("Acceptance build failed."); }
            string directory = Path.GetDirectoryName(options.locationPathName);
            File.WriteAllText(Path.Combine(directory, "product.txt"), PlayerSettings.productName);
        }
        finally
        {
            PlayerSettings.productName = original;
        }
    }
}
