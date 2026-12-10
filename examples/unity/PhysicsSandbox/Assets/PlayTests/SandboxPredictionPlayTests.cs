#nullable enable
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using AiNative.Examples.PhysicsPlay;
using AiNative.Hosting;
using AiNative.Unity.Multiplayer;
using AiNative.Multiplayer.Protocol.Messages;
using AiNative.Multiplayer.Protocol.Serialization;
using AiNative.Multiplayer.Protocol.Wire;
using AiNative.Physics;
using AiNative.Physics.Jolt;
using AiNative.PhysicsSandbox.Multiplayer.Protocol;
using AiNative.UnityCore.Network;
using Cysharp.Threading.Tasks;
using Google.Protobuf;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;
using V = System.Numerics.Vector3;
using Q = System.Numerics.Quaternion;
using Action = AiNative.PhysicsSandbox.Multiplayer.Protocol.Wire.Action;
using Object = UnityEngine.Object;

namespace AiNative.Examples.PhysicsPlayTests
{
    public sealed class SandboxPredictionPlayTests
    {
        private sealed class Link : IMessageClient, IMessageConnection
        {
            public Guid Epoch = Guid.NewGuid(), Room = Guid.NewGuid(), Player = Guid.NewGuid();
            public readonly List<ClientEnvelope> Requests = new List<ClientEnvelope>();
            public event MessageReceivedHandler? MessageReceived;
            public event System.Action<DisconnectReason>? Disconnected;
            public UniTask<IMessageConnection> ConnectAsync(string host, int port, CancellationToken token = default) =>
                UniTask.FromResult<IMessageConnection>(this);
            public UniTask SendAsync(byte[] bytes)
            {
                Assert.True(MultiplayerCodec.TryDecode(bytes, MessageDirection.ClientToServer, out var frame, out _));
                Requests.Add(frame!);
                return UniTask.CompletedTask;
            }
            public UniTask CloseAsync() { Disconnected?.Invoke(DisconnectReason.LocalClose); return UniTask.CompletedTask; }
            public MatchRef Match => new MatchRef { RoomId = WireUuid.Encode(Room), ControlEpoch = WireUuid.Encode(Epoch) };
            public void Receive(ClientEnvelope frame, bool reply)
            {
                if (reply) { frame.RequestId = Requests.Last(request => request.Ping == null).RequestId; }
                frame.ProtocolVersion = MultiplayerCodec.Version;
                MessageReceived!(MultiplayerCodec.Encode(frame, MessageDirection.ServerToClient));
            }
            public void Hello(int generation = 1, bool resume = false)
            {
                var welcome = new Welcome { ControlEpoch = WireUuid.Encode(Epoch), PlayerId = WireUuid.Encode(Player),
                    ConnectionGeneration = generation, ResumeToken = "sandbox-fixture" };
                if (resume) { welcome.ActiveMatch = Match; } else { welcome.ActiveMatchNull = true; }
                Receive(new ClientEnvelope { Welcome = welcome }, true);
            }
            public void JsonFrame(int tick, int processed, bool reply, int? revision = null, string? visibleEvent = null)
            {
                var config = ByteString.CopyFrom(JsonData.Bytes(w =>
                {
                    w.WriteStartObject();
                    w.WriteNumber("hostSeat", 0); w.WriteNumber("minPlayers", 1); w.WriteNumber("maxPlayers", 2);
                    w.WriteString("startMode", "full");
                    w.WriteStartArray("events");
                    if (visibleEvent != null) { w.WriteStringValue(visibleEvent); }
                    w.WriteEndArray(); w.WriteEndObject();
                }));
                Snapshot(ByteString.CopyFromUtf8("0"), config, tick, processed, reply, revision);
            }
            public void Snapshot(IReadOnlyList<ObservedBody> bodies, long tick, long processed, bool reply) =>
                Snapshot(SandboxWire.EncodeWorld(bodies, 1, false, prediction: true), ByteString.Empty, tick, processed, reply);
            public void Snapshot(ByteString observation, ByteString configuration, long tick, long processed, bool reply, long? revision = null)
            {
                var frame = new RoomSnapshot { Match = Match, Status = "Running", Tick = tick, Seat = 0, Revision = revision ?? tick + 2,
                    Players = new RoomPlayers(), Configuration = configuration, EndReasonNull = true,
                    LastRequestSequence = processed, LastCommandResultNull = true,
                    Observation = observation };
                frame.Players.Items.Add(new RoomPlayer { PlayerId = WireUuid.Encode(Player), Seat = 0, Online = true });
                Receive(new ClientEnvelope { RoomSnapshot = frame }, reply);
            }
            public void Ack(long sequence, bool accepted, long tick)
            {
                var result = new CommandResult { Match = Match, RequestSequence = sequence, Accepted = accepted,
                    Consumed = true, Tick = tick, Revision = tick + 2, InputSequence = sequence,
                    Code = accepted ? "Ok" : "RuleRejected" };
                if (accepted) { result.RuleErrorNull = true; } else { result.RuleError = "Denied"; }
                Receive(new ClientEnvelope { RequestId = Requests.Last(r => r.SubmitCommand?.RequestSequence == sequence).RequestId, CommandResult = result }, false);
            }
        }

        private sealed class Counter : IDisposable
        {
            public int Score;
            public Counter(int score) { Score = score; }
            public void Dispose() { }
        }

        [UnityTest]
        public IEnumerator ReducingDelayKeepsWireOrderAndDisconnectDiscardsQueuedFrames()
        {
            var link = new Link();
            using var client = new SandboxRemoteSession(link);
            yield return client.ConnectAsync("fixture", 1).ToCoroutine();
            link.Hello();
            client.SimulatedUplinkMs = 100;
            client.PollUplinkLatency();
            client.SimulatedUplinkMs = 0;
            var create = client.CreateRoomAsync();
            client.UpdateNetwork();
            Assert.AreEqual(1, link.Requests.Count, "Only Hello should have reached the wire.");
            yield return new WaitForSecondsRealtime(.12f);
            client.UpdateNetwork();
            yield return create.ToCoroutine();
            Assert.NotNull(link.Requests[1].Ping);
            Assert.NotNull(link.Requests[2].CreateRoom);

            client.SimulatedUplinkMs = 100;
            link.Receive(new ClientEnvelope { Ping = new Heartbeat { Nonce = 19 } }, false);
            yield return client.DisconnectAsync().ToCoroutine();
            client.SimulatedUplinkMs = 0;
            yield return client.ConnectAsync("another-gateway", 2).ToCoroutine();
            yield return new WaitForSecondsRealtime(.12f);
            client.UpdateNetwork();
            Assert.AreEqual(4, link.Requests.Count);
            Assert.NotNull(link.Requests[3].Hello);
        }

