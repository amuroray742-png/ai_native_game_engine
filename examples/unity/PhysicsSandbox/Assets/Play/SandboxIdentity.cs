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
    internal static class SandboxIdentity
    {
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
        internal static HostEnvironment Read(IGameModule module)
        {
            _ = JoltWorldFactory.ActiveWorldCount;
            string path = LoadedBridge();
            byte[] manifest = File.ReadAllBytes(Path.Combine(Application.streamingAssetsPath, "native-build.json"));
            string binaryHash = JsonData.Hash(File.ReadAllBytes(path));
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
                    // AOT assemblies have no file location. The generated code and metadata are
                    // the executable identity used for strict Player restore in this backend.
#if UNITY_STANDALONE_OSX
                    writer.WriteString("GameAssembly.dylib", JsonData.Hash(File.ReadAllBytes(Path.Combine(
                        Application.dataPath, "Frameworks", "GameAssembly.dylib"))));
                    string dataDirectory = Path.Combine(Application.dataPath, "Resources", "Data");
#else
                    string playerDirectory = Path.GetDirectoryName(Application.dataPath);
                    writer.WriteString("GameAssembly.dll", JsonData.Hash(File.ReadAllBytes(Path.Combine(playerDirectory, "GameAssembly.dll"))));
                    string dataDirectory = Application.dataPath;
#endif
                    writer.WriteString("global-metadata.dat", JsonData.Hash(File.ReadAllBytes(
                        Path.Combine(dataDirectory, "il2cpp_data", "Metadata", "global-metadata.dat"))));
#else
                    foreach (var assembly in assemblies.Distinct())
                    {
                        writer.WriteString(assembly.GetName().Name, JsonData.Hash(File.ReadAllBytes(assembly.Location)));
                    }
#endif
                    writer.WriteString(Path.GetFileName(path), binaryHash);
                    writer.WriteString("ainative_jolt.build", JsonData.Hash(manifest));
                    writer.WriteEndObject();
                }));
        }
    }
}
