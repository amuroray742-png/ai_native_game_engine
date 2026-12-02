#nullable enable
using System;
using System.Collections.Generic;
using System.Threading;
using AiNative.UnityCore.Exceptions;
using AiNative.UnityCore.Interfaces;
using Cysharp.Threading.Tasks;
using FMOD;
using FMOD.Studio;
using FMODUnity;

namespace AiNative.UnityCore.Audio
{
    /// <summary>主线程播放已加载 Bank 中的二维事件。调用方负责 Bank 的生命周期。</summary>
    public sealed class AudioModule : IModule, IAudio
    {
        // One-shot 实例交给 FMOD 自然回收，保留句柄以便关局时提前停止。
        private readonly List<EventInstance> _effects = new List<EventInstance>();
        private EventInstance _music;
        private ICore? _core;

        public string GetModuleName() => nameof(AudioModule);

        public void OnRegister(ICore core)
        {
            core.RegisterInterface<IAudio, AudioModule>(this);
        }

        public UniTask<UniCoreException?> Initialize(ICore core, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _core = core;
            return UniTask.FromResult<UniCoreException?>(null);
        }

        public void AfterInitialize(ICore core) { }

        public UniTask<UniCoreException?> Start(ICore core, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return UniTask.FromResult<UniCoreException?>(null);
        }

        public void AfterStart(ICore core) { }

        /// <inheritdoc/>
        public void PlaySound(EventReference sound)
        {
            EventDescription description = Get2DEvent(sound);
            Check(description.isOneshot(out bool oneShot), "inspect sound");
            if (!oneShot)
            {
                throw new ArgumentException($"Sound must be a one-shot event: {sound}", nameof(sound));
            }

            _effects.RemoveAll(effect => !effect.isValid());
            EventInstance effect = StartEvent(description);
            Check(effect.release(), "release one-shot");
            _effects.Add(effect);
        }

        /// <inheritdoc/>
        public void PlayMusic(EventReference music)
        {
            EventInstance next = StartEvent(Get2DEvent(music));
            try
            {
                StopAndReleaseMusic();
            }
            catch
            {
                next.stop(FMOD.Studio.STOP_MODE.IMMEDIATE);
                next.release();
                throw;
            }
            _music = next;
        }

        /// <inheritdoc/>
        public void StopMusic()
        {
            RequireRunning();
            StopAndReleaseMusic();
        }

        public void Shut(ICore core)
        {
            _core = null;
            StopAndReleaseMusic();
            foreach (EventInstance effect in _effects)
            {
                // 已 release 的短音效可能在音频线程上刚好播完。
                RESULT result = effect.stop(FMOD.Studio.STOP_MODE.IMMEDIATE);
                if (result != RESULT.ERR_INVALID_HANDLE)
                {
                    Check(result, "stop one-shot");
                }
            }
            _effects.Clear();
        }

        private EventDescription Get2DEvent(EventReference reference)
        {
            RequireRunning();
            if (reference.Guid.IsNull)
            {
                throw new ArgumentException("Select an FMOD Studio event.", nameof(reference));
            }
            EventDescription description = RuntimeManager.GetEventDescription(reference);
            Check(description.is3D(out bool spatial), "inspect event");
            if (spatial)
            {
                throw new ArgumentException($"Expected a 2D event: {reference}", nameof(reference));
            }
            return description;
        }

        private void RequireRunning()
        {
            if (_core == null || !_core.IsRunning)
            {
                throw new InvalidOperationException("Audio playback requires a running UnityCore.");
            }
        }

        private static EventInstance StartEvent(EventDescription description)
        {
            Check(description.createInstance(out EventInstance instance), "create event");
            RESULT result = instance.start();
            if (result != RESULT.OK)
            {
                instance.release();
                Check(result, "start event");
            }
            return instance;
        }

        private void StopAndReleaseMusic()
        {
            if (_music.isValid())
            {
                Check(_music.stop(FMOD.Studio.STOP_MODE.IMMEDIATE), "stop music");
                Check(_music.release(), "release music");
            }
            _music = default;
        }

        private static void Check(RESULT result, string operation)
        {
            if (result != RESULT.OK)
            {
                throw new InvalidOperationException($"FMOD failed to {operation}: {result}");
            }
        }
    }
}