        [UnityTest]
        public IEnumerator DownlinkDelaysWelcomeAndGameplayInOrderAndClearsOnDisconnect()
        {
            var link = new Link();
            using var client = new SandboxRemoteSession(link) { SimulatedDownlinkMs = 100 };
            yield return client.ConnectAsync("fixture", 1).ToCoroutine();
            link.Hello();
            client.SimulatedDownlinkMs = 0;
            link.Receive(new ClientEnvelope { Ping = new Heartbeat { Nonce = 19 } }, false);
            Assert.False(client.Welcomed);
            Assert.False(link.Requests.Any(request => request.Pong != null));
            yield return new WaitForSecondsRealtime(.12f);
            client.UpdateNetwork();
            Assert.True(client.Welcomed);
            Assert.True(link.Requests.Any(request => request.Pong?.Nonce == 19));
            yield return client.CreateRoomAsync().ToCoroutine();

            using var world = new JoltWorldFactory().Create();
            world.Add(new BodyDefinition(2, ShapeKind.Sphere, true, new V(.5f), new V(0, 3, 0), Q.Identity));
            client.SimulatedDownlinkMs = 500;
            link.Snapshot(world.GetBodies(), 100, 0, true);
            Assert.IsNull(client.Tick);
            yield return new WaitForSecondsRealtime(.51f);
            client.UpdateNetwork();
            Assert.AreEqual(100, client.Tick);
            yield return client.PushHorizontalAsync(2, new V(-.6f, 0, .8f)).ToCoroutine();
            var command = SandboxWire.ReadCommand(link.Requests.Last().SubmitCommand.Command);
            Assert.GreaterOrEqual(command.PushTick, 130, "Synthetic downlink must not backdate the actual click");
            Assert.AreEqual(new V(-.6f, 0, .8f), SandboxWire.PushImpulse(SandboxInputFrame.Actions(command).Single()));
            var predicted = client.PredictThrough(101)![0];
            Assert.Less(predicted.Position.X, 0);
            Assert.Greater(predicted.Position.Z, 0);
            link.Ack(1, true, 131);
            Assert.Zero(client.LastRequestSequence);
            yield return client.DisconnectAsync().ToCoroutine();
            client.SimulatedDownlinkMs = 0;
            yield return client.ConnectAsync("other-gateway", 2).ToCoroutine();
            link.Hello(2);
            yield return new WaitForSecondsRealtime(.51f);
            client.UpdateNetwork();
            Assert.Zero(client.LastRequestSequence);
            Assert.IsNull(client.LastAppliedTick);
        }

        [UnityTest]
        public IEnumerator MovingBallReachesNearbyBoxBeforeItMovesWith350msDownlink()
        {
            var link = new Link();
            using var client = new SandboxRemoteSession(link);
            yield return client.ConnectAsync("fixture", 1).ToCoroutine();
            link.Hello();
            yield return client.CreateRoomAsync().ToCoroutine();
            using var server = new JoltWorldFactory().Create();
            server.Add(new BodyDefinition(2, ShapeKind.Sphere, true, new V(.25f), V.Zero, Q.Identity));
            server.Add(new BodyDefinition(3, ShapeKind.Box, true, new V(.25f), V.UnitX, Q.Identity));
            server.ApplyImpulse(2, V.UnitX);
            client.SimulatedDownlinkMs = 350;
            link.Snapshot(server.GetBodies(), 100, 0, true);
            yield return new WaitForSecondsRealtime(.36f);
            client.UpdateNetwork();
            yield return client.SubmitAsync(Action.PushX, 2).ToCoroutine();
            var playback = new SandboxObserverPlayback();
            Pose ball = new Pose(Vector3.zero, Quaternion.identity), box = new Pose(Vector3.right, Quaternion.identity);
            for (int step = 1; step <= 30; step++)
            {
                var poses = client.PredictThrough(100 + step);
                playback.BeginDraw(step / 60d, 100 + step, poses, client.LocalPrediction);
                ball = playback.Present(0, client.Bodies[0], new Pose(Vector3.zero, Quaternion.identity), ball, 1);
                box = playback.Present(1, client.Bodies[1], new Pose(Vector3.right, Quaternion.identity), box, 1);
                if (step == 1) { Assert.That(ball.position.x, Is.InRange(.01f, .04f)); }
                if (box.position.x > 1.001f)
                {
                    Assert.Less(box.position.x - ball.position.x - .5f, .02f, "First box motion must coincide with contact.");
                    yield break;
                }
            }
            Assert.Fail("The predicted ball never moved the box.");
        }

        [UnityTest]
        public IEnumerator PartialDownlinkSnapshotKeepsTheRemainingClickAtItsOriginalStep()
        {
            var link = new Link();
            using var client = new SandboxRemoteSession(link);
            yield return client.ConnectAsync("fixture", 1).ToCoroutine();
            link.Hello();
            yield return client.CreateRoomAsync().ToCoroutine();
            using var initial = new JoltWorldFactory().Create();
            initial.Add(new BodyDefinition(2, ShapeKind.Sphere, true, new V(.5f), V.Zero, Q.Identity));
            client.SimulatedDownlinkMs = 100;
            link.Snapshot(initial.GetBodies(), 100, 0, true);
            yield return new WaitForSecondsRealtime(.11f);
            client.UpdateNetwork();
            yield return client.SubmitAsync(Action.PushX, 2).ToCoroutine();
            yield return new WaitForSecondsRealtime(.10f);
            yield return client.SubmitAsync(Action.PushX, 2).ToCoroutine();
            long[] steps = link.Requests.Where(r => r.SubmitCommand != null)
                .Select(r => SandboxWire.ReadCommand(r.SubmitCommand.Command).TargetTick).ToArray();
            Assert.AreEqual(2, steps.Length);
            Assert.Greater(steps[1], steps[0] + 1);
            var local = client.PredictThrough(steps[1] + 2)![0];
            float originalX = local.Position.X;

            // A correction to the base position must reach the new world. Its velocity
            // already includes the first push; only the second one remains to replay.
            using var server = new JoltWorldFactory().Create();
            server.Add(new BodyDefinition(2, ShapeKind.Sphere, true, new V(.5f), new V(5, 0, 0), Q.Identity));
            for (long tick = 101; tick <= steps[0] + 1; tick++)
            {
                if (tick == steps[0]) { server.ApplyImpulse(2, V.UnitX); }
                server.Step(1f / 60);
            }
            client.SimulatedDownlinkMs = 0;
            link.Ack(1, true, steps[0]);
            link.Snapshot(server.GetBodies(), steps[0] + 1, 1, false);
            var replayed = client.PredictThrough(steps[1] + 2)![0];
            Assert.That(replayed.Position.X, Is.EqualTo(originalX + 5).Within(.001f));
        }

        [UnityTest]
        public IEnumerator RejectedPipelinedWriteDrainsRepliesAndRecoversTheServersSequence()
        {
            var link = new Link();
            using var client = new SandboxRemoteSession(link);
            yield return client.ConnectAsync("fixture", 1).ToCoroutine();
            link.Hello();
            yield return client.CreateRoomAsync().ToCoroutine();
            using var world = new JoltWorldFactory().Create();
            world.Add(new BodyDefinition(2, ShapeKind.Sphere, true, new V(.5f), V.Zero, Q.Identity));
            link.Snapshot(world.GetBodies(), 0, 0, true);
            yield return client.SubmitAsync(Action.PushX, 2).ToCoroutine();
            yield return client.SubmitAsync(Action.PushX, 2).ToCoroutine();
            var first = link.Requests.Single(r => r.SubmitCommand?.RequestSequence == 1);
            // A later write can be rate-limited before the previous Worker reply has returned.
            link.Receive(new ClientEnvelope { Error = new Error { MatchNull = true, Code = "RateLimited" } }, true);
            Assert.True(client.Welcomed);
            Assert.False(client.CanPush);
            Assert.False(link.Requests.Any(r => r.GetRoom != null));
            link.Ack(1, true, 1);
            Assert.NotNull(link.Requests.Last().GetRoom);
            string refresh = link.Requests.Last().RequestId;
            link.Receive(new ClientEnvelope { Error = new Error { MatchNull = true, Code = "RateLimited" } }, true);
            Assert.True(client.Welcomed);
            Assert.False(client.CanPush);
            yield return new WaitForSecondsRealtime(.2f);
            Assert.AreEqual(2, link.Requests.Count(r => r.GetRoom != null && r.RequestId == refresh));
            link.Snapshot(world.GetBodies(), 1, 1, true);
            Assert.True(client.CanPush);
            yield return client.SubmitAsync(Action.PushX, 2).ToCoroutine();
            Assert.AreEqual(2, link.Requests.Last().SubmitCommand.RequestSequence);
            yield return client.DisconnectAsync().ToCoroutine();
            yield return client.ConnectAsync("fixture", 1).ToCoroutine();
            link.Hello(2, resume: true);
            link.Snapshot(world.GetBodies(), 2, 2, true);
            Assert.True(client.CanPush);
            link.Receive(new ClientEnvelope { RequestId = first.RequestId, Error = new Error { Code = "Busy", MatchNull = true } }, false);
            yield return client.SubmitAsync(Action.PushX, 2).ToCoroutine();
            Assert.AreEqual(3, link.Requests.Last().SubmitCommand.RequestSequence);
        }

