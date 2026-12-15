using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using UnityEngine;

namespace AiNative.Unity.Localization.Editor
{
    [Serializable]
    public sealed class EditorRow
    {
        public string id, table, category, usage, metadata;
        public string[] words, refs, cells, parameters;
        public bool delete;
    }

    [Serializable]
    public sealed class EditorRequest
    {
        public string op, revision, plan;
        public EditorRow[] rows;
    }

    [Serializable]
    public sealed class EditorResult
    {
        public bool ok;
        public string error, revision, source, plan, diff, catalog;
        public string[] languages, books, missingKeys;
        public EditorRow[] rows, undo;
    }

    public static class LocalizationTools
    {
        private static string GameRoot => Path.GetDirectoryName(Project);
        private static bool Standalone => File.Exists(Path.Combine(GameRoot, "game.json"));
        public static string Repository => Standalone ? Path.Combine(GameRoot, "Framework") :
            Path.GetFullPath(Path.Combine(Application.dataPath, "../../../.."));
        public static string Project => Path.GetDirectoryName(Application.dataPath);
        public static string DefaultSource => Standalone ? Path.Combine(GameRoot, "Localization") :
            Path.Combine(Repository, "examples/config", Path.GetFileName(Project), "Localization");

        public static async Task<string> Run(string repository, string script, string arguments, string input)
        {
            var start = new ProcessStartInfo
            {
                FileName = Application.platform == RuntimePlatform.WindowsEditor ? "python" : "python3",
                WorkingDirectory = repository,
                Arguments = "scripts/" + script + " " + arguments,
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true,
                StandardOutputEncoding = Encoding.UTF8
            };
            using var process = Process.Start(start);
            var output = process.StandardOutput.ReadToEndAsync();
            var errors = process.StandardError.ReadToEndAsync();
            var bytes = Encoding.UTF8.GetBytes(input);
            await process.StandardInput.BaseStream.WriteAsync(bytes, 0, bytes.Length);
            process.StandardInput.Close();
            await Task.Run(() =>
            {
                if (process.WaitForExit(90000)) { return; }
                process.Kill();
                throw new TimeoutException("Localization tool timeout");
            });
            string result = await output;
            string error = await errors;
            if (string.IsNullOrWhiteSpace(result)) { throw new InvalidOperationException(error); }
            return result;
        }

        public static string Quote(string path)
        {
            if (path.Contains("\"")) { throw new ArgumentException("Invalid path."); }
            return "\"" + path + "\"";
        }

        public static async Task<EditorResult> Send(string root, EditorRequest request)
        {
            string result = await Run(Repository, "localization_editor.py",
                "--root " + Quote(root) + " --project " + Quote(Project), JsonUtility.ToJson(request));
            var report = JsonUtility.FromJson<EditorResult>(result);
            if (!report.ok) { throw new InvalidOperationException(report.error ?? result); }
            return report;
        }
    }
}
