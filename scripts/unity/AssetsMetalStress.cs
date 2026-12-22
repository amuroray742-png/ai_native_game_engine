#if AINATIVE_ACCEPTANCE && !UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using AiNative.UnityCore;
using AiNative.UnityCore.Assets;
using Cysharp.Threading.Tasks;
using UnityEngine;
using UnityEngine.Profiling;
using UnityEngine.Rendering;
using Stopwatch = System.Diagnostics.Stopwatch;

// 只放入隔离工程的验收 Player。正常演示与命令行测试都由原场景启动。
public sealed class AssetsMetalStress : MonoBehaviour
{
    private readonly List<float> _frames = new List<float>();
    private readonly HashSet<int> _forcedShaders = new HashSet<int>();
    private AssetsModule _module;
    private string _address;
    private int _round;
    private int _variants;
    private bool _quitPending;
    private readonly Stopwatch _clock = new Stopwatch();
    private double Now => _clock.Elapsed.TotalMilliseconds;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    private static void StartIfRequested()
    {
        if (!Environment.GetCommandLineArgs().Contains("-assetsStress")) { return; }
        var demo = FindFirstObjectByType<AssetsDemoBootstrap>();
        demo.enabled = false;
        demo.gameObject.AddComponent<AssetsMetalStress>();
    }

    private double _lastFrame;
    private void Update()
    {
        if (!_clock.IsRunning) { return; }
        double now = Now;
        if (_lastFrame > 0) { _frames.Add((float)(now - _lastFrame)); }
        _lastFrame = now;
    }

    private static void Require(bool condition, string reason)
    {
        if (!condition) { throw new InvalidOperationException(reason); }
    }

    private async UniTaskVoid Start()
    {
        try
        {
            Application.runInBackground = true;
            var args = Environment.GetCommandLineArgs();
            int index = Array.IndexOf(args, "-assetsStress");
            int count = int.Parse(args[index + 1]);
            int burst = int.Parse(args[index + 2]);
            string root = args[index + 3];
            if (root == "deployed") { root = Path.Combine(Application.streamingAssetsPath, "AiNativeAssets"); }
            var catalog = JsonUtility.FromJson<AssetCatalog>(File.ReadAllText(Path.Combine(root, "catalog.json")));
            _address = catalog.Assets.Single(x => x.Path.EndsWith(".shadervariants", StringComparison.Ordinal)).Address;
            Require(SystemInfo.graphicsDeviceType == GraphicsDeviceType.Metal, "Metal required");
            Debug.Log($"METAL_BEGIN parallel={SystemInfo.supportsParallelPSOCreation} rounds={count} burst={burst}");
            var core = Core.Inst;
            _module = new AssetsModule(root);
            core.RegisterModule(_module);
            await core.RunAsync();
            for (int i = 0; i < 8; i++) { await UniTask.NextFrame(); }
            int compare = Array.IndexOf(args, "-assetsCompare");
            if (compare >= 0)
            {
                Require(count >= 2 && burst == 0 && SystemInfo.supportsParallelPSOCreation, "Invalid Metal comparison");
                await Compare(core, args[compare + 1], count);
                Application.Quit(0);
                return;
            }
            if (args.Contains("-assetsQuitPending"))
            {
                var batch = await WarmCached();
                var closing = batch.CloseAsync();
                Require(closing.Status == UniTaskStatus.Pending, "Missing pending close");
                closing.Forget(Debug.LogException);
                _quitPending = true;
                Debug.Log($"METAL_QUIT_PENDING variants={_variants}");
                Application.Quit(0);
                return;
            }
            _clock.Start();
            Sample("start", 0, 0, 0);
            for (_round = 1; _round <= count; _round++)
            {
                await LoadOnly();
                await Release(1);
                await Cancel();
                await Release(64);
                await Release(1, true);
                await Restart(core);
                if (burst > 0)
                {
                    await core.CloseAsync();
                    Empty(true);
                    await Force(core);
                    await core.RunAsync();
                }
            }
            await core.CloseAsync();
            Empty(true);
            for (int i = 0; i < burst; i++) { await Force(core); }
            await UniTask.Delay(1300, DelayType.Realtime);
            Sample("beforeSweep", 0, 0, 0);
            double start = Now;
            GC.Collect();
            if (burst > 0)
            {
                // 非正常退出时已加载的对象会脱离 Bundle，等待托管请求终结后只扫描一次。
                await UniTask.RunOnThreadPool(GC.WaitForPendingFinalizers)
                    .Timeout(TimeSpan.FromSeconds(5), DelayType.Realtime);
            }
            await Resources.UnloadUnusedAssets();
            await UniTask.NextFrame();
            Sample("sweep", 0, 0, Now - start);
            if (burst > 0)
            {
                int remaining = ShaderIds().Count(_forcedShaders.Contains);
                Debug.Log($"METAL_RECLAIM shaders={_forcedShaders.Count} remaining={remaining}");
                Require(_forcedShaders.Count > 0, "No new shader dependencies observed during forced shutdowns");
                Require(remaining == 0, "Forced shader instances survived the sweep");
            }
            Empty(true);
            _clock.Stop();
            Debug.Log($"METAL_END rounds={count} burst={burst} variants={_variants}");
            Application.Quit(0);
        }
        catch (Exception error)
        {
            Debug.LogException(error);
            Application.Quit(1);
        }
    }

