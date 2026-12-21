#nullable enable
using System;
using System.Collections;
using System.IO;
using System.Linq;
using System.Threading;
using AiNative.UnityCore;
using AiNative.UnityCore.Assets;
using AiNative.UnityCore.Exceptions;
using AiNative.UnityCore.Interfaces;
using AiNative.UnityCore.TestSupport;
using Cysharp.Threading.Tasks;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;
using Stopwatch = System.Diagnostics.Stopwatch;

// 仅由 verify_shader_collection.py 放入独立工程。内容取自刚完成的录制与构建。
public sealed class ShaderLifetimeTests
{
    private const string Root = "TestResults/ShaderLifetime";
    private const int Consumers = 64;
    private AssetsModule _assets = null!;
    private string _address = "";
    private float _originalTimeScale;

    [SetUp]
    public void Setup()
    {
        _originalTimeScale = Time.timeScale;
        var catalog = JsonUtility.FromJson<AssetCatalog>(File.ReadAllText(Path.Combine(Root, "catalog.json")));
        _address = catalog.Assets.Single(x => x.Path.EndsWith(".shadervariants", StringComparison.Ordinal)).Address;
        _assets = new AssetsModule(Path.GetFullPath(Root));
    }

    [UnityTearDown]
    public IEnumerator Finish() => UniTask.ToCoroutine(async () =>
    {
        Time.timeScale = _originalTimeScale;
        await _assets.ShutdownAsync(null!, CancellationToken.None);
        _assets.Shut(null!);
        var state = _assets.GetDiagnostics();
        Assert.Zero(state.PendingOperations);
        Assert.IsEmpty(state.Ownership.Owners);
        Assert.IsEmpty(state.Errors);
        Assert.IsEmpty(AssetBundle.GetAllLoadedAssetBundles());
    });

    [UnityTest]
    public IEnumerator ImmediateRelease() => UniTask.ToCoroutine(async () =>
    {
        await _assets.Initialize(null!, CancellationToken.None);
        Time.timeScale = 0;
        var elapsed = Stopwatch.StartNew();
        var batch = await _assets.WarmupShadersAsync(new[] { _address });
        var collection = batch.Get<ShaderVariantCollection>(0);
        var closing = batch.CloseAsync();
        CheckRetention(collection, closing.Status);
        await closing;
        CheckElapsed(elapsed);
        Assert.IsTrue(collection == null);
    });

    [UnityTest]
    public IEnumerator CancelAfterFirstWarmup() => Interrupt(closeOwner: false);

    [UnityTest]
    public IEnumerator CloseOwnerAfterFirstWarmup() => Interrupt(closeOwner: true);

    private IEnumerator Interrupt(bool closeOwner) => UniTask.ToCoroutine(async () =>
    {
        await _assets.Initialize(null!, CancellationToken.None);
        var scope = _assets.CreateScope("interrupt");
        using var cancel = new CancellationTokenSource();
        // 先载入，使首次 WarmUp 在调用栈内完成，取消发生在两个集合之间。
        var lease = await scope.LoadAsync<ShaderVariantCollection>(_address);
        var collection = lease.Value;
        var elapsed = Stopwatch.StartNew();
        var operation = scope.WarmupShadersAsync(new[] { _address, _address }, cancel.Token);
        Assert.AreEqual(UniTaskStatus.Pending, operation.Status);
        Assert.IsTrue(collection.isWarmedUp);
        lease.Dispose();
        if (closeOwner)
        {
            var closing = scope.CloseAsync();
            CheckRetention(collection, closing.Status);
            await closing;
        }
        else
        {
            cancel.Cancel();
            Assert.AreEqual(UniTaskStatus.Canceled, operation.Status);
            var closing = scope.CloseAsync();
            CheckRetention(collection, closing.Status);
            await closing;
        }
        Assert.IsTrue((await operation.SuppressCancellationThrow()).IsCanceled);
        CheckElapsed(elapsed);
        Assert.IsTrue(collection == null);
    });

    [UnityTest]
    public IEnumerator ShutdownAfterWarmup() => UniTask.ToCoroutine(async () =>
    {
        await _assets.Initialize(null!, CancellationToken.None);
        var elapsed = Stopwatch.StartNew();
        var batch = await _assets.WarmupShadersAsync(new[] { _address });
        var collection = batch.Get<ShaderVariantCollection>(0);
        var shutdown = _assets.ShutdownAsync(null!, CancellationToken.None);
        CheckRetention(collection, shutdown.Status);
        await shutdown;
        CheckElapsed(elapsed);
        Assert.IsTrue(collection == null);
    });

