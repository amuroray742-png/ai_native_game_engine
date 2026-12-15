using System;
using System.Collections;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using AiNative.Localization;
using AiNative.Unity.Localization;
using AiNative.Unity.Localization.Editor;
using Cysharp.Threading.Tasks;
using NUnit.Framework;
using Unity.Profiling;
using UnityEngine;
using UnityEngine.TestTools;
using UnityEngine.UI;
using Stopwatch = System.Diagnostics.Stopwatch;
using Object = UnityEngine.Object;

namespace LocalizationAcceptance
{
    public sealed partial class IntegrationTests
    {
        [Serializable]
        private sealed class Metrics
        {
            public int size, sample, bytes, visible, trialFrames, switchFrames;
            public long before, peak, released;
            public int lookupAllocations, unchangedAllocations, updateAllocations, switchAllocations;
            public int idleWrites;
            public double unchanged, update, switches;
            public double parse, prepare, lookup, first, screen, trial, change;
            public string kind;
        }

        private static ProfilerRecorder AllocationRecorder()
        {
            var recorder = ProfilerRecorder.StartNew(ProfilerCategory.Internal, "GC.Alloc", 32768,
                ProfilerRecorderOptions.CollectOnlyOnCurrentThread);
            GC.KeepAlive(new byte[1024]);
            recorder.Stop();
            if (recorder.Count == 0)
            {
                recorder.Dispose();
                Assert.Fail("The allocation recorder missed its positive control.");
            }
            recorder.Reset();
            return recorder;
        }

        private static int Allocations(ProfilerRecorder recorder)
        {
            recorder.Stop();
            int count = recorder.Count;
            Assert.Less(count, recorder.Capacity, "GC.Alloc capture filled its buffer.");
            recorder.Reset();
            return count;
        }