    private async UniTask Compare(Core core, string mode, int count)
    {
        Require(mode == "held" || mode == "reload", "Unknown comparison mode");
        // 不采集每帧的数组。两组按相同节奏预热相同次数，只有首批次的所有权不同。
        Application.targetFrameRate = 60;
        var scope = _module.CreateScope("metal-comparison");
        ShaderVariantCollection anchor = null;
        Debug.Log($"REUSE_BEGIN {mode} {Application.unityVersion}");
        var timer = Stopwatch.StartNew();
        try
        {
            for (int i = 0; i < count; i++)
            {
                while (timer.ElapsedMilliseconds < 1200L * i) { await UniTask.NextFrame(); }
                long start = timer.ElapsedMilliseconds;
                var batch = await scope.WarmupShadersAsync(new[] { _address });
                var collection = batch.Get<ShaderVariantCollection>(0);
                Check(collection);
                if (mode == "held" && i == 0)
                {
                    // 首批次由父作用域在整组结束后关闭。
                    anchor = collection;
                }
                else
                {
                    if (mode == "held") { Require(ReferenceEquals(anchor, collection), "Consumer did not reuse anchor"); }
                    await batch.CloseAsync();
                }
                Require(mode == "held" ? anchor != null && anchor.isWarmedUp : collection == null, "Unexpected batch lifetime");
                int live = Resources.FindObjectsOfTypeAll<ShaderVariantCollection>().Length;
                long allocated = Profiler.GetTotalAllocatedMemoryLong();
                Debug.Log($"REUSE_STEP {i + 1} {start} {timer.ElapsedMilliseconds} {live} {_variants} {allocated}");
            }
        }
        finally
        {
            await scope.CloseAsync();
        }
        Require(anchor == null, "Anchor survived scope closure");
        Empty(false);
        await core.CloseAsync();
        Empty(true);
        Checkpoint("CLOSED");
        await UniTask.Delay(60000, DelayType.Realtime);
        Checkpoint("IDLE");
        GC.Collect();
        await UniTask.RunOnThreadPool(GC.WaitForPendingFinalizers).Timeout(TimeSpan.FromSeconds(5), DelayType.Realtime);
        await Resources.UnloadUnusedAssets();
        await UniTask.NextFrame();
        Empty(true);
        Checkpoint("SWEPT");
        await UniTask.Delay(15000, DelayType.Realtime);
        Debug.Log($"REUSE_END {mode} {count}");

        void Checkpoint(string phase)
        {
            int live = Resources.FindObjectsOfTypeAll<ShaderVariantCollection>().Length;
            Debug.Log($"REUSE_{phase} {timer.ElapsedMilliseconds} {live} {ShaderIds().Length}");
        }
    }

    private void OnDestroy()
    {
        if (!_quitPending) { return; }
        Empty(true);
        Debug.Log("METAL_QUIT_CLEAN");
    }

    private void Empty(bool stopped)
    {
        var state = _module.GetDiagnostics();
        int remaining = stopped ? 0 : 1;
        Require(state.Bundles.Count == 0 && state.Resources.Count == 0 && state.PendingOperations == 0 &&
            state.Scopes.Count == remaining && state.Ownership.Owners.Count == remaining &&
            state.Errors.Count == 0 && !AssetBundle.GetAllLoadedAssetBundles().Any(),
            $"Unexpected ownership after release: {state.Scopes.Count} scopes, {state.Ownership.Owners.Count} owners, {state.Errors.Count} errors, {state.PendingOperations} pending, {state.Bundles.Count} bundles, {state.Resources.Count} assets");
    }

    private void Check(ShaderVariantCollection collection)
    {
        Require(_variants == 0 || _variants == collection.variantCount, "Variant count changed after reload");
        _variants = collection.variantCount;
        Require(_variants > 0 && collection.isWarmedUp && collection.warmedUpVariantCount == _variants,
            $"Partial warmup: {collection.warmedUpVariantCount}/{_variants}");
    }

    private async UniTask LoadOnly()
    {
        double start = Now;
        var lease = await _module.LoadAsync<ShaderVariantCollection>(_address);
        double loaded = Now;
        lease.Dispose();
        double end = Now;
        // 结果发布会同步唤醒调用方。让加载栈退出 finally 后再核对待完成计数。
        if (_round == 1) { Debug.Log($"METAL_INLINE_PENDING {_module.GetDiagnostics().PendingOperations}"); }
        await UniTask.NextFrame();
        Empty(false);
        Sample("load", loaded - start, 0, end - loaded);
    }