    [UnityTest]
    public IEnumerator ForceDuringClose() => UniTask.ToCoroutine(async () =>
    {
        await _assets.Initialize(null!, CancellationToken.None);
        var (instanceId, shaders) = await InterruptClose();
        if (ParallelMetal)
        {
            // 已完成的 AssetBundleRequest 在终结前仍可能持有原生结果。只在隔离测试中等待，
            // 让主线程继续推进，超时即失败。保留单次扫描，不能靠重复扫描掩盖悬挂引用。
            await UniTask.Delay(1200, DelayType.Realtime);
            GC.Collect();
            await UniTask.RunOnThreadPool(GC.WaitForPendingFinalizers)
                .Timeout(TimeSpan.FromSeconds(5), DelayType.Realtime);
            await Resources.UnloadUnusedAssets();
            Assert.IsFalse(Resources.FindObjectsOfTypeAll<ShaderVariantCollection>()
                .Any(item => item.GetInstanceID() == instanceId));
            Assert.IsEmpty(ShaderIds().Intersect(shaders), "Detached shader dependencies survived the sweep.");
        }
    });

    private static int[] ShaderIds() =>
        Resources.FindObjectsOfTypeAll<Shader>().Select(shader => shader.GetInstanceID()).ToArray();

    private static int[] NewDependencies(ShaderVariantCollection collection, int[] existing)
    {
        // 只检查本次集合带入的实例。编辑器与其他内容已持有的同名 Shader 不属于此批次。
        var ids = UnityEditor.EditorUtility.CollectDependencies(new UnityEngine.Object[] { collection })
            .OfType<Shader>().Select(shader => shader.GetInstanceID()).Except(existing).ToArray();
        Assert.IsNotEmpty(ids, "Fixture did not load any new shader dependencies.");
        return ids;
    }

    private async UniTask<(AssetBatch, int[])> WarmTrackedBatch()
    {
        var existing = ShaderIds();
        using var lease = await _assets.LoadAsync<ShaderVariantCollection>(_address);
        await UniTask.NextFrame();
        var shaders = NewDependencies(lease.Value, existing);
        var batch = await _assets.WarmupShadersAsync(new[] { _address });
        return (batch, shaders);
    }

    private async UniTask<(int, int[])> InterruptClose()
    {
        var (batch, shaders) = await WarmTrackedBatch();
        var collection = batch.Get<ShaderVariantCollection>(0);
        int instanceId = collection.GetInstanceID();
        var closing = batch.CloseAsync();
        CheckRetention(collection, closing.Status);
        _assets.Shut(null!);
        Assert.AreEqual(UniTaskStatus.Succeeded, closing.Status);
        Assert.Throws<ObjectDisposedException>(() => batch.Get<ShaderVariantCollection>(0));
        Assert.IsEmpty(AssetBundle.GetAllLoadedAssetBundles());
        await closing;
        Assert.AreEqual(ParallelMetal, collection != null);
        if (ParallelMetal)
        {
            CollectionAssert.IsSubsetOf(shaders, ShaderIds());
        }
        return (instanceId, shaders);
    }

    [UnityTest]
    public IEnumerator RestartDuringClose() => UniTask.ToCoroutine(async () =>
    {
        PlaySession.ResetForPlay();
        try
        {
            var core = Core.Inst;
            core.RegisterModule(_assets);
            await core.RunAsync();
            string previous = _assets.GetDiagnostics().Ownership.Generation;
            var (batch, shaders) = await WarmTrackedBatch();
            var collection = batch.Get<ShaderVariantCollection>(0);
            var closing = batch.CloseAsync();
            CheckRetention(collection, closing.Status);
            await core.RestartAsync();
            Assert.AreEqual(UniTaskStatus.Succeeded, closing.Status);
            await closing;
            Assert.AreNotEqual(previous, _assets.GetDiagnostics().Ownership.Generation);
            Assert.Throws<ObjectDisposedException>(() => batch.Get<ShaderVariantCollection>(0));
            Assert.IsTrue(collection == null);
            Assert.IsEmpty(ShaderIds().Intersect(shaders), "Restart left old shader dependencies loaded.");
            Assert.IsEmpty(AssetBundle.GetAllLoadedAssetBundles());
            await core.CloseAsync();
        }
        finally
        {
            PlaySession.ResetForPlay();
        }
    });

