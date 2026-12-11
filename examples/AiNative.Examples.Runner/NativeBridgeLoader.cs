using System;
using System.IO;
using System.Runtime.InteropServices;
using AiNative.Physics.Jolt;

namespace AiNative.Examples.Runner
{
    internal static class NativeBridgeLoader
    {
        // DllImport 解析出的函数地址在进程存续期间持续有效。各物理世界另行管理资源。
        private static readonly Lazy<IntPtr> Library = new Lazy<IntPtr>(() => NativeLibrary.Load(Path.Combine(
            AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "ainative_jolt.dll" :
            OperatingSystem.IsMacOS() ? "libainative_jolt.dylib" : "libainative_jolt.so")));
        private static readonly Lazy<bool> Configured = new Lazy<bool>(() =>
        {
            NativeLibrary.SetDllImportResolver(typeof(JoltWorldFactory).Assembly,
                (name, _, _) => name == "ainative_jolt" ? Library.Value : IntPtr.Zero);
            return true;
        });

        internal static void Configure()
        {
            // 安装解析器时不加载原生库，因此 GridGame 和 compare 可在没有原生桥接的环境运行。
            _ = Configured.Value;
        }
    }
}