        [Test]
        public void MeasureCatalogCost()
        {
            foreach (int count in new[] { 10000, 50000, 100000 })
            {
                string json = File.ReadAllText(Path.Combine(LocalizationTools.Repository, "Bench", count + ".json"));
                for (int n = 0; n < 6; ++n)
                {
                    var sample = new Metrics { size = count, sample = n, kind = "catalog", bytes = Encoding.UTF8.GetByteCount(json) };
                    sample.before = GC.GetTotalMemory(true);
                    ReadTable(json, sample);
                    sample.released = GC.GetTotalMemory(true);
                    Debug.Log("LOC_METRIC " + JsonUtility.ToJson(sample));
                }
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void ReadTable(string json, Metrics sample)
        {
            var watch = Stopwatch.StartNew();
            var table = JsonUtility.FromJson<TranslationTable>(json);
            sample.parse = watch.Elapsed.TotalMilliseconds;
            long loaded = GC.GetTotalMemory(false);
            watch.Restart();
            var catalog = new TextCatalog(table);
            sample.prepare = watch.Elapsed.TotalMilliseconds;
            sample.peak = Math.Max(loaded, GC.GetTotalMemory(false));
            string key = table.Rows[sample.size - 1].Key;
            Assert.AreEqual("Text " + (sample.size - 1), catalog.Get("en", key));
            int length = 0;
            using var recorder = AllocationRecorder();
            recorder.Start();
            watch.Restart();
            foreach (var data in table.Rows) { length += catalog.Get("en", data.Key).Length; }
            sample.lookup = watch.Elapsed.TotalMilliseconds;
            sample.lookupAllocations = Allocations(recorder);
            Assert.Greater(length, 0);
        }

        private static async UniTask MeasureUpdates()
        {
            var table = new TranslationTable
            {
                Languages = new[] { "zh-CN", "en" },
                Rows = new[]
                {
                    new TranslationRow { Key = "Single", Values = new[] { "启动", "Starting" } },
                    new TranslationRow { Key = "Score", Values = new[] { "得分 {0}", "Score {0}" } }
                }
            };
            using var language = new GameLanguage("BenchUpdates", table, new StartupLanguage { Override = "en" });
            int writes = 0;
            using var label = new TextBinding(language, _ => writes++);
            using var score = new TextBinding(language, _ => writes++);
            label.Set("Single");
            score.Set("Score", -1);
            for (int n = 0; n < 6; ++n)
            {
                var sample = new Metrics { kind = "updates", size = 1000, sample = n };
                int original = writes;
                for (int frame = 0; frame < 10; frame++) { await UniTask.NextFrame(); }
                sample.idleWrites = writes - original;
                Assert.Zero(sample.idleWrites);
                var watch = Stopwatch.StartNew();
                using var recorder = AllocationRecorder();
                recorder.Start();
                watch.Restart();
                for (int i = 0; i < sample.size; i++) { label.Refresh(); }
                sample.unchanged = watch.Elapsed.TotalMilliseconds;
                sample.unchangedAllocations = Allocations(recorder);
                Assert.AreEqual(original, writes);

                recorder.Start();
                watch.Restart();
                for (int i = 0; i < sample.size; i++) { score.Set("Score", i); }
                sample.update = watch.Elapsed.TotalMilliseconds;
                sample.updateAllocations = Allocations(recorder);
                Assert.Greater(sample.updateAllocations, 0);
                Assert.AreEqual(original + sample.size, writes);

                recorder.Start();
                watch.Restart();
                for (int i = 0; i < sample.size; i++) { language.Select(i % 2 == 0 ? "zh-CN" : "en"); }
                sample.switches = watch.Elapsed.TotalMilliseconds;
                sample.switchAllocations = Allocations(recorder);
                Assert.AreEqual(original + 3 * sample.size, writes);
                Debug.Log("LOC_METRIC " + JsonUtility.ToJson(sample));
            }
        }

        [UnityTest]
        public IEnumerator MeasureExcelToCanvas()
        {
            yield return new EnterPlayMode();
            yield return UniTask.ToCoroutine(async () =>
            {
                await MeasureUpdates();
                var folder = Path.Combine(LocalizationTools.Repository, "Bench");
                string file = Path.Combine(LocalizationTools.DefaultSource, "Strings.xlsx");
                byte[] original = File.ReadAllBytes(file);
                var start = new TranslationTable { Languages = new[] { "zh-CN", "en" }, Rows = new[]
                { new TranslationRow { Key = "Single", Values = new[] { "启动", "Starting" } } } };
                using var service = new GameLanguage("AssetsDemo", start, new StartupLanguage { Override = "en" });
                var canvas = new GameObject("Bench", typeof(Canvas));
                canvas.GetComponent<Canvas>().renderMode = RenderMode.ScreenSpaceOverlay;
                var controls = new Text[10];
                var labels = new StaticLabels();
                async UniTask WaitFor(Func<bool> test)
                {
                    var limit = Time.realtimeSinceStartup + 15;
                    while (!test() && Time.realtimeSinceStartup < limit) { await UniTask.Yield(); }
                    Assert.IsTrue(test(), LocalizationReload.Status);
                }

                try
                {
                    File.Copy(Path.Combine(folder, "base.xlsx"), file, true);
                    await WaitFor(() => service.Contains("Bench0"));
                    for (int i = 0; i < controls.Length; ++i)
                    {
                        var line = new GameObject("Label" + i, typeof(RectTransform), typeof(Text)).GetComponent<Text>();
                        line.transform.SetParent(canvas.transform, false);
                        line.rectTransform.sizeDelta = new Vector2(220, 32);
                        line.rectTransform.anchoredPosition = new Vector2(0, 150 - 32 * i);
                        controls[i] = line;
                        labels.Bind(service, line, "Bench" + i);
                    }
                    Assert.Throws<TranslationError>(() => LocalizationReload.TrialCell("Bench0", "en", "{0}"));
                    Assert.AreEqual("Label 0", controls[0].text);
                    LocalizationReload.TrialCell("Bench0", "en", "{@Bench1}");
                    Assert.AreEqual("Label 1", controls[0].text);
                    LocalizationReload.EndTrial();
                    await UniTask.NextFrame(PlayerLoopTiming.LastPostLateUpdate);
                    void CheckRendered(string expected)
                    {
                        var line = controls[0];
                        Assert.AreEqual(expected, line.text);
                        Assert.IsFalse(line.canvasRenderer.cull);
                        Assert.AreEqual(expected.Length, line.cachedTextGenerator.characterCountVisible);
                        Assert.Greater(line.cachedTextGenerator.vertexCount, 0);
                    }
                    for (int n = 0; n < 6; n++)
                    {
                        var metric = new Metrics { kind = "interaction", sample = n, visible = controls.Length };
                        int frame = Time.frameCount;
                        var watch = Stopwatch.StartNew();
                        service.Select("zh-CN");
                        await UniTask.NextFrame(PlayerLoopTiming.LastPostLateUpdate);
                        CheckRendered("标签 0");
                        metric.change = watch.Elapsed.TotalMilliseconds;
                        metric.switchFrames = Time.frameCount - frame;
                        service.Select("en");
                        await UniTask.NextFrame(PlayerLoopTiming.LastPostLateUpdate);
                        CheckRendered("Label 0");
                        frame = Time.frameCount;
                        watch.Restart();
                        LocalizationReload.TrialCell("Bench0", "en", "Trial");
                        await UniTask.NextFrame(PlayerLoopTiming.LastPostLateUpdate);
                        CheckRendered("Trial");
                        metric.trial = watch.Elapsed.TotalMilliseconds;
                        metric.trialFrames = Time.frameCount - frame;
                        Assert.LessOrEqual(metric.trialFrames, 1);
                        Assert.LessOrEqual(metric.switchFrames, 1);
                        LocalizationReload.EndTrial();
                        Assert.AreEqual("Label 0", controls[0].text);
                        Debug.Log("LOC_METRIC " + JsonUtility.ToJson(metric));
                        await UniTask.NextFrame();
                    }
                    foreach (int size in new[] { 1, 10, 1000 })
                    {
                        for (int n = 0; n < 6; n++)
                        {
                            string name = n % 2 == 0 ? size.ToString() : "base";
                            string expected = name == "base" ? "Label " : "Changed ";
                            string source = Path.Combine(folder, name + ".xlsx");
                            var metric = new Metrics { kind = "excel", size = size, sample = n, visible = controls.Length };
                            File.Copy(source, file, true);
                            var watch = Stopwatch.StartNew();
                            await WaitFor(() => controls[0].text == expected + "0");
                            await UniTask.NextFrame(PlayerLoopTiming.LastPostLateUpdate);
                            CheckRendered(expected + "0");
                            metric.first = watch.Elapsed.TotalMilliseconds;
                            for (int i = 0; i < controls.Length; ++i)
                            {
                                string value = (i < size ? expected : "Label ") + i;
                                Assert.AreEqual(value, controls[i].text);
                                Assert.AreEqual(value.Length, controls[i].cachedTextGenerator.characterCountVisible);
                                Assert.Greater(controls[i].cachedTextGenerator.vertexCount, 0);
                            }
                            metric.screen = watch.Elapsed.TotalMilliseconds;
                            Debug.Log("LOC_METRIC " + JsonUtility.ToJson(metric));
                            Assert.LessOrEqual(metric.screen, size == 1000 ? 5000 : 2000);
                        }
                    }
                }
                finally
                {
                    labels.Clear();
                    Object.Destroy(canvas);
                    File.WriteAllBytes(file, original);
                }
            });
            yield return new ExitPlayMode();
        }
    }
}