    [UnityTest]
    public IEnumerator HeldBatchReusedUntilLastClose() => UniTask.ToCoroutine(async () =>
    {
        await _assets.Initialize(null!, CancellationToken.None);
        var owner = await _assets.WarmupShadersAsync(new[] { _address });
        var collection = owner.Get<ShaderVariantCollection>(0);
        Assert.IsTrue(collection.isWarmedUp);
        for (int i = 0; i < 3; i++)
        {
            var consumer = await _assets.WarmupShadersAsync(new[] { _address });
            Assert.AreSame(collection, consumer.Get<ShaderVariantCollection>(0));
            await consumer.CloseAsync();
            Assert.IsTrue(collection != null && collection.isWarmedUp);
        }
        await owner.CloseAsync();
        Assert.IsTrue(collection == null);
        Assert.IsEmpty(AssetBundle.GetAllLoadedAssetBundles());
    });

    [UnityTest]
    public IEnumerator ConcurrentWarmupsAndReload() => UniTask.ToCoroutine(async () =>
    {
        await _assets.Initialize(null!, CancellationToken.None);
        for (int cycle = 0; cycle < 3; cycle++)
        {
            var batches = await UniTask.WhenAll(Enumerable.Range(0, Consumers)
                .Select(_ => _assets.WarmupShadersAsync(new[] { _address })));
            var collection = batches[0].Get<ShaderVariantCollection>(0);
            foreach (var batch in batches)
            {
                Assert.AreSame(collection, batch.Get<ShaderVariantCollection>(0));
            }
            Assert.Greater(collection.variantCount, 0);
            Assert.AreEqual(collection.variantCount, collection.warmedUpVariantCount);
            await UniTask.WhenAll(batches.Select(batch => batch.CloseAsync()));
            Assert.IsTrue(collection == null);
            Assert.IsEmpty(AssetBundle.GetAllLoadedAssetBundles());
        }
    });

    [UnityTest]
    public IEnumerator RetireDuringModuleStart() => UniTask.ToCoroutine(async () =>
    {
        PlaySession.ResetForPlay();
        var startup = new Startup(_address);
        try
        {
            var core = Core.Inst;
            core.RegisterModule(_assets).RegisterModule(startup);
            var running = core.RunAsync();
            await UniTask.WaitUntil(() => startup.Ready || running.Status != UniTaskStatus.Pending);
            Assert.IsTrue(startup.Ready);
            await UniTask.NextFrame();
            startup.Begin.TrySetResult();
            Assert.IsTrue(startup.Warmed);
            Assert.AreEqual(UniTaskStatus.Pending, running.Status);
            PlaySession.RetireCurrent();
            Assert.AreEqual(UniTaskStatus.Canceled, running.Status, "Retirement must settle before the next frame.");
            Assert.IsTrue(await running.SuppressCancellationThrow());
            Assert.IsEmpty(AssetBundle.GetAllLoadedAssetBundles());
            Assert.IsEmpty(_assets.GetDiagnostics().Ownership.Owners);
        }
        finally
        {
            startup.Begin.TrySetResult();
            PlaySession.ResetForPlay();
        }
    });

    private sealed class Startup : IModule
    {
        private readonly string _address;
        private IAssets _resources = null!;
        internal readonly UniTaskCompletionSource Begin = new UniTaskCompletionSource();
        internal bool Ready;
        internal bool Warmed;

        internal Startup(string address) => _address = address;
        public string GetModuleName() => nameof(Startup);
        public void OnRegister(ICore core) => core.RequireModule<IAssets>();
        public UniTask<UniCoreException?> Initialize(ICore core, CancellationToken token)
            => UniTask.FromResult<UniCoreException?>(null);
        public void AfterInitialize(ICore core) => _resources = core.GetModule<IAssets>();
        public async UniTask<UniCoreException?> Start(ICore core, CancellationToken token)
        {
            using var lease = await _resources.LoadAsync<ShaderVariantCollection>(_address, token);
            Ready = true;
            await Begin.Task.AttachExternalCancellation(token);
            var operation = _resources.WarmupShadersAsync(new[] { _address, _address }, token);
            Warmed = lease.Value.isWarmedUp;
            using var batch = await operation;
            return null;
        }
        public void AfterStart(ICore core) { }
        public void Shut(ICore core) { }
    }

    private static bool ParallelMetal =>
        SystemInfo.graphicsDeviceType == UnityEngine.Rendering.GraphicsDeviceType.Metal && SystemInfo.supportsParallelPSOCreation;

    private static void CheckElapsed(Stopwatch elapsed)
    {
        if (ParallelMetal)
        {
            Assert.GreaterOrEqual(elapsed.ElapsedMilliseconds, 1000);
        }
    }

    private static void CheckRetention(ShaderVariantCollection collection, UniTaskStatus status)
    {
        if (ParallelMetal)
        {
            Assert.AreEqual(UniTaskStatus.Pending, status);
            Assert.IsTrue(collection != null && collection.isWarmedUp);
        }
    }
}
