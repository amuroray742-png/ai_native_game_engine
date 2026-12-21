#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using AiNative.Core;
using AiNative.Hosting;
using AiNative.Physics.Jolt;
using AiNative.Unity;
using UnityEngine;

namespace AiNative.Examples.PhysicsPlay
{
    // One cache per live match. A fresh restore always computes a new identity.
    internal sealed class SandboxIdentity
    {
        private readonly Dictionary<string, (long Length, long Written)> _files = new();
        private HostEnvironment? _environment;

        private static (long Length, long Written) Stamp(string path)
        {
            var file = new FileInfo(path);
            return (file.Length, file.LastWriteTimeUtc.Ticks);
        }

        private byte[] ReadFile(string path)
        {
            var before = Stamp(path);
            byte[] bytes = File.ReadAllBytes(path);
            if (Stamp(path) != before) { throw new IOException("Build changed during fingerprinting."); }
            _files[path] = before;
            return bytes;
        }

        internal HostEnvironment Current(IGameModule module)
        {
            if (_environment == null)
            {
                _files.Clear();
                _environment = Compute(module);
            }
            foreach (var file in _files)
            {
                if (file.Value != Stamp(file.Key))
                {
                    // A live world still executes the loaded code. Never label it with replacement files.
                    throw new InvalidDataException("Build changed during match. Reopen the game before saving.");
                }
            }
            return _environment;
        }

#if UNITY_EDITOR_OSX || UNITY_STANDALONE_OSX
        [DllImport("libSystem.B.dylib")]
        private static extern uint _dyld_image_count();
        [DllImport("libSystem.B.dylib")]
        private static extern IntPtr _dyld_get_image_name(uint index);

        private static string LoadedBridge()
        {
            for (uint i = 0; i < _dyld_image_count(); i++)
            {
                string path = Marshal.PtrToStringAnsi(_dyld_get_image_name(i));
                if (Path.GetFileName(path) == "libainative_jolt.dylib") { return path; }
            }
            throw new InvalidOperationException("Cannot identify loaded libainative_jolt.dylib.");
        }
#else
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr GetModuleHandleW(string name);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetModuleFileNameW(IntPtr module, StringBuilder path, int capacity);

        private static string LoadedBridge()
        {
            var path = new StringBuilder(32768);
            IntPtr library = GetModuleHandleW("ainative_jolt.dll");
            if (library == IntPtr.Zero || GetModuleFileNameW(library, path, path.Capacity) == 0)
            { throw new InvalidOperationException("Cannot identify loaded ainative_jolt.dll."); }
            return path.ToString();
        }
#endif
        internal static HostEnvironment Read(IGameModule module) => new SandboxIdentity().Current(module);

        private HostEnvironment Compute(IGameModule module)
        {
            _ = JoltWorldFactory.ActiveWorldCount;
            string path = LoadedBridge();
            byte[] manifest = ReadFile(Path.Combine(Application.streamingAssetsPath, "native-build.json"));
            string binaryHash = JsonData.Hash(ReadFile(path));
            if (JsonData.Parse(manifest).GetProperty("binaryHash").GetString() != binaryHash)
            {
                throw new InvalidOperationException("Loaded Jolt library differs from the build manifest.");
            }
#if !ENABLE_IL2CPP
            var assemblies = new List<Assembly> { typeof(JsonDocument).Assembly, typeof(RuntimeState).Assembly,
                typeof(IGameModule).Assembly, typeof(SandboxFrontend).Assembly, typeof(PlayHost<,>).Assembly,
                typeof(Application).Assembly, typeof(UnityEngine.UI.Button).Assembly, typeof(System.Text.Encodings.Web.JavaScriptEncoder).Assembly,
                typeof(System.IO.Pipelines.PipeReader).Assembly };
            assemblies.AddRange(module.CodeTypes.Select(t => t.Assembly));
            foreach (var dependency in typeof(JsonDocument).Assembly.GetReferencedAssemblies())
            {
                if (dependency.Name == "Microsoft.Bcl.AsyncInterfaces" || dependency.Name == "System.Runtime.CompilerServices.Unsafe")
                {
                    assemblies.Add(Assembly.Load(dependency));
                }
            }
#endif
            return new HostEnvironment("Unity " + Application.unityVersion + " / " +
#if ENABLE_IL2CPP
                "IL2CPP",
#else
                "Mono " + Environment.Version,
#endif
                Application.platform.ToString(), RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant(),
                JsonData.Write(writer =>
                {
                    writer.WriteStartObject();
#if ENABLE_IL2CPP
                    // AOT 程序集没有文件路径。此后端使用生成代码和元数据标识可执行文件，
                    // 作为 Player 严格恢复时的身份校验依据。
#if UNITY_STANDALONE_OSX
                    writer.WriteString("GameAssembly.dylib", JsonData.Hash(ReadFile(Path.Combine(
                        Application.dataPath, "Frameworks", "GameAssembly.dylib"))));
                    string dataDirectory = Path.Combine(Application.dataPath, "Resources", "Data");
#else
                    string playerDirectory = Path.GetDirectoryName(Application.dataPath);
                    writer.WriteString("GameAssembly.dll", JsonData.Hash(ReadFile(Path.Combine(playerDirectory, "GameAssembly.dll"))));
                    string dataDirectory = Application.dataPath;
#endif
                    writer.WriteString("global-metadata.dat", JsonData.Hash(ReadFile(
                        Path.Combine(dataDirectory, "il2cpp_data", "Metadata", "global-metadata.dat"))));
#else
                    foreach (var assembly in assemblies.Distinct())
                    {
                        writer.WriteString(assembly.GetName().Name, JsonData.Hash(ReadFile(assembly.Location)));
                    }
#endif
                    writer.WriteString(Path.GetFileName(path), binaryHash);
                    writer.WriteString("ainative_jolt.build", JsonData.Hash(manifest));
                    writer.WriteEndObject();
                }));
        }
    }
}
