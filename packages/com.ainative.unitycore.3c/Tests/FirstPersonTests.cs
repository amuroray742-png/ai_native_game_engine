#nullable enable
using System;
using System.Collections;
using AiNative.UnityCore.Interfaces;
using AiNative.UnityCore.TestSupport;
using Cysharp.Threading.Tasks;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace AiNative.UnityCore.ThreeC.Tests
{
    public sealed class FirstPersonTests
    {
        [UnityTest]
        public IEnumerator RegisterDriveAndRelease() => UniTask.ToCoroutine(async () =>
        {
            PlaySession.ResetForPlay();
            Core core = Core.Inst;
            try
            {
                core.RegisterModule(new FirstPersonModule());
                await core.RunAsync();
                var controls = core.GetModule<IFirstPersonControls>();
                Vector2 step = controls.Motion(Vector2.up, yawDegrees: 0, seconds: 0.05f, metresPerSecond: 2);
                Assert.AreEqual(0.1f, step.y, 0.0001f);
                var look = controls.Look(Vector2.zero, new Vector2(100, 500), horizontalSensitivity: 0.01f,
                    pitchMin: -30, pitchMax: 30, yawLimit: 45);
                Assert.AreEqual(new Vector2(45, -30), look);
                Assert.Throws<InvalidOperationException>(() => core.RegisterModule(new FirstPersonModule()));
            }
            finally
            {
                await core.CloseAsync();
                PlaySession.ResetForPlay();
            }
            Assert.False(core.IsRunning);
        });

        [Test]
        public void BlockingOneAxisKeepsSlideAndFullBlockPreservesOrigin()
        {
            var controls = new FirstPersonModule();
            var motion = new Vector2(0.2f, 0.2f);
            Vector2 slide = controls.Slide(Vector2.zero, motion, (x, y) => x <= 0);
            Assert.AreEqual(0, slide.x);
            Assert.AreEqual(motion.y, slide.y, 0.0001f);
            Assert.AreEqual(Vector2.zero, controls.Slide(Vector2.zero, motion, (x, y) => false));
        }
    }
}
