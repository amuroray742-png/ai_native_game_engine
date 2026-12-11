#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AiNative.Unity.Multiplayer.Acceptance;
using Cysharp.Threading.Tasks;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.Rendering;

namespace AiNative.Examples.PhysicsPlay
{
    // Opt-in Windows two-Player run. A uses the gameplay joystick; B stays idle.
    internal static class ArenaContactSmoke
    {
        internal static async UniTask Run(SandboxFrontend game, SandboxStick stick, string scenario, string output)
        {
            if (scenario == "head-on" || scenario == "chase" || scenario == "wall")
            {
                await ArenaContactTiming.Run(game, stick, scenario, output);
                return;
            }
            if (scenario != "push" && scenario != "reverse") { throw new ArgumentException("Unknown contact scenario."); }
            var session = game.Session;
            int seat = session.Seat!.Value;
            ulong ball = session.MotionFrame!.Players.Single(p => p.Seat == 1).BodyId;
            var pointer = new PointerEventData(EventSystem.current) { pointerId = 1 };
            void Steer(float sign)
            {
                var rect = (RectTransform)stick.transform;
                var point = rect.rect.center + Vector2.right * sign * rect.rect.width * .5f;
                pointer.position = RectTransformUtility.WorldToScreenPoint(null, rect.TransformPoint(point));
                ExecuteEvents.Execute(stick.gameObject, pointer, ExecuteEvents.pointerDownHandler);
                ExecuteEvents.Execute(stick.gameObject, pointer, ExecuteEvents.dragHandler);
            }
            var rows = new List<string> { "frame,time,authorityTick,authorityX,authorityVx,predTick,predX,predVx,netTick,shownTick,shownX,contact,stickX,uplinkMs,downlinkMs,downlinkWaitMs,idleStickX,idleStickZ,following" };
            long firstImpact = -1;
            int lastFrame = -1;
            int missingFrames = 0;
            bool applied = false, released = false, reversed = false;
            long start = session.Tick!.Value;
            void Rendered(ScriptableRenderContext context, Camera camera)
            {
                if (camera.cameraType != CameraType.Game || lastFrame == Time.frameCount) { return; }
                lastFrame = Time.frameCount;
                var world = session.LocalPrediction;
                if (world == null || !session.CanSteer) { missingFrames++; return; }
                var authority = session.Bodies.Single(b => b.Id == ball);
                var forecast = world.CurrentBodies.Single(b => b.Id == ball);
                bool contact = world.Affected.Contains(ball);
                int stickX = session.MotionFrame!.Players.Single(p => p.Seat == 0).StickX;
                var idle = session.MotionFrame.Players.Single(p => p.Seat == 1);
                rows.Add(FormattableString.Invariant($"{lastFrame},{Time.unscaledTimeAsDouble:R},{session.Tick},{authority.Position.X:R},{authority.Velocity.X:R},{world.Tick},{forecast.Position.X:R},{forecast.Velocity.X:R},{game.NetworkPlaybackTick:R},{game.PresentedTick(ball):R},{game.ArenaBody(ball).position.x:R},{(contact ? 1 : 0)},{stickX},{session.SimulatedLatency.UplinkMilliseconds},{session.SimulatedLatency.DownlinkMilliseconds},{session.SimulatedLatency.LastDownlinkSeconds * 1000:R},{idle.StickX},{idle.StickZ},{(game.FollowsPrediction(ball) ? 1 : 0)}"));
                if (seat != 0)
                {
                    // Own the idle stick too, including when window focus changes during a run.
                    Steer(0);
                    return;
                }
                // A window focus change releases the game's pointer. The driver is holding the stick for this scenario.
                if (session.Tick >= start + 24 && (!applied || stick.Sample.x == 0))
                {
                    Steer(scenario == "reverse" && firstImpact >= 0 ? -1 : 1);
                    applied = true;
                }
                if (firstImpact < 0 && contact && applied)
                {
                    firstImpact = world.Tick;
                    if (scenario == "reverse") { Steer(-1); }
                }
                if (firstImpact >= 0 && !contact) { released = true; }
                if (stickX < 0) { reversed = true; }
            }
            Steer(0);
            RenderPipelineManager.endCameraRendering += Rendered;
            try
            {
                // Observe the full wall convergence while the court is still free of the first neutral drop.
                await TwoClientRun.WaitUntilAsync(() => session.Tick >= start + 288, "record contact", 30);
                File.WriteAllLines(Path.Combine(output, $"contact-{seat}.csv"), rows);
                if (missingFrames != 0) { throw new InvalidDataException($"Missing {missingFrames} rendered samples."); }
                if (seat == 0 && (!released || reversed != (scenario == "reverse")))
                { throw new InvalidDataException("A did not complete the contact and requested stick sequence."); }
            }
            finally
            {
                RenderPipelineManager.endCameraRendering -= Rendered;
                ExecuteEvents.Execute(stick.gameObject, pointer, ExecuteEvents.pointerUpHandler);
            }
        }
    }
}
