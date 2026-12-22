#if AINATIVE_SAVE_ACCEPTANCE
using System;
using System.Collections;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using AiNative.Save;
using AiNative.Save.Storage;
using UnityEngine;
using UnityEngine.Profiling;
using Debug = UnityEngine.Debug;

// Only included in the isolated acceptance project.
internal static class SaveTiming
{
    private const int Warm = 10;
    private const int Count = 200;
    private const int Size = 104858;
    private static readonly SavePoint Point = new SavePoint("story", "sample");

    // Acceptance only. macOS CLOCK_UPTIME_RAW shares the controller's mach_absolute_time epoch.
    private sealed class PressureTrace : ISaveStore
    {
        private const int UptimeRaw = 8;
        private const int ThreadCpu = 16;

        [DllImport("/usr/lib/libSystem.B.dylib")]
        private static extern ulong clock_gettime_nsec_np(int clock);

        internal static ulong Now() => clock_gettime_nsec_np(UptimeRaw);

        internal readonly FileSaveStore Store;
        private ulong entered, blocks, before, published, exit, cpu;
        private int collections;

        internal PressureTrace(string root, StoragePolicy policy)
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
            { throw new PlatformNotSupportedException(); }
            Store = new FileSaveStore(root, Checkpoint, policy: policy);
        }

        private void Checkpoint(PublishStage stage)
        {
            switch (stage)
            {
                case PublishStage.BlocksWritten: blocks = Now(); break;
                case PublishStage.BeforePublish: before = Now(); break;
                case PublishStage.Published: published = Now(); break;
            }
        }

        public SaveResult Read(string profileId) => Store.Read(profileId);

        public SaveResult Publish(ProfileImage image, Durability durability, CancellationToken cancellation)
        {
            int gc = GC.CollectionCount(0);
            entered = Now();
            ulong start = clock_gettime_nsec_np(ThreadCpu);
            SaveResult result = Store.Publish(image, durability, cancellation);
            cpu = clock_gettime_nsec_np(ThreadCpu) - start;
            exit = Now();
            collections = GC.CollectionCount(0) - gc;
            return result;
        }