        [UnityTest]
        public IEnumerator UplinkProbeUsesGatewayArrivalAndDoesNotFinishAnOutstandingRoomRequest()
        {
            var link = new Link();
            using var client = new SandboxRemoteSession(link);
            yield return client.ConnectAsync("fixture", 1).ToCoroutine();
            link.Hello();
            yield return client.CreateRoomAsync().ToCoroutine();
            client.PollUplinkLatency();
            long sent = link.Requests.Last().Ping.Nonce;
            void Pong(long nonce, long? gatewayTime)
            {
                var pong = new Heartbeat { Nonce = nonce };
                if (gatewayTime.HasValue) { pong.GatewayReceivedUnixMs = gatewayTime.Value; }
                link.Receive(new ClientEnvelope { RequestId = MultiplayerCodec.UplinkProbeRequestId, Pong = pong }, false);
            }
            Pong(sent - 1, sent);
            Assert.IsNull(client.UplinkMilliseconds);
            yield return new WaitForSecondsRealtime(.05f);
            Pong(sent, sent + 3);
            Assert.AreEqual(3, client.UplinkMilliseconds);
            Assert.True(client.Busy);
            yield return client.DisconnectAsync().ToCoroutine();
            Assert.IsNull(client.UplinkMilliseconds);
            yield return client.ConnectAsync("other-gateway", 2).ToCoroutine();
            link.Hello(2);
            client.PollUplinkLatency();
            long next = link.Requests.Last().Ping.Nonce;
            Pong(next, next + 60000);
            Assert.IsNull(client.UplinkMilliseconds);
            Assert.True(client.Welcomed);
            yield return client.ConnectAsync("legacy-gateway", 3).ToCoroutine();
            link.Hello(3);
            client.PollUplinkLatency();
            Pong(link.Requests.Last().Ping.Nonce, null);
            Assert.IsNull(client.UplinkMilliseconds);
            Assert.True(client.Welcomed);
        }

        [UnityTest]
        public IEnumerator RoomButtonSwitchesOnlyLocalPredictionDuringPlay()
        {
            yield return UnityEngine.SceneManagement.SceneManager.LoadSceneAsync("PhysicsSandbox");
            double deadline = Time.realtimeSinceStartupAsDouble + 30;
            while (Object.FindFirstObjectByType<SandboxFrontView>() == null && Time.realtimeSinceStartupAsDouble < deadline)
            { yield return null; }
            var view = Object.FindFirstObjectByType<SandboxFrontView>();
            Assert.NotNull(view);
            var frontend = Object.FindFirstObjectByType<SandboxFrontend>();
            var link = new Link();
            frontend.Online(link);
            try
            {
                var client = frontend.Session;
                yield return client.ConnectAsync("fixture", 1).ToCoroutine();
                link.Hello();
                yield return client.JoinRoomAsync(link.Epoch.ToString("D"), link.Room.ToString("D")).ToCoroutine();
                using var world = new JoltWorldFactory().Create();
                world.Add(new BodyDefinition(2, ShapeKind.Sphere, true, new V(.5f), V.Zero, Q.Identity));
                link.Snapshot(world.GetBodies(), 0, 0, true);
                Assert.True(view.prediction.isActiveAndEnabled);
                var label = view.prediction.GetComponentInChildren<UnityEngine.UI.Text>();
                view.prediction.onClick.Invoke();
                Assert.AreEqual("本地预测：关", label.text);
                view.pushX.onClick.Invoke();
                frontend.Update();
                Assert.IsNull(client.LocalPrediction);
                view.prediction.onClick.Invoke();
                Assert.AreEqual("本地预测：开", label.text);
                Assert.NotNull(client.LocalPrediction);
                Assert.AreEqual(1, link.Requests.Count(frame => frame.SubmitCommand != null));
            }
            finally { frontend.enabled = false; }
            var app = Object.FindFirstObjectByType<SandboxApplication>();
            while (!app.Idle && Time.realtimeSinceStartupAsDouble < deadline) { yield return null; }
            Assert.True(app.Idle);
        }

        [UnityTest]
        public IEnumerator TwoButtonsInOneSampleUseOneFutureServerStep()
        {
            var link = new Link();
            using var client = new SandboxRemoteSession(link);
            yield return client.ConnectAsync("fixture", 1).ToCoroutine();
            link.Hello();
            yield return client.JoinRoomAsync(link.Epoch.ToString("D"), link.Room.ToString("D")).ToCoroutine();
            using var world = new JoltWorldFactory().Create();
            world.Add(new BodyDefinition(2, ShapeKind.Box, true, new V(.5f), V.Zero, Q.Identity));
            link.Snapshot(world.GetBodies(), 100, 0, true);
            client.PressButton(Action.PushX, 2);
            client.PressButton(Action.PushY, 2);
            client.UpdateNetwork();
            var request = link.Requests.Single(message => message.SubmitCommand != null).SubmitCommand;
            var frame = SandboxWire.ReadCommand(request.Command);
            Assert.True(request.ScheduledInput);
            Assert.Greater(frame.TargetTick, 100);
            CollectionAssert.AreEqual(new[] { Action.PushX, Action.PushY }, SandboxInputFrame.Actions(frame).Select(a => a.Action));
            Assert.NotNull(client.LocalPrediction);
        }

        [UnityTest]
        public IEnumerator ArenaStickChangesDirectionImmediatelyAndConfirmedHoldPredictsUntilRelease()
        {
            var link = new Link();
            var held = new AiNative.PhysicsSandbox.Multiplayer.Protocol.Wire.Command
                { Buttons = SandboxInputFrame.MoveMask, StickX = 100 };
            using var client = new SandboxRemoteSession(link, readHeldInput: () => held);
            yield return client.ConnectAsync("fixture", 1).ToCoroutine();
            link.Hello();
            yield return client.JoinRoomAsync(link.Epoch.ToString("D"), link.Room.ToString("D")).ToCoroutine();
            using var server = AiNative.PhysicsSandbox.ArenaSimulation.Create(new JoltWorldFactory(),
                new[] { 0, 1, 2, 3 }, 42, new AiNative.PhysicsSandbox.ArenaRules());
            var world = SandboxWire.CreateWorld(server.Bodies, 1, false, prediction: true, arena: true);
            foreach (var seat in server.Players)
            {
                world.Players.Add(new AiNative.PhysicsSandbox.Multiplayer.Protocol.Wire.ArenaSeat
                    { Seat = seat.Seat, BodyId = seat.BodyId, Lives = 5 });
            }
            link.Snapshot(world.ToByteString(), ByteString.Empty, 100, 0, true);
            Assert.True(client.ArenaMatch && client.CanSteer);
            long? jumpTarget = client.ArenaInputTarget;
            Assert.Greater(jumpTarget, client.Tick);
            client.PressButton(Action.Jump);
            Assert.AreEqual(jumpTarget, client.ArenaInputTarget);
            Assert.False(link.Requests.Any(r => r.SubmitCommand != null));
            client.UpdateNetwork();
            held.StickX = 0;
            held.StickZ = 50;
            long? turnTarget = client.ArenaInputTarget;
            client.UpdateNetwork();
            var sent = link.Requests.Where(r => r.SubmitCommand != null)
                .Select(r => SandboxWire.ReadCommand(r.SubmitCommand.Command)).ToArray();
            Assert.AreEqual(2, sent.Length, "Turning is a new complete input, even before the periodic resend.");
            Assert.AreEqual(jumpTarget, sent[0].TargetTick);
            Assert.AreEqual(turnTarget, sent[1].TargetTick);
            Assert.AreEqual(100, sent[0].StickX);
            Assert.AreEqual(SandboxInputFrame.MoveMask | SandboxInputFrame.JumpMask, sent[0].Buttons);
            Assert.AreEqual(SandboxInputFrame.MoveMask, sent[1].Buttons);
            Assert.AreEqual(50, sent[1].StickZ);
            Assert.Greater(sent[1].TargetTick, sent[0].TargetTick);
            Assert.False(sent[1].HasTarget || sent[1].HasPushTick);
            var id = world.Players[0].BodyId;
            long tick = sent[1].TargetTick;
            world.Players[0].StickZ = 50;
            link.Ack(1, true, tick);
            link.Ack(2, true, tick);
            link.Snapshot(world.ToByteString(), ByteString.Empty, tick, 2, false);
            var moving = client.PredictThrough(tick + 4)!.Single(body => body.Id == id);
            Assert.Greater(moving.Velocity.Z, .1f, "The acknowledged stick still applies force on each predicted step.");

            held.StickZ = 0;
            held.Buttons = 0;
            client.UpdateNetwork();
            var release = SandboxWire.ReadCommand(link.Requests.Last(r => r.SubmitCommand != null).SubmitCommand.Command);
            Assert.AreEqual(0UL, release.Buttons);
            Assert.AreEqual(0, release.StickZ);
            world.Players[0].StickZ = 0;
            link.Ack(3, true, release.TargetTick);
            link.Snapshot(world.ToByteString(), ByteString.Empty, release.TargetTick + 10, 3, false);
            client.UpdateNetwork();
            Assert.AreEqual(3, link.Requests.Count(r => r.SubmitCommand != null));
            Assert.NotNull(client.PredictThrough(release.TargetTick + 12), "An idle arena ball continues predicting inertia.");
            Assert.AreEqual(release.TargetTick + 12, client.PredictedBallTick);
        }

