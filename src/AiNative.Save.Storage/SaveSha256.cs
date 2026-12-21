using System;
using System.Buffers;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace AiNative.Save.Storage
{
    internal static class SaveSha256
    {
        // macOS IL2CPP 的 SHA256.Create() 使用 SHA256Managed。这里调用系统自带的 CommonCrypto。
        private static readonly bool UseCommonCrypto = RuntimeInformation.IsOSPlatform(OSPlatform.OSX);

        private static string Hex(byte[] digest) => BitConverter.ToString(digest).Replace("-", "");

        private static bool BindingFailed(Exception error) =>
            error is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException;

        internal static string Compute(byte[] data, int count)
        {
            if ((uint)count > (uint)data.Length)
            { throw new ArgumentOutOfRangeException(nameof(count)); }
            if (UseCommonCrypto)
            {
                try
                { return Hex(MacDigest(data, count)); }
                catch (Exception error) when (BindingFailed(error))
                { throw new IOException("Cannot load CommonCrypto.", error); }
            }
            using SHA256 sha = SHA256.Create();
            return Hex(sha.ComputeHash(data, 0, count));
        }

        internal static string Compute(Stream stream)
        {
            if (UseCommonCrypto)
            {
                try
                { return Hex(MacDigest(stream)); }
                catch (Exception error) when (BindingFailed(error))
                { throw new IOException("Cannot load CommonCrypto.", error); }
            }
            using SHA256 sha = SHA256.Create();
            return Hex(sha.ComputeHash(stream));
        }

        private const string Library = "/usr/lib/libSystem.B.dylib";

        [DllImport(Library)]
        private static extern IntPtr CC_SHA256(byte[] data, uint length, [Out] byte[] digest);

        [DllImport(Library)]
        private static extern int CC_SHA256_Init([Out] uint[] context);

        [DllImport(Library)]
        private static extern int CC_SHA256_Update([In, Out] uint[] context, byte[] data, uint length);

        [DllImport(Library)]
        private static extern int CC_SHA256_Final([Out] byte[] digest, [In, Out] uint[] context);

        private static byte[] MacDigest(byte[] data, int count)
        {
            var digest = new byte[32];
            if (CC_SHA256(data, (uint)count, digest) == IntPtr.Zero)
            { throw new IOException("CC_SHA256 failed."); }
            return digest;
        }

        private static byte[] MacDigest(Stream stream)
        {
            // CommonDigest.h defines CC_SHA256_CTX as count[2], hash[8], wbuf[16] of CC_LONG.
            var context = new uint[2 + 8 + 16];
            if (CC_SHA256_Init(context) != 1)
            { throw new IOException("CC_SHA256_Init failed."); }
            byte[] buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
            try
            {
                int count;
                while ((count = stream.Read(buffer, 0, buffer.Length)) != 0)
                {
                    if (CC_SHA256_Update(context, buffer, (uint)count) != 1)
                    { throw new IOException("CC_SHA256_Update failed."); }
                }
            }
            finally
            { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
            var digest = new byte[32];
            if (CC_SHA256_Final(digest, context) != 1)
            { throw new IOException("CC_SHA256_Final failed."); }
            return digest;
        }
    }
}
