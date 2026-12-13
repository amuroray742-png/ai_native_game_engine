using System;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using AiNative.Physics.Jolt;

internal static class GamePhysicsLoader
{
    private static readonly Lazy<IntPtr> Library = new(() => NativeLibrary.Load(Path.Combine(
        AppContext.BaseDirectory, LibraryName())));

    private static string LibraryName()
    {
        if (OperatingSystem.IsMacOS()) { return "libainative_jolt.dylib"; }
        if (OperatingSystem.IsWindows()) { return "ainative_jolt.dll"; }
        return "libainative_jolt.so";
    }

    [ModuleInitializer]
    internal static void Register()
    {
        NativeLibrary.SetDllImportResolver(typeof(JoltWorldFactory).Assembly,
            (name, assembly, path) => name == "ainative_jolt" ? Library.Value : IntPtr.Zero);
    }
}