        [UnityTest]
        public IEnumerator ProvisionalVictoryFreezesPredictionAndARevisionKeepsPastInputAtItsTarget()
        {
            var link = new Link();
            var held = new AiNative.PhysicsSandbox.Multiplayer.Protocol.Wire.Command
                { Buttons = SandboxInputFrame.MoveMask, StickX = 100 };
            using var client = new SandboxRemoteSession(link, readHeldInput: () => held);
            yield return client.ConnectAsync("fixture", 1).ToCoroutine();
            link.Hello();
            yield return client.JoinRoomAsync(link.Epoch.ToString("D"), link.Room.ToString("D")).ToCoroutine();
            using var arena = AiNative.PhysicsSandbox.ArenaSimulation.Create(new JoltWorldFactory(),
                new[] { 0, 1 }, 42, new AiNative.PhysicsSandbox.ArenaRules());
            var live = SandboxWire.CreateWorld(arena.Bodies, 1, false, prediction: true, arena: true);
            foreach (var player in arena.Players)
            {
                live.Players.Add(new AiNative.PhysicsSandbox.Multiplayer.Protocol.Wire.ArenaSeat
                    { Seat = player.Seat, BodyId = player.BodyId, Lives = player.Seat == 0 ? 5 : 1 });
            }
            link.Snapshot(live.ToByteString(), ByteString.Empty, 0, 0, true);
            client.UpdateNetwork();
            Assert.NotNull(client.PredictThrough(3));

            Assert.AreEqual(3L, client.PredictedBallTick);
            Assert.AreEqual(0L, client.Tick);

            var deciding = live.Clone();
            deciding.Players[0].StickX = 50;
            deciding.Players[1].Lives = 0;
            deciding.Players[1].BodyId = 0;
            link.Snapshot(deciding.ToByteString(), ByteString.Empty, 4, 0, false);
            Assert.True(client.PredictionEnabled, "The player's preference survives the temporary freeze.");
            Assert.True(client.ArenaStopped);
            Assert.False(client.CanSteer);
            Assert.IsNull(client.ArenaInputTarget);
            Assert.IsNull(client.PredictThrough(10));
            Assert.IsNull(client.PredictedBallTick);
            link.Snapshot(live.ToByteString(), ByteString.Empty, 5, 0, false);
            Assert.False(client.ArenaStopped);
            Assert.True(client.CanSteer);
            Assert.Less(Math.Abs(client.PredictThrough(10)!.Single(b => b.Id == live.Players[0].BodyId).Velocity.X), .1f,
                "An older unacknowledged input must not be moved beyond a newer authoritative state.");
            Assert.AreEqual(1, link.Requests.Count(r => r.SubmitCommand != null));
        }

        [UnityTest]
        public IEnumerator ArenaJumpAtTheEdgeOfTheWindowUsesItsExactServerStep()
        {
            foreach (int lead in new[] { 55, 60 })
            {
                var link = new Link();
                using var client = new SandboxRemoteSession(link, inputSlackSteps: lead);
                yield return client.ConnectAsync("fixture", 1).ToCoroutine();
                link.Hello();
                yield return client.JoinRoomAsync(link.Epoch.ToString("D"), link.Room.ToString("D")).ToCoroutine();
                using var arena = AiNative.PhysicsSandbox.ArenaSimulation.Create(new JoltWorldFactory(),
                    new[] { 0, 1 }, 42, new AiNative.PhysicsSandbox.ArenaRules());
                var world = SandboxWire.CreateWorld(arena.Bodies, 1, false, prediction: true, arena: true);
                foreach (var seat in arena.Players)
                {
                    world.Players.Add(new AiNative.PhysicsSandbox.Multiplayer.Protocol.Wire.ArenaSeat
                        { Seat = seat.Seat, BodyId = seat.BodyId, Lives = 5 });
                }
                link.Snapshot(world.ToByteString(), ByteString.Empty, 0, 0, true);
                // At the edge of the lead window the paced clock has already simulated the preceding tick.
                Assert.Less(client.PredictThrough(lead - 1)!.Single(b => b.Id == arena.Players[0].BodyId).Velocity.Y, .2f);
                client.PressButton(Action.Jump);
                client.UpdateNetwork();
                var command = SandboxWire.ReadCommand(link.Requests.Single(r => r.SubmitCommand != null).SubmitCommand.Command);
                Assert.AreEqual(lead, command.TargetTick);
                ulong id = arena.Players[0].BodyId;
                Assert.Less(client.PredictThrough(lead - 1)!.Single(b => b.Id == id).Velocity.Y, .2f);
                var jumped = client.PredictThrough(lead)!.Single(b => b.Id == id);
                for (int tick = 1; tick <= lead; tick++) { arena.Step(tick == lead ? 1 : 0); }
                Assert.Less(V.Distance(jumped.Position, arena.Bodies.Single(b => b.Id == id).Position), .001f);
                Assert.Greater(jumped.Velocity.Y, 1f);
                // A newer snapshot can precede the late command. It must not apply that jump a second time.
                link.Snapshot(world.ToByteString(), ByteString.Empty, lead + 1, 0, false);
                yield return null;
                Assert.Less(client.PredictThrough(lead + 2)!.Single(b => b.Id == id).Velocity.Y, .2f);
            }
        }

