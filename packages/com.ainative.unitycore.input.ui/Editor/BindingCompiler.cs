using System;
using System.Diagnostics;
using System.IO;
using AiNative.Input;
using UnityEngine;

namespace AiNative.UnityCore.Input.UI.Editor
{
    [Serializable]
    internal sealed class BindingChange
    {
        public string bindingId, control;
    }

    [Serializable]
    internal sealed class BindingRequest
    {
        public BindingChange[] changes;
    }

    [Serializable]
    internal sealed class BindingPlan
    {
        [Serializable]
        public sealed class Entry
        {
            public string bindingId = "", action = "", previous = "", control = "", cell = "";
        }

        public string source = "", version = "", token = "", table = "", field = "";
        public Entry[] changes = Array.Empty<Entry>();
        [NonSerialized] public string Json;
        public InputDocument Document => JsonUtility.FromJson<InputDocument>(Json);
    }

    internal static class BindingCompiler
    {
        private static string Quote(string path)
        {
            if (path.IndexOf('"') >= 0) { throw new ArgumentException("Invalid path"); }
            return "\"" + path + "\"";
        }

        internal static void Install(string target, string original, string updated, Action activate)
        {
            string temporary = target + "." + Guid.NewGuid().ToString("N") + "~";
            string backup = temporary + ".bak~";
            try
            {
                File.WriteAllText(temporary, updated);
                if (File.ReadAllText(target) != original) { throw new IOException("Resources 已改变"); }
                File.Replace(temporary, target, backup);
                try
                {
                    if (File.ReadAllText(backup) != original) { throw new IOException("Resources 已改变"); }
                    activate();
                }
                catch
                {
                    if (File.ReadAllText(target) != updated)
                    { throw new IOException("Resources 已改变，保留原文件 " + backup); }
                    File.Replace(backup, target, null);
                    throw;
                }
                File.Delete(backup);
            }
            finally { File.Delete(temporary); }
        }

        // 与项目准备脚本共用已构建的工具。等待一次短命令结束，避免确认期间切换玩家、退出 Play 或热重载。
        internal static BindingPlan Run(string root, string input, BindingRequest request, string token = null)
        {
            string tool = Path.Combine(root, "src/AiNative.Input.Tool/bin/Release/net10.0/AiNative.Input.Tool.dll");
            if (!File.Exists(tool)) { throw new FileNotFoundException("请先构建 Release 输入工具 " + tool); }
            string temp = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))).FullName;
            try
            {
                string edits = Path.Combine(temp, "changes.json");
                string output = Path.Combine(temp, "out");
                File.WriteAllText(edits, JsonUtility.ToJson(request));
                string args = $"{Quote(tool)} {Quote(input)} {Quote(output)} --changes {Quote(edits)}";
                if (token != null) { args += " --apply " + Quote(token); }
                const string mac = "/usr/local/share/dotnet/dotnet";
                var info = new ProcessStartInfo(File.Exists(mac) ? mac : "dotnet", args)
                {
                    WorkingDirectory = root, UseShellExecute = false, CreateNoWindow = true,
                    RedirectStandardOutput = true, RedirectStandardError = true
                };
                using var process = Process.Start(info);
                var stdout = process.StandardOutput.ReadToEndAsync();
                var stderr = process.StandardError.ReadToEndAsync();
                process.WaitForExit();
                if (process.ExitCode != 0) { throw new InvalidOperationException(stdout.Result + stderr.Result); }
                var plan = JsonUtility.FromJson<BindingPlan>(File.ReadAllText(Path.Combine(output, "plan.json")));
                plan.Json = File.ReadAllText(Path.Combine(output, "Input.json"));
                return plan;
            }
            finally { Directory.Delete(temp, true); }
        }
    }
}
