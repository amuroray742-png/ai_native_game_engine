using System;
using System.Collections;
using System.IO;
using System.IO.Compression;
using AiNative.UnityCore.Assets;
using Cysharp.Threading.Tasks;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace AiNative.Examples.PhysicsPlayTests
{
    public sealed class ArenaPackagedAssetsTests
    {
        [UnityTest]
        public IEnumerator MenuAndBallLoadFromPackagedStreamingAssets() => UniTask.ToCoroutine(async () =>
        {
            // Use this Editor's bundles inside the same ZIP layout as a phone's APK.
            string root = Path.Combine(Application.streamingAssetsPath, "AiNativeAssets");
            string apk = Path.Combine(Application.temporaryCachePath, $"arena assets {Guid.NewGuid():N}.apk");
            var assets = new AssetsModule("jar:" + new Uri(apk).AbsoluteUri + "!/assets/AiNativeAssets");
            try
            {
                using (var output = File.Create(apk))
                using (var archive = new ZipArchive(output, ZipArchiveMode.Create))
                {
                    foreach (var file in Directory.GetFiles(root))
                    {
                        if (file.EndsWith(".meta", StringComparison.Ordinal)) { continue; }
                        var entry = archive.CreateEntry("assets/AiNativeAssets/" + Path.GetFileName(file));
                        using var input = File.OpenRead(file);
                        using var target = entry.Open();
                        input.CopyTo(target);
                    }
                }
                await assets.Initialize(null, default);
                using var menu = await assets.LoadAsync<GameObject>("Assets/Presentation/SandboxFrontView");
                using var ball = await assets.LoadAsync<GameObject>("Assets/Presentation/Sphere");
                Assert.NotNull(menu.Value);
                Assert.NotNull(ball.Value);
            }
            finally
            {
                await assets.ShutdownAsync(null, default);
                File.Delete(apk);
            }
        });
    }
}