        [UnityTest]
        public IEnumerator ArenaMatchingHistoryKeepsLiveWorldAndVelocityMismatchReplaysOnlyTheOverlap()
        {
            var link = new Link();
            using var client = new SandboxRemoteSession(link);
            yield return client.ConnectAsync("fixture", 1).ToCoroutine();
            link.Hello();
            yield return client.JoinRoomAsync(link.Epoch.ToString("D"), link.Room.ToString("D")).ToCoroutine();
            using var arena = AiNative.PhysicsSandbox.ArenaSimulation.Create(new JoltWorldFactory(),
                new[] { 0, 1 }, 42, new AiNative.PhysicsSandbox.ArenaRules());
            var initial = SandboxWire.CreateWorld(arena.Bodies, 1, false, prediction: true, arena: true);
            foreach (var player in arena.Players)
            {
                initial.Players.Add(new AiNative.PhysicsSandbox.Multiplayer.Protocol.Wire.ArenaSeat
                    { Seat = player.Seat, BodyId = player.BodyId, Lives = player.Lives });
            }
            link.Snapshot(initial.ToByteString(), ByteString.Empty, 0, 0, true);
            var third = SandboxWire.CreateWorld(client.PredictThrough(3)!, 1, false, prediction: true, arena: true);
            third.Players.Add(initial.Players);
            var live = client.LocalPrediction;
            client.PredictThrough(8);
            link.Snapshot(third.ToByteString(), ByteString.Empty, 3, 0, false);
            Assert.AreSame(live, client.LocalPrediction);
            Assert.AreEqual(8, client.PredictedBallTick);
            Assert.AreEqual(1, client.MatchedSnapshots);
            Assert.AreEqual(0, client.CorrectionSteps);
            var ninthBodies = client.PredictThrough(9)!;
            // Deliver a revised observation of the very same tick. Position is identical, velocity differs.
            int ball = third.Ids.IndexOf(arena.Players[0].BodyId);
            third.PredictionMotion[ball * 9] += 2f;
            link.Snapshot(third.ToByteString(), ByteString.Empty, 3, 0, false, revision: 6);
            var corrected = client.PredictThrough(10)!.Single(b => b.Id == arena.Players[0].BodyId);
            Assert.AreNotSame(live, client.LocalPrediction);
            Assert.AreEqual(6, client.CorrectionSteps);
            Assert.AreEqual(10, client.ForwardSteps);
            Assert.Greater(corrected.Velocity.X, ninthBodies[ball].Velocity.X + .5f);
        }

        [TestCase(2)]
        [TestCase(6)]
        public void ArenaReleasePlaysForwardUntilNetworkCatchesUpAndRecontactStartsAtShownPose(int delaySteps)
        {
            using var source = new JoltWorldFactory().Create();
            for (int i = 0; i < 3; i++)
            { source.Add(new BodyDefinition((ulong)i + 1, ShapeKind.Sphere, true, new V(.5f), new V(i * .94f, 0, 0), Q.Identity)); }
            var seats = new[] { new AiNative.PhysicsSandbox.Multiplayer.Protocol.Wire.ArenaSeat { Seat = 0, BodyId = 1, Lives = 5 } };
            using var forecast = new SandboxPredictedBodies(new JoltWorldFactory(), source.GetBodies(), seats, 0);
            var playback = new ArenaPlayback();
            var history = new List<IReadOnlyList<ObservedBody>> { forecast.CurrentBodies };
            var shown = Pose.identity;
            void Step()
            {
                forecast.Step();
                history.Add(forecast.CurrentBodies);
            }
            void Draw()
            {
                int head = (int)forecast.Tick - 2;
                double now = head / 60d;
                if (head % 3 == 0) { playback.Observe(head, history[head], now); }
                playback.Begin(now, delaySteps / 60f, .5f, forecast, forecast.CurrentBodies);
                shown = playback.Present(1, forecast.CurrentBodies[1], shown, head == 0);
            }

            Step();
            CollectionAssert.AreEquivalent(new ulong[] { 1, 2, 3 }, forecast.Affected);
            Step();
            Draw();
            // Keep B moving right. Drive the contact membership explicitly to exercise two
            // releases separated by exactly one displayed contact.
            forecast.World.ApplyImpulse(2, new V(12, 0, 0));
            for (int i = 0; i < 20; i++) { Step(); forecast.Affected.Add(2); Draw(); }
            double last = forecast.Tick;
            for (int i = 0; i <= 5; i++)
            {
                float before = shown.position.x;
                Step();
                forecast.Affected.Remove(2);
                Draw();
                double sampled = playback.PresentedTick(2);
                Assert.That(sampled - last, Is.InRange(.499, 1.001));
                Assert.GreaterOrEqual(shown.position.x, before - .00001f);
                last = sampled;
            }
            Pose previous = shown;
            Step();
            forecast.Affected.Add(2);
            Draw();
            Assert.AreEqual(previous.position, shown.position);
            last = forecast.Tick;

            int duration = 3 * (2 + delaySteps);
            for (int i = 0; i <= duration; i++)
            {
                Step();
                forecast.Affected.Remove(2);
                Draw();
                double sampled = playback.PresentedTick(2);
                Assert.That(sampled - last, Is.InRange(.499, 1.001));
                if (i < duration) { Assert.Greater(sampled, playback.Tick); }
                last = sampled;
            }
            Assert.AreEqual(playback.Tick, last, .0001);
        }

        [Test]
        public void ArenaNetworkPlaybackAdvancesBetweenPacketsWithAConfigurableHistoryDelay()
        {
            var playback = new ArenaPlayback();
            var definition = new BodyDefinition(1, ShapeKind.Sphere, true, new V(.5f), V.Zero, Q.Identity);
            for (int i = 0; i <= 12; i += 3)
            {
                var b = new ObservedBody(definition, new V(i, 0, 0), Q.Identity, V.Zero, V.Zero, true);
                playback.Observe(i, new[] { b }, i / 60d);
                playback.Begin(i / 60d, .1f, .5f, null, null);
            }
            Assert.AreEqual(6, playback.Tick, .001);
            playback.Begin(13d / 60, .1f, .5f, null, null);
            Assert.AreEqual(7, playback.Tick, .001);
            var latest = new ObservedBody(definition, new V(12, 0, 0), Q.Identity, V.Zero, V.Zero, true);
            var shown = playback.Present(0, latest, Pose.identity, true);
            Assert.AreEqual(7, shown.position.x, .001);
            playback.Begin(5, .1f, .5f, null, null);
            Assert.AreEqual(12, playback.Tick, .001);
        }

        [UnityTest]
        public IEnumerator ButtonRefreshReadsLiveStateAndStopsOnlyAfterTheReleaseReceipt()
        {
            var link = new Link();
            var held = new AiNative.PhysicsSandbox.Multiplayer.Protocol.Wire.Command { Buttons = 0 };
            SandboxInputFrame.Press(held, Action.PushX, 2);
            using var client = new SandboxRemoteSession(link, resendIntervalSteps: 3, readHeldInput: () => held);
            yield return client.ConnectAsync("fixture", 1).ToCoroutine();
            link.Hello();
            yield return client.JoinRoomAsync(link.Epoch.ToString("D"), link.Room.ToString("D")).ToCoroutine();
            using var world = new JoltWorldFactory().Create();
            world.Add(new BodyDefinition(2, ShapeKind.Box, true, new V(.5f), V.Zero, Q.Identity));
            var bodies = world.GetBodies();
            link.Snapshot(bodies, 100, 0, true);
            client.PressButton(Action.PushX, 99);
            client.PressButton(Action.PushY, 2);
            client.UpdateNetwork();

            void Poll(long step)
            {
                link.Snapshot(bodies, step, 0, false);
                client.UpdateNetwork();
            }
            Poll(102);
            Poll(103);
            held.Targets[0].Body = 3;
            Poll(104);
            // Only change the state returned by polling. No key-up event reaches the session.
            held.Buttons = 0;
            held.Targets.Clear();
            Poll(105);
            link.Ack(4, false, 105);
            Poll(108);
            Poll(111);
            link.Ack(5, true, 108);
            Poll(120);
            var frames = link.Requests.Where(r => r.SubmitCommand != null)
                .Select(r => SandboxWire.ReadCommand(r.SubmitCommand.Command)).ToArray();
            ulong x = SandboxInputFrame.Bit(Action.PushX), y = SandboxInputFrame.Bit(Action.PushY);
            CollectionAssert.AreEqual(new[] { x | y, x, x, 0UL, 0UL, 0UL }, frames.Select(frame => frame.Buttons));
            Assert.AreEqual(2UL, frames[0].Targets.Single(target => target.Button == Action.PushX).Body);
            Assert.AreEqual(3UL, frames[2].Targets.Single().Body);
        }

