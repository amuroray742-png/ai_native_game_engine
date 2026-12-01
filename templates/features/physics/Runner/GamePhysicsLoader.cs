using System;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using AiNative.Physics.Jolt;

internal static class GamePhysicsLoader
{
    private static readonly Lazy<IntPtr> Library = new(() => NativeLibrary.Load(Path.Combine(
        AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "ainative_jolt.dll" : "libainative_jolt.so")));

    [ModuleInitializer]
    internal static void Register()
    {
        NativeLibrary.SetDllImportResolver(typeof(JoltWorldFactory).Assembly,
            (name, assembly, path) => name == "ainative_jolt" ? Library.Value : IntPtr.Zero);
    }
}
