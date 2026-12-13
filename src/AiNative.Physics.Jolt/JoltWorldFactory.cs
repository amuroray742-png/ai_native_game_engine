using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;

namespace AiNative.Physics.Jolt
{
    public sealed class JoltWorldFactory : IPhysicsWorldFactory
    {
        public static string Identity { get; } = "jolt-5.6.0;e77f175;joltc=2bbcf73;abi=5;float32;workers=0..16;deterministic;" +
            (RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "neon" : "sse4") + ";capacity=1024";
        public string Backend => Identity;
        private static string? NativeIdentity() => Marshal.PtrToStringAnsi(JoltNative.aj_version());

        private static readonly Lazy<bool> PredictionAvailable = new Lazy<bool>(() =>
        {
            try
            { return NativeIdentity() == Identity && JoltNative.aj_prediction_api() == 1; }
            catch (DllNotFoundException) { return false; } // 纯联网客户端仍可显示服务端快照。
            catch (EntryPointNotFoundException) { return false; }
            catch (BadImageFormatException) { return false; }
        });
        public static bool SupportsPrediction => PredictionAvailable.Value;
        /// <summary>进程累计的工作线程碰撞回调数，仅用于诊断，不进入模拟状态。</summary>
        public static ulong WorkerContactCount => JoltNative.aj_worker_contact_count();
        public static uint ActiveWorldCount => JoltNative.aj_world_count();

        public IPhysicsWorld Create(int workerThreads = 0) => CreateCandidate(workerThreads, new BodyRegistry());

        /// <summary>只重建该客户端获准观察的碰撞体，供本机预测表现使用。</summary>
        public IPhysicsWorld CreatePredictionWorld(IReadOnlyList<ObservedBody> visibleBodies)
        {
            if (!SupportsPrediction)
            { throw new NotSupportedException("The native Jolt bridge does not support prediction."); }
            var world = CreateCandidate(0, new BodyRegistry());
            try
            {
                foreach (var body in visibleBodies)
                { world.AddPredictionBody(body); }
                return world;
            }
            catch
            {
                world.Dispose();
                throw;
            }
        }

        /// <summary>按原 BodyID 重建独立候选世界，恢复后逐字节核对快照，再交付世界所有权。</summary>
        public IPhysicsWorld Restore(PhysicsSnapshot snapshot)
        {
            PhysicsSnapshotData data = PhysicsSnapshotCodec.Read(snapshot);
            JoltWorld candidate = CreateCandidate(data.Workers, new BodyRegistry(data.Generations));
            try
            {
                foreach (BodyEntry entry in data.Entries)
                {
                    candidate.AddRestored(entry);
                }
                candidate.RestoreInternalState(data.NativeState);
                if (!candidate.Capture().GetData().SequenceEqual(snapshot.GetData()))
                {
                    throw new InvalidOperationException("Restored physics state does not match the snapshot.");
                }
                return candidate;
            }
            catch
            {
                candidate.Dispose();
                throw;
            }
        }

        /// <summary>仅检查托管元数据，不加载原生库；恢复时才验证 Jolt 内部状态。</summary>
        public void ValidateSnapshot(PhysicsSnapshot snapshot, IReadOnlyList<BodyState>? expectedBodies = null)
        {
            PhysicsSnapshotCodec.Read(snapshot, expectedBodies);
        }

        private static JoltWorld CreateCandidate(int workers, BodyRegistry bodies)
        {
            if (workers < 0 || workers > 16)
            {
                throw new ArgumentOutOfRangeException(nameof(workers));
            }
            string? actual = NativeIdentity();
            if (actual != Identity)
            {
                throw new BadImageFormatException("NativeLibraryVersionMismatch: expected " + Identity + "; actual " + actual);
            }
            JoltNative.Check(JoltNative.aj_create(workers, out WorldHandle handle));
            try
            {
                return new JoltWorld(handle, workers, bodies);
            }
            catch
            {
                handle.Dispose();
                throw;
            }
        }
    }
}