        [UnityTest]
        public IEnumerator SwitchingPredictionKeepsWireTicksAndUsesTheLatestPartiallyConfirmedFrame()
        {
            var link = new Link();
            using var client = new SandboxRemoteSession(link);
            yield return client.ConnectAsync("fixture", 1).ToCoroutine();
            link.Hello();
            yield return client.JoinRoomAsync(link.Epoch.ToString("D"), link.Room.ToString("D")).ToCoroutine();
            using var world = new JoltWorldFactory().Create();
            world.Add(new BodyDefinition(2, ShapeKind.Sphere, true, new V(.5f), V.Zero, Q.Identity));
            world.Add(new BodyDefinition(3, ShapeKind.Box, true, new V(.5f), new V(20, 0, 0), Q.Identity));
            link.Snapshot(world.GetBodies(), 0, 0, true);
            yield return client.SubmitAsync(Action.PushX, 2).ToCoroutine();
            yield return client.SubmitAsync(Action.PushY, 2).ToCoroutine();
            Assert.NotNull(client.LocalPrediction);
            world.ApplyImpulse(2, V.UnitX);
            world.ApplyImpulse(3, V.UnitX * 10);
            world.Step(1f / 60);
            link.Ack(1, true, 1);
            link.Snapshot(world.GetBodies(), 1, 1, false);

            client.SetPredictionEnabled(false);
            Assert.IsNull(client.PredictThrough(3));
            yield return client.SubmitAsync(Action.PushX, 2).ToCoroutine();
            Assert.IsNull(client.LocalPrediction);
            var requests = link.Requests.Where(frame => frame.SubmitCommand != null).Select(frame => frame.SubmitCommand).ToArray();
            CollectionAssert.AreEqual(new long[] { 1, 2, 3 }, requests.Select(request => request.RequestSequence));
            Assert.GreaterOrEqual(SandboxWire.ReadCommand(requests[2].Command).PushTick, 2);
            client.SetPredictionEnabled(true);
            var preview = client.PredictThrough(4)!;
            Assert.Greater(preview.Single(body => body.Id == 3).Position.X, 20,
                "Resuming prediction must include the remote push in the latest frame.");
            Assert.Greater(preview.Single(body => body.Id == 2).Velocity.Y, 0);
            client.SetPredictionEnabled(false);
            link.Ack(2, false, 2);
            link.Ack(3, true, 3);
            link.Snapshot(world.GetBodies(), 3, 3, false);
            client.SetPredictionEnabled(true);
            Assert.IsNull(client.LocalPrediction);
            Assert.AreEqual(3, link.Requests.Count(frame => frame.SubmitCommand != null));
        }

        [UnityTest]
        public IEnumerator GeneratedSessionPredictsNewCommandsAndReplaysAfterRejection()
        {
            var link = new Link();
            using var client = new JsonRoomSession(link, "new-score", "1");
            using var prediction = new PredictedRoom<Counter>(client, view => new Counter(view.GetInt32()),
                (state, command) => state.Score += command.GetProperty("bonus").GetInt32(), state => state.Score++);
            yield return client.ConnectAsync("fixture", 1).ToCoroutine();
            link.Hello();
            yield return client.JoinRoomAsync(link.Epoch.ToString("D"), link.Room.ToString("D")).ToCoroutine();
            var config = ByteString.CopyFromUtf8("{\"hostSeat\":0,\"minPlayers\":2,\"maxPlayers\":2,\"startMode\":\"auto\",\"events\":[]}");
            link.Snapshot(ByteString.CopyFromUtf8("0"), config, 0, 0, true);
            var bonus = JsonData.Parse(ByteString.CopyFromUtf8("{\"bonus\":4}").ToByteArray());
            yield return prediction.SubmitAsync(bonus).ToCoroutine();
            yield return prediction.SubmitAsync(bonus).ToCoroutine();
            Assert.AreEqual(10, prediction.Simulation.World!.Score);
            Assert.AreEqual(1, link.Requests.Count(frame => frame.SubmitCommand != null));
            prediction.Simulation.SetEnabled(false);
            Assert.IsNull(prediction.Simulation.World);
            link.Ack(1, false, 1);
            prediction.Simulation.SetEnabled(true);
            Assert.AreEqual(6, prediction.Simulation.World!.Score);
            Assert.AreEqual(2, link.Requests.Count(frame => frame.SubmitCommand != null));
            link.Ack(2, true, 2);
            link.Snapshot(ByteString.CopyFromUtf8("6"), config, 2, 2, false);
            Assert.False(prediction.Simulation.HasPending);
            Assert.AreEqual(6, client.Observation.GetInt32());
            yield return client.DisconnectAsync().ToCoroutine();
            Assert.False(prediction.CanSubmit);
        }

        [UnityTest]
        public IEnumerator ReceiptAheadOfEventFrameKeepsSequenceAndReplaysOnlyUnconfirmedInputs()
        {
            var link = new Link();
            using var client = new JsonRoomSession(link, "score", "1");
            using var prediction = new PredictedRoom<Counter>(client, view => new Counter(view.GetInt32()),
                (state, command) => state.Score += command.GetInt32(), state => { });
            var frames = new List<long>();
            var events = new List<string>();
            client.FrameReceived += (tick, processed, observation) =>
            {
                frames.Add(processed);
                foreach (var item in client.Events.EnumerateArray()) { events.Add(item.GetString()!); }
            };
            var command = JsonData.Write(w => w.WriteNumberValue(1));
            yield return client.ConnectAsync("fixture", 1).ToCoroutine();
            link.Hello();
            yield return client.JoinRoomAsync(link.Epoch.ToString("D"), link.Room.ToString("D")).ToCoroutine();
            link.JsonFrame(0, 0, true);
            yield return prediction.SubmitAsync(command).ToCoroutine();
            yield return prediction.SubmitAsync(command).ToCoroutine();
            link.Ack(1, true, 1);
            link.Ack(2, true, 2);
            link.JsonFrame(1, 1, false, visibleEvent: "first");

            Assert.AreEqual(2, client.LastRequestSequence, "The older frame cannot reuse an acknowledged sequence");
            Assert.AreEqual(1, prediction.Simulation.World!.Score, "Frame 1 still needs the local input applied at step 2");
            yield return prediction.SubmitAsync(command).ToCoroutine();
            Assert.AreEqual(3, link.Requests.Last().SubmitCommand.RequestSequence);
            link.Ack(3, false, 3);
            link.JsonFrame(2, 2, false, visibleEvent: "second");
            Assert.AreEqual("Denied", client.LastError, "An older snapshot cannot erase a later rejection");
            // Membership refresh and resume may include the same observation and events again.
            link.JsonFrame(2, 2, false, 5, "second");
            yield return client.DisconnectAsync().ToCoroutine();
            yield return client.ConnectAsync("other-gateway", 2).ToCoroutine();
            link.Hello(2, resume: true);
            link.JsonFrame(2, 2, true, 6, "second");
            Assert.AreEqual(3, client.LastRequestSequence);
            CollectionAssert.AreEqual(new long[] { 0, 1, 2, 2, 2 }, frames);
            CollectionAssert.AreEqual(new[] { "first", "second" }, events);
            yield return client.SubmitAsync(command).ToCoroutine();
            Assert.AreEqual(4, link.Requests.Last().SubmitCommand.RequestSequence);
            link.Ack(4, true, 4);

            yield return client.LeaveRoomAsync().ToCoroutine();
            link.Receive(new ClientEnvelope { RoomLeft = new MatchRequest { Match = link.Match } }, true);
            link.Room = Guid.NewGuid();
            yield return client.JoinRoomAsync(link.Epoch.ToString("D"), link.Room.ToString("D")).ToCoroutine();
            link.JsonFrame(1, 0, true, visibleEvent: "new room");
            yield return client.SubmitAsync(command).ToCoroutine();
            Assert.AreEqual(1, link.Requests.Last().SubmitCommand.RequestSequence);
            Assert.AreEqual("new room", events.Last());
            link.Ack(1, true, 2);

            // Control epochs also scope room identity, even if the new room happens to have the same UUID.
            yield return client.ConnectAsync("new-control", 3).ToCoroutine();
            link.Epoch = Guid.NewGuid();
            link.Hello(3, resume: true);
            link.JsonFrame(0, 0, true);
            Assert.True(client.CanAct);
            yield return client.SubmitAsync(command).ToCoroutine();
            Assert.AreEqual(1, link.Requests.Last().SubmitCommand.RequestSequence);
        }

