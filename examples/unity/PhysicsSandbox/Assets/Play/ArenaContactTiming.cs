#if UNITY_EDITOR || AINATIVE_ACCEPTANCE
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
    internal static class ArenaContactTiming
    {
        private static float StickAt(string scenario, int seat, long tick, float velocityB)
        {
            if (tick < 30) { return 0; }
            if (scenario == "rechase")
            {
                if (tick < 117) { return seat == 0 ? 1 : -1; }
                // 首次迎面碰撞后，B 通过本机摇杆维持 2 m/s。A 先退开再追上。
                if (seat == 1) { return Mathf.Clamp((2f - velocityB) * .8f + .015f, -1, 1); }
                return tick < 154 ? -1 : 1;
            }
            if (seat == 1)
            {
                if (scenario == "head-on") { return -1; }
                if (scenario == "chase" && tick >= 66) { return .23f; }
                if (scenario == "wall") { return 1; }
                return 0;
            }
            if (scenario == "wall" && tick >= 183 && tick < 223) { return -1; }
            return 1;
        }

        internal static async UniTask Run(SandboxFrontend game, SandboxStick stick, string scenario, string output)
        {
            var session = game.Session;
            int seat = session.Seat!.Value;
            ulong a = session.MotionFrame!.Players.Single(p => p.Seat == 0).BodyId;
            ulong b = session.MotionFrame.Players.Single(p => p.Seat == 1).BodyId;
            var rect = (RectTransform)stick.transform;
            var pointer = new PointerEventData(EventSystem.current) { pointerId = 1 };
            var rows = new List<string> { "frame,time,authorityTick,predTick,shownTick,netTick,physical,endContact,shownGapM,predGapM,shownAX,shownBX,predAX,predBX,authAX,authBX,authAvx,authBvx,stickA,stickB,uplinkMs,downlinkMs,downlinkWaitMs,following,stickAZ,authAZ,authBZ,shownAZ,shownBZ,predAZ,predBZ,predAvx,predBvx,predAvz,predBvz" };
            long lastDrawTick = -1;
            var stepContacts = new Dictionary<long, bool>();
            void RecordStep(SandboxPredictedBodies world)
            {
                if (world.Tick > lastDrawTick) { stepContacts[world.Tick] = world.Touching(a, b); }
            }
            int lastFrame = -1;
            bool missing = false;
            bool changedDirection = false;
            QualitySettings.vSyncCount = 0;
            Application.targetFrameRate = 60;
            Application.runInBackground = true;
            void Rendered(ScriptableRenderContext context, Camera camera)
            {
                if (camera.cameraType != CameraType.Game || lastFrame == Time.frameCount) { return; }
                lastFrame = Time.frameCount;
                long tick = session.Tick!.Value;
                var world = session.LocalPrediction;
                if (world == null) { missing |= tick >= 24; return; }
                var pa = world.CurrentBodies.Single(body => body.Id == a);
                var pb = world.CurrentBodies.Single(body => body.Id == b);
                float value = StickAt(scenario, seat, tick, pb.Velocity.X);
                var direction = Vector2.right * value;
                if (scenario == "swerve" && tick >= 30)
                {
                    // 两球先近乎正面相向。A 横向拐开，B 松开摇杆，继续沿原方向滑行。
                    changedDirection |= seat == 0 ? pa.Position.X >= -3.65f : pb.Position.X <= 3.65f;
                    direction = seat == 0
                        ? (changedDirection ? Vector2.up : new Vector2(.996f, .09f))
                        : (changedDirection ? Vector2.zero : Vector2.left);
                }
                float radius = (rect.rect.width - stick.knob.rect.width) * .5f;
                pointer.position = RectTransformUtility.WorldToScreenPoint(null, rect.TransformPoint(rect.rect.center + direction * radius));
                ExecuteEvents.Execute(stick.gameObject, pointer, ExecuteEvents.pointerDownHandler);
                ExecuteEvents.Execute(stick.gameObject, pointer, ExecuteEvents.dragHandler);
                var aa = session.Bodies.Single(body => body.Id == a);
                var ab = session.Bodies.Single(body => body.Id == b);
                var sa = game.ArenaBody(a).position;
                var sb = game.ArenaBody(b).position;
                float radii = pa.Size.X + pb.Size.X;
                float shownGap = Vector3.Distance(sa, sb) - radii;
                float predGap = System.Numerics.Vector3.Distance(pa.Position, pb.Position) - radii;
                var players = session.MotionFrame!.Players;
                bool endContact = world.Touching(a, b);
                bool physical = endContact || stepContacts.Any(step => step.Key <= world.Tick && step.Value);
                stepContacts.Clear();
                lastDrawTick = world.Tick;
                rows.Add(FormattableString.Invariant($"{lastFrame},{Time.unscaledTimeAsDouble:R},{tick},{world.Tick},{game.PresentedTick(seat == 0 ? b : a):R},{game.NetworkPlaybackTick:R},{(physical ? 1 : 0)},{(endContact ? 1 : 0)},{shownGap:R},{predGap:R},{sa.x:R},{sb.x:R},{pa.Position.X:R},{pb.Position.X:R},{aa.Position.X:R},{ab.Position.X:R},{aa.Velocity.X:R},{ab.Velocity.X:R},{players[0].StickX},{players[1].StickX},{session.SimulatedLatency.UplinkMilliseconds},{session.SimulatedLatency.DownlinkMilliseconds},{session.SimulatedLatency.LastDownlinkSeconds * 1000:R},{(game.FollowsPrediction(seat == 0 ? b : a) ? 1 : 0)},{players[0].StickZ},{aa.Position.Z:R},{ab.Position.Z:R},{sa.z:R},{sb.z:R},{pa.Position.Z:R},{pb.Position.Z:R},{pa.Velocity.X:R},{pb.Velocity.X:R},{pa.Velocity.Z:R},{pb.Velocity.Z:R}"));
            }
            session.PredictionStepped += RecordStep;
            RenderPipelineManager.endCameraRendering += Rendered;
            try
            {
                int end = scenario == "swerve" ? 178 : scenario == "rechase" ? 315 : scenario == "wall" ? 345 : scenario == "chase" ? 165 : 127;
                await TwoClientRun.WaitUntilAsync(() => session.Tick >= end, "record ball contact timing", 30);
                File.WriteAllLines(Path.Combine(output, $"timing-{seat}.csv"), rows);
                if (missing) { throw new InvalidDataException("Missing prediction during the contact measurement."); }
            }
            finally
            {
                session.PredictionStepped -= RecordStep;
                RenderPipelineManager.endCameraRendering -= Rendered;
                ExecuteEvents.Execute(stick.gameObject, pointer, ExecuteEvents.pointerUpHandler);
            }
        }
    }
}
#endif
