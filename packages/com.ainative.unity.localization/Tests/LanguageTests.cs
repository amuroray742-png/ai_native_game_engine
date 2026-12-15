using System;
using System.Threading;
using System.Threading.Tasks;
using AiNative.Localization;
using NUnit.Framework;
using UnityEngine;

namespace AiNative.Unity.Localization.Tests
{
    public sealed class LanguageTests
    {
        private static TranslationTable Boot() => new TranslationTable
        {
            Languages = new[] { "zh-CN", "en" },
            Rows = new[]
            {
                new TranslationRow { Key = "StartupRetry", Values = new[] { "重试", "Retry" } },
                new TranslationRow { Key = "StartupFailure", Values = new[] { "{0} 错误 {1}", "{0} Error {1}" } },
                new TranslationRow { Key = "StartupProgress", Values = new[] { "{0} 进度 {1}%", "{0} Loading {1}%" } }
            }
        };

        private sealed class Counter : IProgress<float>
        {
            public int Calls;
            public void Report(float value) => Calls++;
        }

        private sealed class Lease : IDisposable
        {
            public int Releases;
            public void Dispose() => Releases++;
        }

        [Test]
        public void OfflineBootHasExactlyOneRetryAndSurvivesMissingCatalog()
        {
            var owner = new GameObject("offline");
            try
            {
                var window = owner.AddComponent<StartupWindow>();
                int attempts = 0;
                using var language = new GameLanguage("BootTest", Boot(), new StartupLanguage { Override = "en-US" });
                Assert.AreEqual("en", language.Current);
                foreach (string locale in language.Languages)
                {
                    language.Select(locale);
                    window.Open(language, () => attempts++);
                    window.Progress(65);
                    StringAssert.Contains("65", window.Message);
                    window.Fail("E12");
                    StringAssert.Contains("E12", window.Message);
                    Assert.AreEqual(locale == "en" ? "Retry" : "重试", window.RetryText);
                    window.Retry();
                    window.Retry();
                }
                window.Open(null, () => attempts++);
                window.Fail("Catalog");
                Assert.AreEqual("Retry", window.RetryText);
                window.Retry();
                window.Close();
                Assert.AreEqual(3, attempts);
            }
            finally { UnityEngine.Object.Destroy(owner); }
        }

        [Test]
        public void ConfiguredOfflineWindowRejectsMissingKeys()
        {
            var root = ScriptableObject.CreateInstance<StartupResources>();
            root.Window = new GameObject("Offline").AddComponent<StartupWindow>();
            root.Catalog = new TextAsset(JsonUtility.ToJson(Boot()));
            using var service = root.CreateLanguage("Startup", new StartupLanguage { Override = "en" });
            int attempts = 0;
            var window = root.Show(service, () => attempts++);
            window.Fail("Offline");
            window.Progress(90);
            service.Select("zh-CN");
            StringAssert.Contains("Offline", window.Message);
            Assert.AreEqual("重试", window.RetryText);
            window.Retry();
            window.Retry();
            Assert.AreEqual(1, attempts);
            window.Close();
            root.Languages = new[] { "en" };
            Assert.Throws<FormatException>(() => root.Validate());
            root.Languages = Boot().Languages;
            var invalid = Boot();
            invalid.Rows[0].Key = "Bad";
            UnityEngine.Object.Destroy(root.Catalog);
            root.Catalog = new TextAsset(JsonUtility.ToJson(invalid));
            Assert.Throws<FormatException>(() => root.Validate());
            UnityEngine.Object.Destroy(window.gameObject);
            UnityEngine.Object.Destroy(root.Window.gameObject);
            UnityEngine.Object.Destroy(root.Catalog);
            UnityEngine.Object.Destroy(root);
        }

        [Test]
        public async Task BadSignatureAndReentrantShutdownDoNotLeak()
        {
            using var service = new GameLanguage("Shutdown", Boot()) { CacheCapacity = 1 };
            var old = new Lease();
            var next = new Lease();
            var incompatible = new Lease();
            var good = new TextCatalog(Boot());
            Assert.IsTrue(await service.LoadAsync("zh-CN", (_, _, _) =>
                Task.FromResult(new LanguagePack(good, "zh-CN", owner: old))));
            var bad = Boot();
            bad.Rows[0].Values = new[] { "{0}", "{0}" };
            try
            {
                await service.LoadAsync("en", (_, _, _) =>
                    Task.FromResult(new LanguagePack(new TextCatalog(bad), owner: incompatible)));
                Assert.Fail("Incompatible signatures accepted");
            }
            catch (FormatException) { }
            Assert.AreEqual(1, incompatible.Releases);
            Assert.AreEqual(0, old.Releases);
            service.Changed += () => { if (service.BusinessReady) { service.ReturnToStartup(); } };
            await service.LoadAsync("en", (_, _, _) => Task.FromResult(new LanguagePack(good, "en", owner: next)));
            Assert.AreEqual(1, next.Releases);
            Assert.AreEqual(1, old.Releases);
        }

        [Test]
        public async Task LateOrCancelledLeasesAreReturned()
        {
            using var service = new GameLanguage("PackTest", Boot());
            var old = new TaskCompletionSource<LanguagePack>();
            IProgress<float> late = null;
            var count = new Counter();
            var first = service.LoadAsync("zh-CN", (_, report, _) =>
            {
                late = report;
                late.Report(0.2f);
                return old.Task;
            }, progress: count);
            var lost = new Lease();
            var active = new Lease();
            var catalog = new TextCatalog(Boot());
            Assert.IsTrue(await service.LoadAsync("en", (_, _, _) =>
                Task.FromResult(new LanguagePack(catalog, "en", owner: active))));
            late.Report(1);
            Assert.AreEqual(1, count.Calls);
            old.SetResult(new LanguagePack(catalog, "zh-CN", owner: lost));
            Assert.IsFalse(await first);
            Assert.AreEqual(1, lost.Releases);
            Assert.AreEqual("en", service.Current);
            using var cancel = new CancellationTokenSource();
            Assert.IsFalse(await service.LoadAsync("zh-CN", (_, _, _) =>
            {
                cancel.Cancel();
                return Task.FromResult(new LanguagePack(catalog, owner: lost));
            }, cancellation: cancel.Token));
            Assert.AreEqual(2, lost.Releases);
            Assert.AreEqual(0, active.Releases);
            service.ReturnToStartup();
            service.ReturnToStartup();
            Assert.AreEqual(1, active.Releases);
            Assert.IsFalse(service.BusinessReady);
            Assert.AreEqual("Retry", service["StartupRetry"]);
        }
    }
}