        [UnityTest]
        public IEnumerator EventFramesRemainOrderedDuringAnInRoomRefresh()
        {
            var link = new Link();
            using var client = new JsonRoomSession(link, "score", "1");
            var events = new List<string>();
            client.FrameReceived += (tick, processed, observation) =>
            {
                foreach (var item in client.Events.EnumerateArray()) { events.Add(item.GetString()!); }
            };
            yield return client.ConnectAsync("fixture", 1).ToCoroutine();
            link.Hello();
            yield return client.JoinRoomAsync(link.Epoch.ToString("D"), link.Room.ToString("D")).ToCoroutine();
            link.JsonFrame(0, 0, true);
            yield return client.SubmitAsync(JsonData.Write(w => w.WriteNumberValue(1))).ToCoroutine();
            link.Receive(new ClientEnvelope { CommandResult = new CommandResult { Match = link.Match,
                RequestSequence = 1, Accepted = false, Consumed = true, Tick = 2, Revision = 4,
                InputSequenceNull = true, Code = "StaleTick", RuleErrorNull = true } }, true);
            Assert.NotNull(link.Requests.Last().GetRoom);
            link.JsonFrame(1, 0, false, visibleEvent: "first");
            link.JsonFrame(2, 1, false, visibleEvent: "second");
            Assert.False(client.CanAct);
            link.JsonFrame(1, 0, true, visibleEvent: "first"); // The requested baseline is older than the pushed frame.
            CollectionAssert.AreEqual(new[] { "first", "second" }, events);
            Assert.AreEqual(2, client.Tick);
            Assert.True(client.CanAct);
        }

        [UnityTest]
        public IEnumerator BallMovesBothBoxesItHitsBeforeAnotherServerFrame()
        {
            // The space between the two boxes is wide enough to stop them touching each other.
            return CheckPredictedCollisions(new[] { new V(.99f, .5f, -.65f), new V(.99f, .5f, .65f) },
                new[] { (2UL, 3UL), (2UL, 4UL) });
        }

        [UnityTest]
        public IEnumerator BallMovesThreeBoxesThroughSuccessiveContactsBeforeAnotherServerFrame()
        {
            return CheckPredictedCollisions(
                new[] { new V(1.015f, .5f, 0), new V(2.035f, .5f, 0), new V(3.055f, .5f, 0) },
                new[] { (2UL, 3UL), (3UL, 4UL), (4UL, 5UL) });
        }

        private static IEnumerator CheckPredictedCollisions(V[] boxes, (ulong, ulong)[] expectedContacts)
        {
            var link = new Link();
            var owner = new GameObject("Predicted collision display");
            owner.SetActive(false);
            var frontend = owner.AddComponent<SandboxFrontend>();
            var boxPrefab = GameObject.CreatePrimitive(PrimitiveType.Cube);
            var ballPrefab = GameObject.CreatePrimitive(PrimitiveType.Sphere);
            try
            {
                frontend.Initialize(boxPrefab, ballPrefab);
                frontend.Online(link);
                var client = frontend.Session;
                yield return client.ConnectAsync("fixture", 1).ToCoroutine();
                link.Hello();
                yield return client.JoinRoomAsync(link.Epoch.ToString("D"), link.Room.ToString("D")).ToCoroutine();

                using var world = new JoltWorldFactory().Create();
                world.Add(new BodyDefinition(1, ShapeKind.Box, false, new V(6, .5f, 6),
                    new V(0, -.5f, 0), Q.Identity, friction: 0));
                world.Add(new BodyDefinition(2, ShapeKind.Sphere, true, new V(.5f),
                    new V(0, .5f, 0), Q.Identity, friction: 0));
                for (int i = 0; i < boxes.Length; i++)
                {
                    world.Add(new BodyDefinition((ulong)i + 3, ShapeKind.Box, true, new V(.5f),
                        boxes[i], Q.Identity, friction: 0));
                }
                world.Add(new BodyDefinition(10, ShapeKind.Box, true, new V(.5f),
                    new V(0, .5f, 3), Q.Identity, friction: 0));
                link.Snapshot(world.GetBodies(), 0, 0, true);
                var rendered = boxes.Select((_, i) => owner.transform.Find($"Physics bodies/Body {i + 3}")).ToArray();
                var untouched = owner.transform.Find("Physics bodies/Body 10");
                var displacements = new float[boxes.Length];
                yield return client.SubmitAsync(Action.PushX, 2).ToCoroutine();
                double deadline = Time.realtimeSinceStartupAsDouble + 2;
                do
                {
                    frontend.Update();
                    for (int i = 0; i < boxes.Length; i++)
                    {
                        displacements[i] = rendered[i].position.x - boxes[i].X;
                    }
                    if (displacements.All(distance => distance > .005f)) { break; }
                    yield return null;
                } while (Time.realtimeSinceStartupAsDouble < deadline);
                Assert.AreEqual(0, client.Tick, "The client has only the pre-push frame.");
                Assert.AreEqual(1, link.Requests.Count(frame => frame.SubmitCommand != null));
                Assert.That(displacements, Has.All.GreaterThan(.005f));
                Assert.That(untouched.position.x, Is.EqualTo(0).Within(.0001f));
                Debug.Log("Predicted box X displacements before any server update: " + string.Join(", ", displacements));

                // Check which bodies actually touched in this layout. No further frames are sent to the client.
                var firstContact = new Dictionary<(ulong, ulong), int>();
                world.ApplyImpulse(2, SandboxWire.PushImpulse(Action.PushX));
                for (int step = 1; step <= 24; step++)
                {
                    foreach (var contact in world.Step(1f / 60))
                    {
                        if (contact.Started && contact.First != 1 && contact.Second != 1)
                        {
                            var pair = (contact.First, contact.Second);
                            if (!firstContact.ContainsKey(pair)) { firstContact.Add(pair, step); }
                        }
                    }
                }
                CollectionAssert.AreEquivalent(expectedContacts, firstContact.Keys);
                if (expectedContacts.All(pair => pair.Item1 == 2))
                {
                    Assert.AreEqual(1, firstContact.Values.Distinct().Count(), "The ball hits both boxes on the same step.");
                }
            }
            finally
            {
                frontend.Menu();
                Object.Destroy(owner);
                Object.Destroy(boxPrefab);
                Object.Destroy(ballPrefab);
            }
        }

        [UnityTest]
        public IEnumerator ConfirmedPushKeepsMovingForwardAcrossUnrevisedFramesAndReceipt() =>
            CheckForwardMotion(false);

        [UnityTest]
        public IEnumerator PartialConfirmationPreservesTheSecondQueuedPush() => CheckForwardMotion(true);