        internal void Record(long revision, ulong begin)
        {
            ulong end = Now();
            Debug.Log(FormattableString.Invariant($"SAVE_PRESSURE {revision} {begin} {entered} {blocks} {before} {published} {exit} {end} {cpu} {collections}"));
        }
    }

    private static async Task<double> Publish(ProfileSession session, SaveChange change, Stopwatch clock)
    {
        SaveResult result = await session.CommitAsync(change).ConfigureAwait(false);
        if (!result.Succeeded) { throw new IOException(result.Status.ToString()); }
        return clock.Elapsed.TotalMilliseconds;
    }

    private static long Allocation()
    {
        try { return GC.GetAllocatedBytesForCurrentThread(); }
        catch (NotSupportedException) { return -1; }
        catch (NotImplementedException) { return -1; }
    }

    private static string Stats(double[] samples)
    {
        Array.Sort(samples);
        return string.Format(System.Globalization.CultureInfo.InvariantCulture, "[{0:F4},{1:F4},{2:F4}]",
            samples[(int)Math.Ceiling(samples.Length * 0.50) - 1],
            samples[(int)Math.Ceiling(samples.Length * 0.95) - 1],
            samples[(int)Math.Ceiling(samples.Length * 0.99) - 1]);
    }

    public static IEnumerator MeasurePoints(int count, bool maintenance = false, bool soak = false, bool pressure = false)
    {
        if ((soak || pressure) && !maintenance || soak && pressure) { throw new ArgumentException(nameof(maintenance)); }
        const int size = 256 * 1024;
        var policy = maintenance ? new StoragePolicy() : new StoragePolicy(maintenanceInterval: 100);
        int warmup = maintenance ? policy.MaintenanceInterval : 3;
        int samples = maintenance ? 40 * policy.MaintenanceInterval : 40;
        var run = new Stopwatch();
        var module = new SaveModule<byte[]>("blob", 1, SaveScope.Point, b => b, b => b, b => b.Length == size);
        var registry = new SaveRegistry(module);
        var points = Enumerable.Range(0, count).Select(i => new SavePoint("story", "p" + i)).ToArray();
        var seed = ProfileSession.CreateProfileAsync(new MemorySaveStore(), registry, "test").GetAwaiter().GetResult().Session;
        var data = new byte[size];
        for (int i = 0; i < count; i++)
        {
            data[0] = (byte)i;
            var saved = seed.CommitAsync(seed.Begin(points[i]).Set(module, data));
            while (!saved.IsCompleted) { yield return null; }
            if (!saved.GetAwaiter().GetResult().Succeeded) { throw new IOException("Seed failed"); }
        }
        string root = Path.Combine(Application.dataPath, "..", "timing-data", Guid.NewGuid().ToString("N"));
        var trace = pressure ? new PressureTrace(root, policy) : null;
        var store = trace?.Store ?? new FileSaveStore(root, policy: policy);
        var start = new ProfileImage("test", Guid.NewGuid(), Guid.Empty, 1, seed.Image.Blocks);
        if (!store.Publish(start, Durability.Normal, default).Succeeded) { throw new IOException("Initial write failed"); }
        var session = ProfileSession.OpenProfileAsync((ISaveStore)trace ?? store, registry, "test").GetAwaiter().GetResult().Session;
        var capture = new double[samples];
        var publish = new double[samples];
        var allocations = new double[samples];
        var clock = new Stopwatch();
        long startSize = 0, peak = 0;
        int queue = 0;
        int objects = 0;
        for (int i = -warmup; soak || i < samples; i++)
        {
            if (i == 0)
            {
                startSize = store.WrittenBytes;
                if (soak)
                {
                    Debug.Log(FormattableString.Invariant($"SAVE_SOAK {DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()} {Path.GetFileName(root)}"));
                    run.Start();
                }
            }
            // Keep the changed point distinct after 256 updates as well.
            data[0] = (byte)((100 + i) & 255);
            data[1] = (byte)((100 + i) >> 8);
            long begin = Allocation();
            clock.Restart();
            SaveChange change = session.Begin(points[0]).Set(module, data);
            double elapsed = clock.Elapsed.TotalMilliseconds;
            long end = Allocation();
            ulong publishStart = pressure ? PressureTrace.Now() : 0;
            clock.Restart();
            var pending = Publish(session, change, clock);
            queue = Math.Max(queue, session.QueueDepth);
            while (!pending.IsCompleted)
            {
                peak = Math.Max(peak, Profiler.GetMonoUsedSizeLong());
                yield return null;
            }
            double duration = pending.GetAwaiter().GetResult();
            if (maintenance && i >= -1)
            {
                // LastMaintenanceStatus persists between cycles. Check actual object removal too.
                int previous = objects;
                objects = Directory.EnumerateFiles(Path.Combine(root, "profile-test"))
                    .Count(path => Path.GetFileName(path).Length == 64);
                long revision = session.Image.Revision;
                bool due = (revision - 1) % policy.MaintenanceInterval == 0;
                if (store.LastMaintenanceStatus != SaveStatus.Success ||
                    (i >= 0 && (due ? objects >= previous : objects <= previous)))
                { throw new InvalidDataException("Unexpected maintenance or object count at " + revision); }
                Debug.Log(FormattableString.Invariant($"SAVE_CYCLE {revision} {duration:F4} {objects}"));
            }
            if (i < 0) { continue; }
            if (!maintenance)
            {
                publish[i] = duration;
                capture[i] = elapsed;
                allocations[i] = begin < 0 || end < 0 ? -1 : end - begin;
            }
            var read = ProfileSession.OpenProfileAsync(store, registry, "test");
            while (!read.IsCompleted) { yield return null; }
            var loaded = read.GetAwaiter().GetResult().Session;
            if (loaded.Image.CommitId != session.Image.CommitId) { throw new InvalidDataException("Stale read"); }
            foreach (var point in points)
            {
                string key = module.Key(point);
                var expected = point == points[0] ? session.Image : start;
                if (!loaded.Image.Blocks[key].SameContent(expected.Blocks[key]))
                { throw new InvalidDataException("Point readback mismatch"); }
            }
            trace?.Record(session.Image.Revision, publishStart);
            if (soak)
            {
                // Observe at the same point after every verified reopen, outside the publish timer.
                long ms = run.ElapsedMilliseconds;
                long used = Profiler.GetMonoUsedSizeLong();
                long heap = Profiler.GetMonoHeapSizeLong();
                long allocated = Profiler.GetTotalAllocatedMemoryLong();
                Debug.Log(FormattableString.Invariant($"SAVE_MEMORY {session.Image.Revision} {ms} {used} {heap} {allocated} {GC.CollectionCount(0)} {store.WrittenBytes - startSize}"));
                if (ms >= 3600000 && (i + 1) % policy.MaintenanceInterval == 0)
                {
                    samples = i + 1;
                    break;
                }
            }
        }
        if (maintenance)
        {
            var history = store.InspectRecovery("test").Select(option => option.Image.Revision);
            long latest = session.Image.Revision;
            if (!history.SequenceEqual(new[] { latest, latest - 1, latest - 2 }))
            { throw new InvalidDataException("Missing recovery generations after maintenance"); }
            Debug.Log(FormattableString.Invariant($"SAVE_MAINTENANCE {count} {size} {policy.MaintenanceInterval} {samples}"));
            yield break;
        }
        Debug.Log("SAVE_SCALE {\"points\":" + count + ",\"samples\":" + samples + ",\"bytesPerPoint\":" + size
            + ",\"captureMs\":" + Stats(capture) + ",\"publishMs\":" + Stats(publish)
            + ",\"captureAllocationBytes\":" + Stats(allocations) + ",\"queueDepth\":" + queue
            + ",\"writeBytes\":" + (store.WrittenBytes - startSize) + ",\"sampledManagedPeakBytes\":" + peak + "}");
    }

    public static IEnumerator Measure(bool incremental)
    {
        string root = Path.Combine(Application.dataPath, "..", "timing-data", Guid.NewGuid().ToString("N"));
        var store = new FileSaveStore(root);
        var modules = Enumerable.Range(0, 10).Select(i =>
            new SaveModule<byte[]>("m" + i, 1, SaveScope.Point, b => b, b => b, b => b.Length == Size)).ToArray();
        var registry = new SaveRegistry(modules);
        var session = ProfileSession.CreateProfileAsync(store, registry, "test").GetAwaiter().GetResult().Session;
        var capture = new double[Count];
        var latency = new double[Count];
        var apply = new double[Count];
        var allocations = new double[Count];
        var data = new byte[Size];
        var clock = new Stopwatch();
        long startSize = 0;
        long peak = 0;
        int queue = 0;
        for (int i = -Warm; i < Count; i++)
        {
            if (i == 0) { startSize = store.WrittenBytes; }
            long allocated = Allocation();
            clock.Restart();
            SaveChange change = session.Begin(Point);
            for (int j = 0; j < modules.Length; j++)
            {
                if (incremental && i != -Warm && j != 0) { continue; }
                data[0] = (byte)(i + Warm);
                data[1] = (byte)j;
                change.Set(modules[j], data);
            }
            double elapsed = clock.Elapsed.TotalMilliseconds;
            long end = Allocation();
            Task<double> publish = Publish(session, change, clock);
            queue = Math.Max(queue, session.QueueDepth);
            while (!publish.IsCompleted) { yield return null; }
            double duration = publish.GetAwaiter().GetResult();
            if (i < 0) { continue; }
            latency[i] = duration;
            capture[i] = elapsed;
            allocations[i] = allocated < 0 || end < 0 ? -1 : end - allocated;
            var read = ProfileSession.OpenProfileAsync(store, registry, "test");
            while (!read.IsCompleted)
            {
                peak = Math.Max(peak, Profiler.GetMonoUsedSizeLong());
                yield return null;
            }
            var loaded = read.GetAwaiter().GetResult().Session;
            clock.Restart();
            for (int j = 0; j < modules.Length; j++)
            {
                byte[] value = loaded.Read(Point, modules[j]);
                if (value[1] != j || value[0] != (incremental && j != 0 ? 0 : i + Warm))
                { throw new InvalidDataException("Readback mismatch"); }
            }
            apply[i] = clock.Elapsed.TotalMilliseconds;
            peak = Math.Max(peak, Profiler.GetMonoUsedSizeLong());
        }
        // Include metadata writes even if older objects have been collected.
        long bytes = store.WrittenBytes - startSize;
        string mode = incremental ? "incremental" : "full";
        if (bytes <= 0 || peak <= 0) { throw new InvalidDataException("Missing timing counters"); }
        Debug.Log("SAVE_PERF {\"mode\":\"" + mode + "\",\"samples\":200,\"captureMs\":" + Stats(capture)
            + ",\"endToEndMs\":" + Stats(latency) + ",\"applyMs\":" + Stats(apply)
            + ",\"captureAllocationBytes\":" + Stats(allocations) + ",\"queueDepth\":" + queue
            + ",\"writeBytes\":" + bytes + ",\"sampledManagedPeakBytes\":" + peak + "}");
    }
}
#endif