    private async UniTask Release(int consumers, bool held = false)
    {
        double start = Now;
        var batches = await UniTask.WhenAll(Enumerable.Range(0, consumers)
            .Select(_ => _module.WarmupShadersAsync(new[] { _address })));
        double ready = Now;
        var collection = batches[0].Get<ShaderVariantCollection>(0);
        Check(collection);
        foreach (var batch in batches)
        {
            Require(collection == batch.Get<ShaderVariantCollection>(0), "Consumers lost shared identity");
        }
        if (held) { await UniTask.Delay(1050, DelayType.Realtime); }
        double closing = Now;
        await UniTask.WhenAll(batches.Select(batch => batch.CloseAsync()));
        double end = Now;
        Require(collection == null, "Collection survived normal close");
        Empty(false);
        Sample(held ? "held" : consumers == 1 ? "immediate" : "shared64", ready - start, closing - ready, end - closing);
    }

    private async UniTask Cancel()
    {
        var scope = _module.CreateScope("cancel");
        using var cancel = new CancellationTokenSource();
        double start = Now;
        var lease = await scope.LoadAsync<ShaderVariantCollection>(_address);
        var collection = lease.Value;
        var warming = scope.WarmupShadersAsync(new[] { _address, _address }, cancel.Token);
        double ready = Now;
        Check(collection);
        Require(warming.Status == UniTaskStatus.Pending, "Missing cancellation point");
        lease.Dispose();
        double cancelling = Now;
        cancel.Cancel();
        Require(warming.Status == UniTaskStatus.Canceled && (await warming.SuppressCancellationThrow()).IsCanceled,
            "Cancellation was not immediate");
        double cancelled = Now;
        await scope.CloseAsync();
        double end = Now;
        Require(collection == null, "Cancelled batch leaked");
        Empty(false);
        Sample("cancel", ready - start, cancelled - cancelling, end - cancelled);
    }

    private async UniTask Restart(Core core)
    {
        string previous = _module.GetDiagnostics().Ownership.Generation;
        double start = Now;
        var batch = await _module.WarmupShadersAsync(new[] { _address });
        double ready = Now;
        var collection = batch.Get<ShaderVariantCollection>(0);
        Check(collection);
        await core.RestartAsync();
        double end = Now;
        Require(previous != _module.GetDiagnostics().Ownership.Generation && collection == null, "Restart kept old generation");
        Empty(false);
        Sample("restart", ready - start, 0, end - ready);
    }

    private async UniTask<AssetBatch> WarmCached()
    {
        // 让原生加载的 finally 结束，确保本次 Close 正在等待保留窗口。
        using var lease = await _module.LoadAsync<ShaderVariantCollection>(_address);
        await UniTask.NextFrame();
        Require(_module.GetDiagnostics().PendingOperations == 0, "Preload did not settle");
        var batch = await _module.WarmupShadersAsync(new[] { _address });
        Check(batch.Get<ShaderVariantCollection>(0));
        return batch;
    }

    private static int[] ShaderIds() =>
        Resources.FindObjectsOfTypeAll<Shader>().Select(shader => shader.GetInstanceID()).ToArray();

    private async UniTask Force(Core core)
    {
        // 独立代际模拟来不及等下一帧的终止。Core 此时已经关闭。
        await _module.Initialize(core, CancellationToken.None);
        // 独立压力场景只加载本集合。保留实例 ID，避免测试本身持有 Shader 引用。
        var existing = ShaderIds();
        double start = Now;
        var batch = await WarmCached();
        var collection = batch.Get<ShaderVariantCollection>(0);
        var loaded = ShaderIds().Except(existing).ToArray();
        _forcedShaders.UnionWith(loaded);
        double ready = Now;
        var closing = batch.CloseAsync();
        Require(closing.Status == UniTaskStatus.Pending, "No retention window before force");
        _module.Shut(core);
        double end = Now;
        Require(closing.Status == UniTaskStatus.Succeeded && collection != null, "Forced close blocked or destroyed the collection");
        Require(!loaded.Except(ShaderIds()).Any(), "Forced close destroyed a shader inside the retention window");
        Empty(true);
        await closing;
        try
        {
            batch.Get<ShaderVariantCollection>(0);
            throw new InvalidOperationException("Invalidated handle remained usable");
        }
        catch (ObjectDisposedException) { }
        Sample("force", ready - start, 0, end - ready);
    }

    private void Sample(string kind, double ready, double action, double close)
    {
        int collections = Resources.FindObjectsOfTypeAll<ShaderVariantCollection>().Length;
        string frames = string.Join(",", _frames.Select(x => x.ToString("F3", System.Globalization.CultureInfo.InvariantCulture)));
        _frames.Clear();
        long allocated = Profiler.GetTotalAllocatedMemoryLong();
        long graphics = Profiler.GetAllocatedMemoryForGraphicsDriver();
        Debug.Log(FormattableString.Invariant(
            $"METAL_SAMPLE {_round} {kind} {Now:F3} {ready:F3} {action:F3} {close:F3} {collections} {allocated} {graphics} [{frames}]"));
    }
}
#endif
