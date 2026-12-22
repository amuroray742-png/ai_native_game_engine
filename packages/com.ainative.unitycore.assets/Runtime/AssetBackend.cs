using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Cysharp.Threading.Tasks;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace AiNative.UnityCore.Assets
{
    internal interface IAssetBackend
    {
        UniTask<AssetBundle> LoadBundleAsync(BundleEntry entry);
        void Unload(AssetBundle bundle);
        UniTask<UnityEngine.Object> LoadAsync(AssetBundle bundle, AssetEntry entry, Type type, string subAsset);
        UniTask<Scene> LoadSceneAsync(AssetEntry entry);
        UniTask UnloadSceneAsync(Scene scene);
    }

    internal sealed class BundleBackend : IAssetBackend
    {
        private readonly Dictionary<AssetBundle, double> _shaderRetention = new Dictionary<AssetBundle, double>();
        private readonly string _root;
        private readonly string _apkPath;
        internal BundleBackend(string root)
        {
            // Android 通过 jar:file:///.../base.apk!/assets 暴露 StreamingAssets。
            if (root.StartsWith("jar:file:", StringComparison.Ordinal))
            {
                int separator = root.IndexOf("!/", StringComparison.Ordinal);
                if (separator < 0) { throw new IOException("Invalid APK asset location."); }
                _apkPath = new Uri(root.Substring(4, separator - 4)).LocalPath;
                _root = root.Substring(separator + 2).TrimEnd('/');
            }
            else { _root = Path.GetFullPath(root); }
        }

        internal string ReadCatalog() => _apkPath == null ? File.ReadAllText(Path.Combine(_root, "catalog.json"))
            : Encoding.UTF8.GetString(ReadPackaged("catalog.json", null)).TrimStart('\uFEFF');

        private byte[] ReadPackaged(string name, long? expectedSize)
        {
            using var file = File.OpenRead(_apkPath);
            using var apk = new ZipArchive(file, ZipArchiveMode.Read);
            var entry = apk.GetEntry(_root + "/" + name);
            if (entry == null || (expectedSize.HasValue && entry.Length != expectedSize.Value))
            { throw new AssetException("BundleFileInvalid", "Packaged asset missing or size differs.", bundle: name, stage: "bundle"); }
            using var input = entry.Open();
            using var buffer = new MemoryStream(checked((int)entry.Length));
            input.CopyTo(buffer);
            return buffer.GetBuffer();
        }

        public async UniTask<AssetBundle> LoadBundleAsync(BundleEntry entry)
        {
            if (_apkPath != null)
            {
                var bytes = ReadPackaged(entry.Name, entry.Size);
                if (entry.Crc == 0)
                {
                    using var stream = new MemoryStream(bytes, false);
                    VerifyHash(stream, entry);
                }
                var packaged = await AssetBundle.LoadFromMemoryAsync(bytes, entry.Crc);
                if (packaged == null) { throw new AssetException("BundleLoadFailed", "Unity rejected bundle.", bundle: entry.Name, stage: "bundle"); }
                return packaged;
            }
            string path = Path.Combine(_root, entry.Name);
            if (!File.Exists(path) || new FileInfo(path).Length != entry.Size)
            {
                throw new AssetException("BundleFileInvalid", "Bundle missing or size differs.", bundle: entry.Name, stage: "bundle");
            }
            // Unity 将 CRC 为零解释为跳过校验，JSON 缺字段也会得到零。
            // 合法 CRC 也可能正好为零，此时仍需另行验证完整性。
            if (entry.Crc == 0)
            {
                using var stream = File.OpenRead(path);
                VerifyHash(stream, entry);
            }
            var bundle = await AssetBundle.LoadFromFileAsync(path, entry.Crc);
            if (bundle == null) { throw new AssetException("BundleLoadFailed", "Unity rejected bundle.", bundle: entry.Name, stage: "bundle"); }
            return bundle;
        }
        private static void VerifyHash(Stream stream, BundleEntry entry)
        {
            using var sha = SHA256.Create();
            string digest = BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "");
            if (!string.Equals(digest, entry.Sha256, StringComparison.OrdinalIgnoreCase))
            { throw new AssetException("BundleHashMismatch", "Zero-CRC bundle digest differs.", bundle: entry.Name, stage: "bundle"); }
        }
        internal bool RetainShaderObjects(AssetBundle bundle, double untilMilliseconds)
        {
            if (_shaderRetention.TryGetValue(bundle, out double previous) && previous >= untilMilliseconds)
            {
                return false;
            }
            _shaderRetention[bundle] = untilMilliseconds;
            return true;
        }

        public void Unload(AssetBundle bundle)
        {
            if (bundle == null)
            {
                return;
            }
            // 强退不能等待下一帧。窗口内仅卸载文件，让 Unity 在对象不再使用时回收。
            bool retain = _shaderRetention.Remove(bundle, out double until) && AssetOwnershipTracker.Now < until;
            bundle.Unload(unloadAllLoadedObjects: !retain);
        }
        public async UniTask<UnityEngine.Object> LoadAsync(AssetBundle bundle, AssetEntry entry, Type type, string subAsset)
        {
            if (subAsset == null) { return await bundle.LoadAssetAsync(entry.Path, type); }
            var request = bundle.LoadAssetWithSubAssetsAsync(entry.Path, type);
            await request;
            var matches = request.allAssets.Where(item => type.IsInstanceOfType(item) && item.name == subAsset).ToArray();
            if (matches.Length != 1) { throw new AssetException("SubAssetAmbiguous", "Expected one matching sub asset.", entry.Address, entry.Bundle, "asset"); }
            return matches[0];
        }
        public async UniTask<Scene> LoadSceneAsync(AssetEntry entry)
        {
            return await SceneLoadOperation.LoadAsync(entry.Path, () => SceneManager.LoadSceneAsync(entry.Path, LoadSceneMode.Additive));
        }
        public async UniTask UnloadSceneAsync(Scene scene) { await SceneManager.UnloadSceneAsync(scene); }
    }
}
