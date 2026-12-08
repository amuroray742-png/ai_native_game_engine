#nullable enable
using System;
using System.IO;
using Cysharp.Threading.Tasks;
using UnityEngine;

namespace AiNative.Unity.Multiplayer.Acceptance
{
    /// <summary>同一验收目录下的两个进程用文件交换房间码，并等待对方完成某个阶段。</summary>
    public sealed class TwoClientRun
    {
        private readonly string _directory, _seat, _peer;
        private readonly Func<Func<bool>, string, UniTask> _wait;

        public TwoClientRun(string directory, string seat, string peer, Func<Func<bool>, string, UniTask> wait)
        {
            _directory = directory;
            _seat = seat;
            _peer = peer;
            _wait = wait;
        }

        /// <summary>每个文件名在一次验收中发布一次。读端只在写入完成后才能看见文件。</summary>
        public void Publish(string name, string value)
        {
            string path = Path.Combine(_directory, name);
            string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temp, value);
                File.Move(temp, path);
            }
            finally { File.Delete(temp); }
        }

        public async UniTask<string> ReadAsync(string name)
        {
            string path = Path.Combine(_directory, name);
            await _wait(() => File.Exists(path), name);
            return File.ReadAllText(path);
        }

        public async UniTask BarrierAsync(string stage)
        {
            Publish(stage + "-" + _seat, "ready");
            string peerFile = Path.Combine(_directory, stage + "-" + _peer);
            await _wait(() => File.Exists(peerFile), stage);
        }

        public static async UniTask WaitUntilAsync(Func<bool> ready, string stage, double timeoutSeconds,
            Func<string>? diagnostic = null)
        {
            double deadline = Time.realtimeSinceStartupAsDouble + timeoutSeconds;
            while (!ready())
            {
                if (Time.realtimeSinceStartupAsDouble >= deadline)
                { throw new TimeoutException(diagnostic == null ? stage : stage + ": " + diagnostic()); }
                await UniTask.NextFrame();
            }
        }
    }
}