        private static IEnumerator CheckForwardMotion(bool twice)
        {
            var link = new Link();
            var owner = new GameObject("Rollback display");
            owner.SetActive(false);
            var frontend = owner.AddComponent<SandboxFrontend>();
            var box = GameObject.CreatePrimitive(PrimitiveType.Cube);
            var sphere = GameObject.CreatePrimitive(PrimitiveType.Sphere);
            try
            {
                frontend.Initialize(box, sphere);
                frontend.Online(link);
                var client = frontend.Session;
                yield return client.ConnectAsync("fixture", 1).ToCoroutine();
                link.Hello();
                yield return client.JoinRoomAsync(link.Epoch.ToString("D"), link.Room.ToString("D")).ToCoroutine();
                using var revised = new JoltWorldFactory().Create();
                revised.Add(new BodyDefinition(2, ShapeKind.Sphere, true, new V(.5f), V.Zero, Q.Identity, friction: 0));
                var old = revised.GetBodies();
                using var firstOnly = new JoltWorldFactory().CreatePredictionWorld(old);
                link.Snapshot(old, 0, 0, true);
                client.SubmitAsync(Action.PushX, 2).GetAwaiter().GetResult();
                var sent = link.Requests.Last().SubmitCommand;
                var firstFrame = SandboxWire.ReadCommand(sent.Command);
                Assert.AreEqual(1, firstFrame.PushTick);
                long lead = firstFrame.TargetTick - firstFrame.PushTick;
                long secondTarget = long.MaxValue;
                var ball = owner.transform.Find("Physics bodies/Body 2");
                float previous = ball.position.x;
                for (int tick = 1; tick <= 42; tick++)
                {
                    if (tick == firstFrame.TargetTick)
                    {
                        revised.ApplyImpulse(2, V.UnitX);
                        firstOnly.ApplyImpulse(2, V.UnitX);
                    }
                    if (twice && tick == 4)
                    {
                        client.SubmitAsync(Action.PushX, 2).GetAwaiter().GetResult();
                        secondTarget = SandboxWire.ReadCommand(link.Requests.Last().SubmitCommand.Command).TargetTick;
                        Assert.AreEqual(2, link.Requests.Count(r => r.SubmitCommand != null));
                    }
                    if (tick == secondTarget) { revised.ApplyImpulse(2, V.UnitX); }
                    revised.Step(1f / 60);
                    firstOnly.Step(1f / 60);
                    if (tick == 22)
                    {
                        link.Ack(1, true, tick);
                        if (twice)
                        { Assert.AreEqual(4, SandboxWire.ReadCommand(link.Requests.Last().SubmitCommand.Command).PushTick); }
                    }
                    if (twice && tick == 28) { link.Ack(2, true, tick); }
                    frontend.Update();
                    Assert.GreaterOrEqual(ball.position.x, previous - .0001f, $"before snapshot {tick}");
                    previous = ball.position.x;
                    if (tick % 3 == 0)
                    {
                        if (tick < 22) { link.Snapshot(old, tick, 0, false); }
                        else if (twice && tick < 28) { link.Snapshot(firstOnly.GetBodies(), tick, 1, false); }
                        else { link.Snapshot(revised.GetBodies(), tick, twice ? 2 : 1, false); }
                    }
                    frontend.Update();
                    Assert.GreaterOrEqual(ball.position.x, previous - .0001f, $"after snapshot {tick}");
                    if (tick == 21) { Assert.Greater(ball.position.x, .05f, "the push is already visible"); }
                    if (twice && tick == 27)
                    {
                        var stillPredicted = client.PredictThrough(tick);
                        Assert.NotNull(stillPredicted);
                        using var expected = new JoltWorldFactory().CreatePredictionWorld(revised.GetBodies());
                        for (long extra = 0; extra < lead; extra++) { expected.Step(1f / 60); }
                        Assert.That(stillPredicted![0].Position.X, Is.EqualTo(expected.GetBodies()[0].Position.X).Within(.001f),
                            "Compare both worlds at the same target tick on the leading input timeline.");
                    }
                    previous = ball.position.x;
                }
            }
            finally
            {
                frontend.Menu();
                Object.Destroy(owner); Object.Destroy(box); Object.Destroy(sphere);
            }
        }

        [UnityTest]
        public IEnumerator BoxMovesOnScreenBeforeConfirmationAndRejectedPushIsRemoved()
        {
            uint active = JoltWorldFactory.ActiveWorldCount;
            var link = new Link();
            var owner = new GameObject("Predicted client");
            // Drive the real frontend in the test loop without mounting the unrelated room menu.
            owner.SetActive(false);
            var frontend = owner.AddComponent<SandboxFrontend>();
            var box = GameObject.CreatePrimitive(PrimitiveType.Cube);
            var sphere = GameObject.CreatePrimitive(PrimitiveType.Sphere);
            try
            {
                frontend.Initialize(box, sphere);
                frontend.Online(link);
                var client = frontend.Session;
                yield return client.ConnectAsync("fixture", 1).ToCoroutine();
                link.Hello();
                yield return client.JoinRoomAsync(link.Epoch.ToString("D"), link.Room.ToString("D")).ToCoroutine();
                using var authority = new JoltWorldFactory().Create();
                authority.Add(new BodyDefinition(1, ShapeKind.Box, false, new V(5,.5f,5), new V(0,-.5f,0), Q.Identity, friction:0));
                authority.Add(new BodyDefinition(2, ShapeKind.Sphere, true, new V(.5f), new V(0,.5f,0), Q.Identity, friction:0));
                authority.Add(new BodyDefinition(3, ShapeKind.Box, true, new V(.5f), new V(1.001f,.5f,0), Q.Identity, friction:0));
                link.Snapshot(authority.GetBodies(), 0, 0, true);
                var ball = owner.transform.Find("Physics bodies/Body 2");
                var cube = owner.transform.Find("Physics bodies/Body 3");
                float x = cube.position.x;
                float y = ball.position.y;
                double issued = Time.realtimeSinceStartupAsDouble;
                yield return client.SubmitAsync(Action.PushX, 2).ToCoroutine();
                yield return client.SubmitAsync(Action.PushY, 2).ToCoroutine();
                Assert.AreEqual(2, link.Requests.Count(f => f.SubmitCommand != null && f.SubmitCommand.Pipelined), "both pushes are on the wire before either reply");
                double deadline = issued + 2;
                while ((cube.position.x <= x + 0.001f || ball.position.y <= y + 0.001f) &&
                    Time.realtimeSinceStartupAsDouble < deadline)
                { frontend.Update(); yield return null; }
                double response = Time.realtimeSinceStartupAsDouble;
                Assert.Greater(cube.position.x, x + 0.001f, "box must visibly move before any worker acknowledgement");
                Assert.Greater(ball.position.y, y + 0.001f, "queued input must also predict");
                link.Ack(1, false, 1);
                Assert.AreEqual(2, link.Requests.Count(f => f.SubmitCommand != null));
                authority.Step(1f / 60);
                authority.ApplyImpulse(2, V.UnitY);
                authority.Step(1f / 60);
                link.Ack(2, true, 2);
                link.Snapshot(authority.GetBodies(), 2, 2, false);
                var byId = authority.GetBodies().ToDictionary(body => body.Id);
                deadline = Time.realtimeSinceStartupAsDouble + 1;
                while (Time.realtimeSinceStartupAsDouble < deadline)
                {
                    frontend.Update();
                    if (Math.Abs(cube.position.x - byId[3].Position.X) < 0.001f &&
                        Math.Abs(ball.position.y - byId[2].Position.Y) < 0.001f) { break; }
                    yield return null;
                }
                Assert.That(cube.position.x, Is.EqualTo(byId[3].Position.X).Within(0.001));
                Assert.That(ball.position.y, Is.EqualTo(byId[2].Position.Y).Within(0.001));
                Debug.Log($"Prediction visual issued={issued:F6}, box visible={response:F6}, confirmed later, tick=2");
            }
            finally
            {
                frontend.Menu();
                Object.Destroy(owner); Object.Destroy(box); Object.Destroy(sphere);
            }
            Assert.AreEqual(active, JoltWorldFactory.ActiveWorldCount);
        }
    }
}
