using System;
using System.IO;
using System.Linq;
using System.Text;
using UnityEditor;
using UnityEditor.Build.Player;
using UnityEngine;

namespace AiNative.Examples.GridGame.Play.Editor
{
    public static class GridPlayerAudit
    {
        public static void Verify()
        {
            Check(false);
            Check(true);
        }

        private static void Check(bool acceptance)
        {
            var target = EditorUserBuildSettings.activeBuildTarget;
            var settings = new ScriptCompilationSettings
            {
                target = target,
                group = BuildPipeline.GetBuildTargetGroup(target),
                extraScriptingDefines = acceptance ? new[] { "AINATIVE_ACCEPTANCE" } : Array.Empty<string>()
            };
            string output = Path.GetFullPath("Library/GridPlayerAudit/" + (acceptance ? "Acceptance" : "Release"));
            Directory.CreateDirectory(output);
            var result = PlayerBuildInterface.CompilePlayerScripts(settings, output);
            var names = result.assemblies.Select(Path.GetFileName).ToArray();
            if (names.Contains("AiNative.Unity.Multiplayer.Acceptance.dll") != acceptance)
            { throw new InvalidOperationException($"Unexpected multiplayer acceptance assembly: acceptance={acceptance}"); }
            if (!names.Contains("GridGame.Play.dll") || names.Contains("GridGame.PlayTests.dll") ||
                names.Contains("AiNative.UnityCore.TestSupport.dll") || names.Contains("AiNative.Save.Tools.dll"))
            {
                throw new InvalidOperationException("Unexpected GridGame Player assembly set.");
            }
            var bytes = File.ReadAllBytes(Path.Combine(output, "GridGame.Play.dll"));
            bool Has(string text) => bytes.AsSpan().IndexOf(Encoding.Unicode.GetBytes(text)) >= 0;
            if (Has("-runTests") || Has("grid-game-tests") || Has("-languageProbe") != acceptance ||
                Has("-playerSmokeResult") != acceptance || Has("grid-game-acceptance") != acceptance ||
                Has("GridGame.Acceptance") != acceptance)
            {
                throw new InvalidOperationException($"Grid profile isolation failed: acceptance={acceptance}, tests={Has("-runTests")}, language={Has("-languageProbe")}");
            }
            Debug.Log($"Grid profile isolation verified: {target}, acceptance={acceptance}");
        }
    }
}
