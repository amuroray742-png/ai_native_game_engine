#nullable enable
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using Cysharp.Threading.Tasks;
using FMOD;
using FMOD.Studio;
using FMODUnity;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace AiNative.UnityCore.Audio.Tests
{
    public sealed class AudioPlaybackTests
    {
        [Test]
        public void BeforeStartup_PlaybackIsRejected()
        {
            IAudio audio = new AudioModule();
            Assert.Throws<InvalidOperationException>(() => audio.PlaySound(default));
            Assert.Throws<InvalidOperationException>(() => audio.PlayMusic(default));
            Assert.Throws<InvalidOperationException>(() => audio.StopMusic());
        }

        [UnityTest]
        public IEnumerator RealBanks_OverlapReplaceStopAndRestart() => UniTask.ToCoroutine(async () =>
        {
            string directory = Environment.GetEnvironmentVariable("AINATIVE_AUDIO_TEST_BANKS");
            if (string.IsNullOrEmpty(directory))
            {
                Assert.Ignore("Set AINATIVE_AUDIO_TEST_BANKS to a dedicated desktop bank directory.");
            }
            var banks = new List<Bank>();
            Core core = Core.Inst;
            core.RegisterModule(new AudioModule());
            IAudio audio = core.GetModule<IAudio>();
            Assert.Throws<InvalidOperationException>(() => core.GetModule<AudioModule>());
            var listener = new GameObject("FMOD test listener");
            try
            {
                listener.AddComponent<StudioListener>();
                foreach (string file in Directory.GetFiles(directory, "*.bank"))
                {
                    Assert.AreEqual(RESULT.OK, RuntimeManager.StudioSystem.loadBankFile(file, LOAD_BANK_FLAGS.NORMAL, out Bank bank), file);
                    banks.Add(bank);
                }

                EventReference sound = FindEvent(banks, oneShot: true);
                EventReference music = FindEvent(banks, oneShot: false);
                await core.RunAsync();
                audio.PlaySound(sound);
                audio.PlaySound(sound);
                audio.PlayMusic(music);
                Assert.AreEqual(2, Count(sound));
                Assert.AreEqual(1, Count(music));
                Assert.AreEqual(RESULT.OK, RuntimeManager.GetEventDescription(music).getInstanceList(out EventInstance[] playing));
                for (int frame = 0; frame < 120; frame++)
                {
                    Assert.AreEqual(RESULT.OK, playing[0].getPlaybackState(out PLAYBACK_STATE state));
                    if (state == PLAYBACK_STATE.PLAYING)
                    {
                        break;
                    }
                    await UniTask.NextFrame();
                }
                Assert.AreEqual(RESULT.OK, playing[0].getPlaybackState(out PLAYBACK_STATE actual));
                Assert.AreEqual(PLAYBACK_STATE.PLAYING, actual);
                Assert.Throws<ArgumentException>(() => audio.PlaySound(music));
                Assert.Throws<ArgumentException>(() => audio.PlayMusic(default));
                Assert.AreEqual(1, Count(music));

                audio.PlayMusic(music);
                Assert.AreEqual(1, Count(music));
                Assert.IsFalse(playing[0].isValid());
                audio.StopMusic();
                audio.StopMusic();
                Assert.AreEqual(0, Count(music));

                audio.PlayMusic(music);
                await core.CloseAsync();
                Assert.AreEqual(0, Count(sound));
                Assert.AreEqual(0, Count(music));
                Assert.Throws<InvalidOperationException>(() => audio.PlayMusic(music));
                await core.RunAsync();
                audio.PlayMusic(music);
                Assert.AreEqual(1, Count(music));
            }
            finally
            {
                await core.CloseAsync();
                for (int i = banks.Count - 1; i >= 0; i--)
                {
                    banks[i].unload();
                }
                UnityEngine.Object.Destroy(listener);
            }
        });

        private static EventReference FindEvent(List<Bank> banks, bool oneShot)
        {
            foreach (Bank bank in banks)
            {
                Assert.AreEqual(RESULT.OK, bank.getEventList(out EventDescription[] events));
                foreach (EventDescription description in events)
                {
                    Assert.AreEqual(RESULT.OK, description.is3D(out bool spatial));
                    Assert.AreEqual(RESULT.OK, description.isOneshot(out bool playsOnce));
                    Assert.AreEqual(RESULT.OK, description.getLength(out int milliseconds));
                    if (!spatial && playsOnce == oneShot && milliseconds >= 1000)
                    {
                        Assert.AreEqual(RESULT.OK, description.getID(out GUID guid));
                        return new EventReference { Guid = guid };
                    }
                }
            }
            throw new InvalidOperationException($"Test banks need a 2D event of at least one second with oneShot={oneShot}.");
        }

        private static int Count(EventReference reference)
        {
            Assert.AreEqual(RESULT.OK, RuntimeManager.StudioSystem.flushCommands());
            Assert.AreEqual(RESULT.OK, RuntimeManager.GetEventDescription(reference).getInstanceCount(out int count));
            return count;
        }
    }
}
