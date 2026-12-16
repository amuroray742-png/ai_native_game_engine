#if AINATIVE_SAVE_ACCEPTANCE
using System;
using System.Collections;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using AiNative.Save;
using AiNative.Save.Storage;
using UnityEngine;
using UnityEngine.Profiling;
using Debug = UnityEngine.Debug;

// Only included in the isolated Windows acceptance project.
internal static class SaveTiming
{
    private const int Warm = 10;
    private const int Count = 200;
    private const int Size = 104858;
    private static readonly SavePoint Point = new SavePoint("story", "sample");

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
            samples[99], samples[189], samples[197]);
    }

    private static long Bytes(string path) =>
        new DirectoryInfo(path).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length);

    public static IEnumerator Measure(bool incremental)
    {
        string root = Path.Combine(Application.persistentDataPath, "saves-benchmark", Guid.NewGuid().ToString("N"));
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
            if (i == 0) { startSize = Bytes(root); }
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
        // All objects are immutable. Each request also replaces one 128-byte head.
        long bytes = Bytes(root) - startSize + 128 * Count;
        string mode = incremental ? "incremental" : "full";
        Debug.Log("SAVE_PERF {\"mode\":\"" + mode + "\",\"samples\":200,\"captureMs\":" + Stats(capture)
            + ",\"endToEndMs\":" + Stats(latency) + ",\"applyMs\":" + Stats(apply)
            + ",\"captureAllocationBytes\":" + Stats(allocations) + ",\"queueDepth\":" + queue
            + ",\"writeBytes\":" + bytes + ",\"sampledManagedPeakBytes\":" + peak + "}");
    }
}
#endif
