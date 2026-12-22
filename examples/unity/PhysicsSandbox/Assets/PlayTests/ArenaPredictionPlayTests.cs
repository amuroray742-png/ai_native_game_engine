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
using AiNative.PhysicsSandbox;
using AiNative.PhysicsSandbox.Multiplayer.Protocol;
using AiNative.PhysicsSandbox.Multiplayer.Protocol.Wire;
using AiNative.UnityCore.Network;
using Cysharp.Threading.Tasks;
using Google.Protobuf;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;
using V = System.Numerics.Vector3;
using Q = System.Numerics.Quaternion;
using Action = AiNative.PhysicsSandbox.Multiplayer.Protocol.Wire.Action;

namespace AiNative.Examples.PhysicsPlayTests
{
    public sealed class ArenaPredictionPlayTests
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

        private sealed class TwoGateways : IMessageClient
        {
            internal readonly Link First = new(), Second = new();

            public UniTask<IMessageConnection> ConnectAsync(string host, int port, CancellationToken token = default) =>
                (port == 1 ? First : Second).ConnectAsync(host, port, token);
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
            using var client = new JsonRoomSession(link, "latency-test", "1");
            yield return client.ConnectAsync("fixture", 1).ToCoroutine();
            link.Hello();
            client.SimulatedLatency.UplinkMilliseconds = 100;
            client.SimulatedLatency.JitterMilliseconds = 20;
            client.PollUplinkLatency();
            client.SimulatedLatency.UplinkMilliseconds = 0;
            client.SimulatedLatency.JitterMilliseconds = 0;
            var create = client.CreateRoomAsync();
            client.SimulatedLatency.ProcessDueFrames();
            Assert.AreEqual(1, link.Requests.Count, "Only Hello should have reached the wire.");
            yield return new WaitForSecondsRealtime(.15f);
            client.SimulatedLatency.ProcessDueFrames();
            yield return create.ToCoroutine();
            Assert.NotNull(link.Requests[1].Ping);
            Assert.NotNull(link.Requests[2].CreateRoom);

            client.SimulatedLatency.DownlinkMilliseconds = 100;
            client.SimulatedLatency.JitterMilliseconds = 20;
            link.Receive(new ClientEnvelope { Ping = new Heartbeat { Nonce = 10 } }, false);
            client.SimulatedLatency.DownlinkMilliseconds = 0;
            client.SimulatedLatency.JitterMilliseconds = 0;
            link.Receive(new ClientEnvelope { Ping = new Heartbeat { Nonce = 11 } }, false);
            Assert.AreEqual(3, link.Requests.Count);
            yield return new WaitForSecondsRealtime(.15f);
            client.SimulatedLatency.ProcessDueFrames();
            CollectionAssert.AreEqual(new long[] { 10, 11 },
                link.Requests.Where(request => request.Pong != null).Select(request => request.Pong.Nonce));

            client.SimulatedLatency.UplinkMilliseconds = 100;
            link.Receive(new ClientEnvelope { Ping = new Heartbeat { Nonce = 19 } }, false);
            yield return client.DisconnectAsync().ToCoroutine();
            client.SimulatedLatency.UplinkMilliseconds = 0;
            yield return client.ConnectAsync("another-gateway", 2).ToCoroutine();
            yield return new WaitForSecondsRealtime(.12f);
            client.SimulatedLatency.ProcessDueFrames();
            Assert.AreEqual(6, link.Requests.Count);
            Assert.NotNull(link.Requests[5].Hello);
        }

        [UnityTest]
        public IEnumerator RetiringDelayedWriteAllowsItsCallerToReconnectImmediately()
        {
            var gateways = new TwoGateways();
            using var client = new JsonRoomSession(gateways, "latency-test", "1");
            yield return client.ConnectAsync("first", 1).ToCoroutine();
            gateways.First.Hello();
            client.SimulatedLatency.UplinkMilliseconds = 100;
            async UniTask ReconnectAfterWrite()
            {
                await client.CreateRoomAsync();
                await client.ConnectAsync("second", 2);
            }
            var reconnect = ReconnectAfterWrite();
            yield return client.DisconnectAsync().ToCoroutine();
            yield return new WaitForSecondsRealtime(.12f);
            client.SimulatedLatency.ProcessDueFrames();
            Assert.AreEqual(1, gateways.First.Requests.Count, "The retired CreateRoom must stay off the wire.");
            Assert.AreEqual(1, gateways.Second.Requests.Count);
            Assert.NotNull(gateways.Second.Requests[0].Hello);
            yield return reconnect.ToCoroutine();
            gateways.Second.Hello(2);
            Assert.True(client.Welcomed);
        }

        [UnityTest]
        public IEnumerator DownlinkDelaysWelcomeAndGameplayInOrderAndClearsOnDisconnect()
        {
            var link = new Link();
            using var client = new SandboxRemoteSession(link);
            client.SimulatedLatency.DownlinkMilliseconds = 100;
            yield return client.ConnectAsync("fixture", 1).ToCoroutine();
            link.Hello();
            client.SimulatedLatency.DownlinkMilliseconds = 0;
            link.Receive(new ClientEnvelope { Ping = new Heartbeat { Nonce = 19 } }, false);
            Assert.False(client.Welcomed);
            Assert.False(link.Requests.Any(request => request.Pong != null));
            yield return new WaitForSecondsRealtime(.12f);
            client.UpdateNetwork();
            Assert.True(client.Welcomed);
            Assert.True(link.Requests.Any(request => request.Pong?.Nonce == 19));
            yield return client.CreateRoomAsync().ToCoroutine();

            var world = ArenaFrame();
            client.SimulatedLatency.DownlinkMilliseconds = 500;
            link.Snapshot(world.ToByteString(), ByteString.Empty, 100, 0, true);
            Assert.IsNull(client.Tick);
            yield return new WaitForSecondsRealtime(.51f);
            client.UpdateNetwork();
            Assert.AreEqual(100, client.Tick);
            client.PressButton(Action.Jump);
            client.PollHeldButtons();
            var request = link.Requests.Last(r => r.SubmitCommand != null).SubmitCommand;
            var command = SandboxWire.ReadCommand(request.Command);
            Assert.True(request.ScheduledInput);
            Assert.Greater(command.TargetTick, 100);
            Assert.AreEqual(SandboxInputFrame.JumpMask, command.Buttons);
            var predicted = client.PredictThrough(command.TargetTick)!.Single(b => b.Id == world.Players[0].BodyId);
            Assert.Greater(predicted.Velocity.Y, 0);
            link.Ack(1, true, command.TargetTick);
            Assert.Zero(client.LastRequestSequence);
            yield return client.DisconnectAsync().ToCoroutine();
            client.SimulatedLatency.DownlinkMilliseconds = 0;
            yield return client.ConnectAsync("other-gateway", 2).ToCoroutine();
            link.Hello(2);
            yield return new WaitForSecondsRealtime(.51f);
            client.UpdateNetwork();
            Assert.Zero(client.LastRequestSequence);
            Assert.IsNull(client.LastAppliedTick);
        }

        [UnityTest]
        public IEnumerator RemoteJumpUsesTheActualTargetIncludingInputLead()
        {
            var link = new Link();
            using var client = new SandboxRemoteSession(link, inputSlackSteps: 4);
            yield return client.ConnectAsync("fixture", 1).ToCoroutine();
            link.Hello();
            yield return client.CreateRoomAsync().ToCoroutine();
            var world = ArenaFrame();
            world.Players[0].NextJumpTick = 301;
            link.Snapshot(world.ToByteString(), ByteString.Empty, 297, 0, true);
            Assert.NotNull(client.PredictThrough(300));
            Assert.AreEqual(301, client.ArenaInputTarget);
            Assert.AreEqual(0, client.JumpCooldownSeconds);
            client.PressButton(Action.Jump);
            client.PollHeldButtons();
            var sent = SandboxWire.ReadCommand(link.Requests.Single(r => r.SubmitCommand != null).SubmitCommand.Command);
            Assert.AreEqual(301, sent.TargetTick);
            Assert.IsTrue(SandboxInputFrame.Has(sent, Action.Jump));
        }

        [UnityTest]
        public IEnumerator RejectedPipelinedWriteDrainsRepliesAndRecoversTheServersSequence()
        {
            var link = new Link();
            using var client = new SandboxRemoteSession(link);
            yield return client.ConnectAsync("fixture", 1).ToCoroutine();
            link.Hello();
            yield return client.CreateRoomAsync().ToCoroutine();
            var world = ArenaFrame();
            link.Snapshot(world.ToByteString(), ByteString.Empty, 0, 0, true);
            client.PressButton(Action.Jump);
            client.PollHeldButtons();
            client.PressButton(Action.Jump);
            client.PollHeldButtons();
            var first = link.Requests.Single(r => r.SubmitCommand?.RequestSequence == 1);
            // 前一条 Worker 回复抵达前，后续写入也可能被限流。
            link.Receive(new ClientEnvelope { Error = new Error { MatchNull = true, Code = "RateLimited" } }, true);
            Assert.True(client.Welcomed);
            Assert.False(client.CanSendInput);
            Assert.False(link.Requests.Any(r => r.GetRoom != null));
            link.Ack(1, true, 1);
            Assert.NotNull(link.Requests.Last().GetRoom);
            string refresh = link.Requests.Last().RequestId;
            link.Receive(new ClientEnvelope { Error = new Error { MatchNull = true, Code = "RateLimited" } }, true);
            Assert.True(client.Welcomed);
            Assert.False(client.CanSendInput);
            yield return new WaitForSecondsRealtime(.2f);
            Assert.AreEqual(2, link.Requests.Count(r => r.GetRoom != null && r.RequestId == refresh));
            link.Snapshot(world.ToByteString(), ByteString.Empty, 1, 1, true);
            Assert.True(client.CanSendInput);
            client.PressButton(Action.Jump);
            client.PollHeldButtons();
            Assert.AreEqual(2, link.Requests.Last().SubmitCommand.RequestSequence);
            yield return client.DisconnectAsync().ToCoroutine();
            yield return client.ConnectAsync("fixture", 1).ToCoroutine();
            link.Hello(2, resume: true);
            link.Snapshot(world.ToByteString(), ByteString.Empty, 2, 2, true);
            Assert.True(client.CanSendInput);
            link.Receive(new ClientEnvelope { RequestId = first.RequestId, Error = new Error { Code = "Busy", MatchNull = true } }, false);
            client.PressButton(Action.Jump);
            client.PollHeldButtons();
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
            Assert.IsNull(client.RoundTripMilliseconds);
            yield return new WaitForSecondsRealtime(.05f);
            Pong(sent, sent + 3);
            Assert.AreEqual(3, client.UplinkMilliseconds);
            Assert.That(client.RoundTripMilliseconds, Is.GreaterThanOrEqualTo(50));
            Assert.True(client.Busy);
            yield return client.DisconnectAsync().ToCoroutine();
            Assert.IsNull(client.UplinkMilliseconds);
            Assert.IsNull(client.RoundTripMilliseconds);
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
            Assert.NotNull(client.RoundTripMilliseconds);
            Assert.True(client.Welcomed);
        }

        [UnityTest]
        public IEnumerator ExpiredLatencyProbeClearsTheSampleUntilItsRetryGetsAReply()
        {
            var link = new Link();
            using var client = new SandboxRemoteSession(link);
            yield return client.ConnectAsync("fixture", 1).ToCoroutine();
            link.Hello();
            void Reply(long nonce) => link.Receive(new ClientEnvelope
                { RequestId = MultiplayerCodec.UplinkProbeRequestId, Pong = new Heartbeat { Nonce = nonce } }, false);
            Assert.False(client.LatencyProbeTimedOut);
            client.PollUplinkLatency();
            Reply(link.Requests.Last().Ping.Nonce);
            Assert.NotNull(client.RoundTripMilliseconds);
            yield return new WaitForSecondsRealtime(2.05f);
            client.PollUplinkLatency();
            long expired = link.Requests.Last().Ping.Nonce;
            yield return new WaitForSecondsRealtime(5.05f);
            Reply(expired);
            client.PollUplinkLatency();
            long retry = link.Requests.Last().Ping.Nonce;
            Assert.AreNotEqual(expired, retry);
            Reply(expired);
            Assert.True(client.LatencyProbeTimedOut);
            Assert.IsNull(client.RoundTripMilliseconds);
            Reply(retry);
            Assert.False(client.LatencyProbeTimedOut);
            Assert.NotNull(client.RoundTripMilliseconds);
        }

        [UnityTest]
        public IEnumerator JumpButtonUnlocksWhenPredictionReservesThePreviousStep()
        {
            yield return UnityEngine.SceneManagement.SceneManager.LoadSceneAsync("PhysicsSandbox");
            yield return new WaitUntil(() => UnityEngine.Object.FindFirstObjectByType<SandboxFrontView>() != null);
            var view = UnityEngine.Object.FindFirstObjectByType<SandboxFrontView>();
            var front = UnityEngine.Object.FindFirstObjectByType<SandboxFrontend>();
            var link = new Link();
            front.Online(link);
            try
            {
                var client = front.Session;
                yield return client.ConnectAsync("fixture", 1).ToCoroutine();
                link.Hello();
                yield return client.JoinRoomAsync(link.Epoch.ToString("D"), link.Room.ToString("D")).ToCoroutine();
                var world = ArenaFrame();
                world.Players[0].NextJumpTick = 301;
                link.Snapshot(world.ToByteString(), ByteString.Empty, 297, 0, true);
                Assert.IsFalse(view.arenaJump.interactable);
                Assert.NotNull(client.PredictThrough(300));
                front.Update();
                Assert.AreEqual(301, client.ArenaInputTarget);
                Assert.IsTrue(view.arenaJump.interactable);
            }
            finally { front.enabled = false; }
            var app = UnityEngine.Object.FindFirstObjectByType<SandboxApplication>();
            yield return new WaitUntil(() => app.Idle);
        }

        [UnityTest]
        public IEnumerator RoomButtonSwitchesOnlyLocalPredictionDuringPlay()
        {
            yield return UnityEngine.SceneManagement.SceneManager.LoadSceneAsync("PhysicsSandbox");
            double deadline = Time.realtimeSinceStartupAsDouble + 30;
            while (UnityEngine.Object.FindFirstObjectByType<SandboxFrontView>() == null && Time.realtimeSinceStartupAsDouble < deadline)
            { yield return null; }
            var view = UnityEngine.Object.FindFirstObjectByType<SandboxFrontView>();
            Assert.NotNull(view);
            var frontend = UnityEngine.Object.FindFirstObjectByType<SandboxFrontend>();
            var link = new Link();
            frontend.Online(link);
            try
            {
                var client = frontend.Session;
                yield return client.ConnectAsync("fixture", 1).ToCoroutine();
                link.Hello();
                yield return client.JoinRoomAsync(link.Epoch.ToString("D"), link.Room.ToString("D")).ToCoroutine();
                var world = ArenaFrame();
                link.Snapshot(world.ToByteString(), ByteString.Empty, 0, 0, true);
                Assert.True(view.arenaPrediction.isActiveAndEnabled);
                var language = UnityEngine.Object.FindFirstObjectByType<SandboxApplication>().Language;
                language.Select("en");
                StringAssert.EndsWith("RTT Measuring", view.arenaFrames.text);
                language.Select("zh-CN");
                StringAssert.EndsWith("我的往返延迟 测量中", view.arenaFrames.text);
                var label = view.arenaPrediction.GetComponentInChildren<UnityEngine.UI.Text>();
                view.arenaPrediction.onClick.Invoke();
                Assert.AreEqual("本地预测：关", label.text);
                view.arenaJump.onClick.Invoke();
                frontend.Update();
                Assert.IsNull(client.LocalPrediction);
                var command = SandboxWire.ReadCommand(link.Requests.Single(r => r.SubmitCommand != null).SubmitCommand.Command);
                Assert.Greater(command.TargetTick, 0);

                world.Players[0].StickX = 100;
                link.Ack(1, true, command.TargetTick);
                link.Snapshot(world.ToByteString(), ByteString.Empty, command.TargetTick, 1, false);
                view.arenaPrediction.onClick.Invoke();
                Assert.AreEqual("本地预测：开", label.text);
                var predicted = client.PredictThrough(command.TargetTick + 1)!.Single(b => b.Id == world.Players[0].BodyId);
                Assert.Greater(predicted.Velocity.X, 0);
                Assert.AreEqual(1, link.Requests.Count(r => r.SubmitCommand != null));
            }
            finally { frontend.enabled = false; }
            var app = UnityEngine.Object.FindFirstObjectByType<SandboxApplication>();
            while (!app.Idle && Time.realtimeSinceStartupAsDouble < deadline) { yield return null; }
            Assert.True(app.Idle);
        }

        [UnityTest]
        public IEnumerator ArenaStickChangesDirectionImmediatelyAndConfirmedHoldPredictsUntilRelease()
        {
            var link = new Link();
            var held = new Command
                { Buttons = SandboxInputFrame.MoveMask, StickX = 100 };
            using var client = new SandboxRemoteSession(link, readHeldInput: () => held);
            yield return client.ConnectAsync("fixture", 1).ToCoroutine();
            link.Hello();
            yield return client.JoinRoomAsync(link.Epoch.ToString("D"), link.Room.ToString("D")).ToCoroutine();
            using var server = ArenaSimulation.Create(new JoltWorldFactory(),
                new[] { 0, 1, 2, 3 }, 42, new ArenaRules());
            var world = SandboxWire.CreateWorld(server.Bodies, 1, false, prediction: true);
            foreach (var seat in server.Players)
            {
                world.Players.Add(new ArenaSeat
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
            var held = new Command
                { Buttons = SandboxInputFrame.MoveMask, StickX = 100 };
            using var client = new SandboxRemoteSession(link, readHeldInput: () => held);
            yield return client.ConnectAsync("fixture", 1).ToCoroutine();
            link.Hello();
            yield return client.JoinRoomAsync(link.Epoch.ToString("D"), link.Room.ToString("D")).ToCoroutine();
            using var arena = ArenaSimulation.Create(new JoltWorldFactory(),
                new[] { 0, 1 }, 42, new ArenaRules());
            var live = SandboxWire.CreateWorld(arena.Bodies, 1, false, prediction: true);
            foreach (var player in arena.Players)
            {
                live.Players.Add(new ArenaSeat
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
                using var arena = ArenaSimulation.Create(new JoltWorldFactory(),
                    new[] { 0, 1 }, 42, new ArenaRules());
                var world = SandboxWire.CreateWorld(arena.Bodies, 1, false, prediction: true);
                foreach (var seat in arena.Players)
                {
                    world.Players.Add(new ArenaSeat
                        { Seat = seat.Seat, BodyId = seat.BodyId, Lives = 5 });
                }
                link.Snapshot(world.ToByteString(), ByteString.Empty, 0, 0, true);
                // 到达前瞻窗口边缘时，调速时钟已模拟了前一个 Tick。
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
                // 未含这次跳跃的快照可能先于迟到命令的补算到达。一个前瞻窗口内沿用预测，超出后以快照为准。
                // 两种情况下，同一次跳跃都只应用一次。
                link.Snapshot(world.ToByteString(), ByteString.Empty, lead + 1, 0, false);
                yield return null;
                float rising = client.PredictThrough(lead + 2)!.Single(b => b.Id == id).Velocity.Y;
                arena.Step(0);
                arena.Step(0);
                if (lead < SandboxInputFrame.MaximumLead)
                { Assert.AreEqual(arena.Bodies.Single(b => b.Id == id).Velocity.Y, rising, .001f); }
                else { Assert.Less(rising, .2f); }
            }
        }

        // 每 3 步发布一次的快照可能恰好落在迟到输入的目标步，此时服务端还没有补算。
        [UnityTest]
        public IEnumerator ArenaSnapshotSentBeforeALateJumpIsRewoundKeepsTheJumpInFlight()
        {
            const int target = 24, shown = target + 20;
            var link = new Link();
            using var client = new SandboxRemoteSession(link);
            yield return client.ConnectAsync("fixture", 1).ToCoroutine();
            link.Hello();
            yield return client.JoinRoomAsync(link.Epoch.ToString("D"), link.Room.ToString("D")).ToCoroutine();
            using var unrevised = ArenaSimulation.Create(new JoltWorldFactory(), new[] { 0, 1 }, 42, new ArenaRules());
            using var revised = ArenaSimulation.Create(new JoltWorldFactory(), new[] { 0, 1 }, 42, new ArenaRules());
            ulong id = revised.Players[0].BodyId;
            link.Snapshot(ArenaFrame(unrevised).ToByteString(), ByteString.Empty, 0, 0, true);
            client.PredictThrough(target - 1);
            client.PressButton(Action.Jump);
            client.UpdateNetwork();
            Assert.AreEqual(target, SandboxWire.ReadCommand(
                link.Requests.Single(r => r.SubmitCommand != null).SubmitCommand.Command).TargetTick);
            client.PredictThrough(shown);
            yield return null;

            void AssertInFlight(long tick)
            {
                while (revised.Tick < tick) { revised.Step(revised.Tick + 1 == target ? 1 : 0); }
                var expected = revised.Bodies.Single(b => b.Id == id).Position;
                var actual = client.PredictThrough(tick)!.Single(b => b.Id == id).Position;
                Assert.Greater(expected.Y, 1.5f);
                Assert.Less(V.Distance(actual, expected), .001f, $"Tick {tick}");
            }

            while (unrevised.Tick < target) { unrevised.Step(0); }
            link.Snapshot(ArenaFrame(unrevised).ToByteString(), ByteString.Empty, target, 0, false);
            AssertInFlight(shown + 1);
            yield return null;

            // 修订后的快照包含这次跳跃，应与本机预测一致，不再重放。
            using var settled = ArenaSimulation.Create(new JoltWorldFactory(), new[] { 0, 1 }, 42, new ArenaRules());
            while (settled.Tick < target + 3) { settled.Step(settled.Tick + 1 == target ? 1 : 0); }
            link.Ack(1, true, target + 1);
            link.Snapshot(ArenaFrame(settled).ToByteString(), ByteString.Empty, target + 3, 1, false);
            AssertInFlight(shown + 4);
            Assert.AreEqual(0, client.CorrectionSteps);
        }

        [UnityTest]
        public IEnumerator SnapshotThatSettlesTheJumpOrChangesBodiesIsReconciledAtOnce()
        {
            foreach (bool settled in new[] { true, false })
            {
                const int target = 24;
                var link = new Link();
                using var client = new SandboxRemoteSession(link);
                yield return client.ConnectAsync("fixture", 1).ToCoroutine();
                link.Hello();
                yield return client.JoinRoomAsync(link.Epoch.ToString("D"), link.Room.ToString("D")).ToCoroutine();
                using var arena = ArenaSimulation.Create(new JoltWorldFactory(), new[] { 0, 1 }, 42, new ArenaRules());
                link.Snapshot(ArenaFrame(arena).ToByteString(), ByteString.Empty, 0, 0, true);
                client.PredictThrough(target - 1);
                client.PressButton(Action.Jump);
                client.UpdateNetwork();
                client.PredictThrough(target + 20);
                yield return null;

                // 前者按到达步执行，与预测不同但已结算。后者未含跳跃，同时少了一个物体。
                while (arena.Tick < target + 3) { arena.Step(settled && arena.Tick + 1 == target + 2 ? 1 : 0); }
                var frame = ArenaFrame(arena);
                if (!settled)
                {
                    frame = SandboxWire.CreateWorld(arena.Bodies.Skip(1).ToArray(), 1, false, prediction: true);
                    frame.Players.Add(ArenaFrame(arena).Players);
                }
                long rebased = client.RebasedSnapshots;
                link.Snapshot(frame.ToByteString(), ByteString.Empty, target + 3, settled ? 1 : 0, false);
                Assert.AreEqual(rebased + 1, client.RebasedSnapshots, $"settled={settled}");
            }
        }

        [UnityTest]
        public IEnumerator LateResendOfTheSameStickDoesNotDelayAnUnrelatedCorrection()
        {
            var link = new Link();
            var held = new Command { Buttons = SandboxInputFrame.MoveMask, StickX = 100 };
            using var client = new SandboxRemoteSession(link, resendIntervalSteps: 3, readHeldInput: () => held);
            yield return client.ConnectAsync("fixture", 1).ToCoroutine();
            link.Hello();
            yield return client.JoinRoomAsync(link.Epoch.ToString("D"), link.Room.ToString("D")).ToCoroutine();
            var world = ArenaFrame();
            ulong id = world.Players[0].BodyId;
            link.Snapshot(world.ToByteString(), ByteString.Empty, 0, 0, true);
            client.UpdateNetwork();
            link.Ack(1, true, 1);
            World Predicted(long tick)
            {
                var frame = SandboxWire.CreateWorld(client.PredictThrough(tick)!, 1, false, prediction: true);
                frame.Players.Add(world.Players);
                return frame;
            }
            world.Players[0].StickX = 100;
            link.Snapshot(Predicted(6).ToByteString(), ByteString.Empty, 6, 1, false);
            Assert.AreEqual(1, client.MatchedSnapshots);
            client.UpdateNetwork();
            var resend = link.Requests.Last(r => r.SubmitCommand != null).SubmitCommand;
            Assert.AreEqual(2, resend.RequestSequence);
            long late = SandboxWire.ReadCommand(resend.Command).TargetTick + 1;
            var struck = Predicted(late);
            client.PredictThrough(late + 5);
            yield return null;
            struck.PredictionMotion[struck.Ids.IndexOf(id) * 9 + 2] += 2f;
            long rebased = client.RebasedSnapshots;
            link.Snapshot(struck.ToByteString(), ByteString.Empty, late, 1, false);
            Assert.AreEqual(rebased + 1, client.RebasedSnapshots);
            Assert.Greater(client.PredictThrough(late + 5)!.Single(b => b.Id == id).Velocity.Z, 1f);
        }

        [UnityTest]
        public IEnumerator ArenaMatchingHistoryKeepsLiveWorldAndVelocityMismatchReplaysOnlyTheOverlap()
        {
            var link = new Link();
            using var client = new SandboxRemoteSession(link);
            yield return client.ConnectAsync("fixture", 1).ToCoroutine();
            link.Hello();
            yield return client.JoinRoomAsync(link.Epoch.ToString("D"), link.Room.ToString("D")).ToCoroutine();
            using var arena = ArenaSimulation.Create(new JoltWorldFactory(),
                new[] { 0, 1 }, 42, new ArenaRules());
            var initial = SandboxWire.CreateWorld(arena.Bodies, 1, false, prediction: true);
            foreach (var player in arena.Players)
            {
                initial.Players.Add(new ArenaSeat
                    { Seat = player.Seat, BodyId = player.BodyId, Lives = player.Lives });
            }
            link.Snapshot(initial.ToByteString(), ByteString.Empty, 0, 0, true);
            var third = SandboxWire.CreateWorld(client.PredictThrough(3)!, 1, false, prediction: true);
            third.Players.Add(initial.Players);
            var live = client.LocalPrediction;
            client.PredictThrough(8);
            link.Snapshot(third.ToByteString(), ByteString.Empty, 3, 0, false);
            Assert.AreSame(live, client.LocalPrediction);
            Assert.AreEqual(8, client.PredictedBallTick);
            Assert.AreEqual(1, client.MatchedSnapshots);
            Assert.AreEqual(0, client.CorrectionSteps);
            var ninthBodies = client.PredictThrough(9)!;
            // 交付同一个 Tick 的修订观察，位置相同，只有速度不同。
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
            var seats = new[] { new ArenaSeat { Seat = 0, BodyId = 1, Lives = 5 } };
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
            // 让 B 持续向右，并显式控制接触关系，以覆盖两次分离之间
            // 只绘制了一次接触的情况。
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
        public void NearbyPlayerUsesPredictedTrajectoryBeforeImpactAndWaitsForSustainedSeparation()
        {
            using var source = new JoltWorldFactory().Create();
            var a = new BodyDefinition(1, ShapeKind.Sphere, true, new V(.55f), V.Zero, Q.Identity);
            var b = new BodyDefinition(2, ShapeKind.Sphere, true, new V(.55f), new V(5, 0, 0), Q.Identity);
            source.Add(a);
            source.Add(b);
            var players = new[] { new ArenaSeat { Seat = 0, BodyId = 1 }, new ArenaSeat { Seat = 1, BodyId = 2 } };
            using var world = new SandboxPredictedBodies(new JoltWorldFactory(), source.GetBodies(), players, 0);
            var playback = new ArenaPlayback();
            var shown = Pose.identity;
            void Draw(float x, float z, float vx, bool advance = true, bool contact = false)
            {
                if (advance) { world.Step(); }
                if (contact) { world.Affected.Add(2); }
                var bodies = new[] { new ObservedBody(a, V.Zero, Q.Identity, V.Zero, V.Zero, true),
                    new ObservedBody(b, new V(x, 0, z), Q.Identity, new V(vx, 0, 0), V.Zero, true) };
                double now = world.Tick / 60d;
                playback.Observe(world.Tick, bodies, now);
                playback.Begin(now, .1f, .5f, world, bodies);
                shown = playback.Present(1, bodies[1], shown, false);
            }
            for (int i = 0; i < 15; i++) { Draw(2, 2, -5); }
            Assert.False(playback.FollowsPrediction(2), "A trajectory passing beside A must stay on network playback");
            double previousNetworkTick = playback.Tick;
            Draw(2, 2, -5);
            double speed = playback.Tick - previousNetworkTick;
            double lastShownTick = playback.Tick;
            for (int i = 0; i < 7; i++) { world.Step(); }
            Draw(2, 0, -5);
            Assert.True(playback.FollowsPrediction(2));
            Assert.AreEqual(lastShownTick + 8 * speed, playback.PresentedTick(2), .00001,
                "Continue from the previous display at its existing speed across the long draw interval");
            Assert.False(world.Touching(1, 2));
            Draw(1.1f, 0, -2, contact: true);
            for (int i = 0; i < 6; i++) { Draw(1.4f, 0, 1); }
            for (int i = 0; i < 12; i++) { Draw(1.4f, 0, 1, advance: false); }
            Assert.True(playback.FollowsPrediction(2), "Repeated renders cannot spend the eight-step grace period");
            Draw(1.3f, 0, -2);
            for (int i = 0; i < 8; i++) { Draw(1.4f, 0, 0); }
            Assert.True(playback.FollowsPrediction(2), "A second approach resets the separation timer");
            Draw(1.4f, 0, 0);
            Assert.False(playback.FollowsPrediction(2), "Two balls parked apart must eventually return to the network");
            // 在尚未交回网络的减速途中再次接近，应延续当前速度。实际碰撞也不能跳过剩余帧差。
            double previous = playback.PresentedTick(2);
            Draw(1.4f, 0, 0);
            double shownTick = playback.PresentedTick(2);
            double releaseSpeed = shownTick - previous;
            Assert.That(releaseSpeed, Is.InRange(.49, .99999));
            Draw(1.3f, 0, -2);
            Assert.AreEqual(releaseSpeed, playback.PresentedTick(2) - shownTick, .00001);
            for (int i = 0; i < 55; i++)
            {
                shownTick = playback.PresentedTick(2);
                world.Step();
                world.Affected.Add(2);
                Draw(1.3f, 0, -2, advance: false);
                Assert.That(playback.PresentedTick(2) - shownTick, Is.InRange(0, 1.500001));
                if (i == 0) { Assert.Less(playback.PresentedTick(2), world.Tick); }
            }
            Assert.AreEqual(world.Tick, playback.PresentedTick(2), .00001);
            for (int i = 0; i < 36; i++) { Draw(1.4f, 0, 0); }
            Assert.AreEqual(playback.Tick, playback.PresentedTick(2), .0001);
        }

        [TestCase(2, false)]
        [TestCase(18, true)]
        public void ApproachStartsAccordingToDisplayedGapAndReleasesWhenALateralPassWillMiss(int lag, bool shouldStart)
        {
            using var source = new JoltWorldFactory().Create();
            var a = new BodyDefinition(1, ShapeKind.Sphere, true, new V(.55f), V.Zero, Q.Identity);
            var b = new BodyDefinition(2, ShapeKind.Sphere, true, new V(.55f), new V(5, 0, 0), Q.Identity);
            source.Add(a);
            source.Add(b);
            var players = new[] { new ArenaSeat { Seat = 0, BodyId = 1 }, new ArenaSeat { Seat = 1, BodyId = 2 } };
            using var world = new SandboxPredictedBodies(new JoltWorldFactory(), source.GetBodies(), players, 0);
            var playback = new ArenaPlayback();
            var shown = Pose.identity;
            void Draw(float vx, float z = 0)
            {
                world.Step();
                var bodies = new[] { new ObservedBody(a, V.Zero, Q.Identity, V.Zero, V.Zero, true),
                    new ObservedBody(b, new V(5, 0, z), Q.Identity, new V(vx, 0, 0), V.Zero, true) };
                double now = world.Tick / 60d;
                playback.Observe(world.Tick, bodies, now);
                playback.Begin(now, lag / 60f, .5f, world, bodies);
                shown = playback.Present(1, bodies[1], shown, false);
            }
            for (int i = 0; i < 40; i++) { Draw(0); }
            // 画面比采样轨迹更靠左。纠偏不能在拐开交回时把仍向左滑的 B 往右拉。
            shown.position += Vector3.left;
            Draw(-4);
            Assert.AreEqual(shouldStart, playback.FollowsPrediction(2));
            if (!shouldStart) { return; }

            for (int i = 0; i < 10; i++) { Draw(-4); }
            // 仍在径向靠近，但保持当前方向会从侧面错过，且尚未发生过接触。
            for (int i = 0; i < 4; i++)
            {
                double previous = playback.PresentedTick(2);
                float beforeX = shown.position.x;
                Draw(-4, 2);
                Assert.LessOrEqual(shown.position.x, beforeX + .00001f);
                Assert.That(playback.PresentedTick(2) - previous, Is.InRange(.01, 1.500001));
            }
            Assert.False(playback.FollowsPrediction(2));
            for (int i = 0; i < 80; i++)
            {
                double previous = playback.PresentedTick(2);
                float beforeX = shown.position.x;
                Draw(-4, 2);
                Assert.LessOrEqual(shown.position.x, beforeX + .00001f);
                Assert.That(playback.PresentedTick(2) - previous, Is.InRange(.01, 1.500001));
            }
            Assert.AreEqual(playback.Tick, playback.PresentedTick(2), .00001);
        }

        [Test]
        public void RechaseAcrossMissingPredictionHistoryHoldsThePoseAndResumesAtBoundedSpeed()
        {
            using var source = new JoltWorldFactory().Create();
            var a = new BodyDefinition(1, ShapeKind.Sphere, true, new V(.55f), V.Zero, Q.Identity);
            var b = new BodyDefinition(2, ShapeKind.Sphere, true, new V(.55f), new V(2, 0, 0), Q.Identity);
            source.Add(a);
            source.Add(b);
            var seats = new[] { new ArenaSeat { Seat = 0, BodyId = 1 }, new ArenaSeat { Seat = 1, BodyId = 2 } };
            var initial = source.GetBodies();
            using var world = new SandboxPredictedBodies(new JoltWorldFactory(), initial, seats, 0, 20);
            var playback = new ArenaPlayback();
            playback.Observe(0, initial, 0);
            playback.Begin(0, .1f, .5f, world, initial);
            var bodies = new[] { initial[0], new ObservedBody(b, b.Position, Q.Identity, new V(-5, 0, 0), V.Zero, true) };
            var shown = new Pose(new Vector3(2, 0, 0), Quaternion.identity);
            double previous = 0;
            // 只收到第 0 步，重建的预测历史从 20 开始，途中无法取到 1 至 19 的位置。
            for (int i = 1; i <= 130; i++)
            {
                world.Step();
                playback.Begin(i / 60d, .1f, .5f, world, bodies);
                shown = playback.Present(1, bodies[1], shown, false);
                double tick = playback.PresentedTick(2);
                Assert.That(tick - previous, Is.InRange(0, 1.500001));
                if (tick < 20) { Assert.AreEqual(new Vector3(2, 0, 0), shown.position); }
                previous = tick;
            }
            Assert.AreEqual(world.Tick, previous, .00001);
        }

        [Test]
        public void RevisedSnapshotDuringApproachKeepsThePreviouslyShownFractionalPose()
        {
            using var source = new JoltWorldFactory().Create();
            var a = new BodyDefinition(1, ShapeKind.Sphere, true, new V(.55f), V.Zero, Q.Identity);
            var b = new BodyDefinition(2, ShapeKind.Sphere, true, new V(.55f), new V(3, 0, 0), Q.Identity);
            source.Add(a);
            source.Add(b);
            var seats = new[] { new ArenaSeat { Seat = 0, BodyId = 1 }, new ArenaSeat { Seat = 1, BodyId = 2 } };
            using var world = new SandboxPredictedBodies(new JoltWorldFactory(), source.GetBodies(), seats, 0);
            var playback = new ArenaPlayback();
            var shown = Pose.identity;
            void Draw(float x, float vx, bool observe)
            {
                var local = world.CurrentBodies[0];
                var bodies = new[] { local, new ObservedBody(b,
                    new V(x, local.Position.Y, 0), Q.Identity, new V(vx, local.Velocity.Y, 0), V.Zero, true) };
                double now = world.Tick / 60d;
                if (observe) { playback.Observe(world.Tick, bodies, now); }
                playback.Begin(now, .1f, .5f, world, bodies);
                shown = playback.Present(1, bodies[1], shown, false);
            }
            for (int i = 0; i < 15; i++) { world.Step(); Draw(3, 0, true); }
            for (int i = 0; i < 9; i++)
            {
                world.Step();
                Draw(3, -6, false);
                double sampled = playback.PresentedTick(2);
                if (sampled > 15.001 && Math.Abs(sampled - Math.Round(sampled)) > .001) { break; }
            }
            double tick = playback.PresentedTick(2);
            Assert.True(playback.FollowsPrediction(2));
            Assert.That(tick, Is.InRange(15.001, world.Tick - .001));
            Assert.Greater(Math.Abs(tick - Math.Round(tick)), .001);
            float before = shown.position.x;
            Draw(2.5f, -6, true);
            Assert.AreEqual(tick, playback.PresentedTick(2));
            Assert.AreEqual(before, shown.position.x, .00001f);
        }

        [TestCase(30, false, false)]
        [TestCase(60, false, false)]
        [TestCase(120, false, false)]
        [TestCase(20, true, false)]
        [TestCase(60, false, true)]
        public void RecontactWithASettledBallClosesTheRecordedWallGapWithoutASingleFrameJump(int fps, bool replaceWorld, bool oblique)
        {
            using var source = new JoltWorldFactory().Create();
            source.Add(new BodyDefinition(1, ShapeKind.Sphere, true, new V(.5f), V.Zero, Q.Identity));
            var remote = new BodyDefinition(2, ShapeKind.Sphere, true, new V(.5f), new V(10.770583f, 0, 0), Q.Identity);
            source.Add(remote);
            var seats = new[] { new ArenaSeat { Seat = 0, BodyId = 1, Lives = 5 } };
            using var forecast = new SandboxPredictedBodies(new JoltWorldFactory(), source.GetBodies(), seats, 0, 184);
            var playback = new ArenaPlayback();
            var bodies = forecast.CurrentBodies;
            forecast.Affected.Add(2);
            var rebound = bodies.ToArray();
            rebound[1] = new ObservedBody(remote, remote.Position, Q.Identity, new V(-.01f, 0, 0), V.Zero, true);
            var start = oblique ? new Vector3(remote.Position.X - .05f, 0, .55f) : new Vector3(10.217679f, 0, 0);
            var shown = new Pose(start, Quaternion.identity);
            for (int frame = 0; frame <= 3 * fps; frame++)
            {
                Vector3 previous = shown.position;
                // 加入一个耗时较长的帧，验证漏绘的帧不会造成校正额度积压。
                double now = (double)frame / fps + (frame >= 4 ? .2 : 0);
                using var replacement = replaceWorld
                    ? new SandboxPredictedBodies(new JoltWorldFactory(), bodies, seats, 0, 184 + frame) : null;
                var current = replacement ?? forecast;
                current.Affected.Add(2);
                playback.Begin(now, .1f, .5f, current, frame <= 1 ? rebound : current.CurrentBodies);
                shown = playback.Present(1, bodies[1], shown, false);
                Assert.LessOrEqual(Vector3.Distance(shown.position, previous), .010002f);
                Assert.GreaterOrEqual(shown.position.x, previous.x);
                if (frame <= 1) { Assert.AreEqual(previous, shown.position, "Do not correct forward during the rebound"); }
            }
            Assert.Less(Vector3.Distance(SandboxDisplay.Vector(bodies[1].Position), shown.position), .00001f);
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
        public IEnumerator ArenaRetriesReleasedStickUntilConfirmedWithoutRepeatingJump()
        {
            var link = new Link();
            var held = new Command { Buttons = SandboxInputFrame.MoveMask, StickX = 100 };
            using var client = new SandboxRemoteSession(link, resendIntervalSteps: 3, readHeldInput: () => held);
            yield return client.ConnectAsync("fixture", 1).ToCoroutine();
            link.Hello();
            yield return client.JoinRoomAsync(link.Epoch.ToString("D"), link.Room.ToString("D")).ToCoroutine();
            var world = ArenaFrame().ToByteString();
            link.Snapshot(world, ByteString.Empty, 100, 0, true);
            client.PressButton(Action.Jump);
            client.UpdateNetwork();

            void Poll(long tick)
            {
                link.Snapshot(world, ByteString.Empty, tick, 0, false);
                client.UpdateNetwork();
            }
            Poll(103);
            held.StickX = 0;
            held.Buttons = 0;
            Poll(104);
            link.Ack(3, false, 105);
            Poll(107);
            Poll(110);
            link.Ack(4, true, 108);
            Poll(120);
            var frames = link.Requests.Where(r => r.SubmitCommand != null)
                .Select(r => SandboxWire.ReadCommand(r.SubmitCommand.Command)).ToArray();
            CollectionAssert.AreEqual(new[] { SandboxInputFrame.MoveMask | SandboxInputFrame.JumpMask,
                SandboxInputFrame.MoveMask, 0UL, 0UL, 0UL }, frames.Select(frame => frame.Buttons));
            CollectionAssert.AreEqual(new[] { 100, 100, 0, 0, 0 }, frames.Select(frame => frame.StickX));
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
            // 成员刷新和重连恢复可能再次附带同一步的观察及事件。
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

            // 控制纪元也是房间身份的一部分，即使新旧房间碰巧使用相同 UUID。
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
            link.JsonFrame(1, 0, true, visibleEvent: "first"); // 请求的基线早于已经推送的帧。
            CollectionAssert.AreEqual(new[] { "first", "second" }, events);
            Assert.AreEqual(2, client.Tick);
            Assert.True(client.CanAct);
        }

        private static World ArenaFrame()
        {
            using var arena = ArenaSimulation.Create(new JoltWorldFactory(), new[] { 0, 1 }, 42, new ArenaRules());
            return ArenaFrame(arena);
        }

        private static World ArenaFrame(ArenaSimulation arena)
        {
            var frame = SandboxWire.CreateWorld(arena.Bodies, 1, false, prediction: true);
            foreach (var player in arena.Players)
            {
                frame.Players.Add(new ArenaSeat { Seat = player.Seat, BodyId = player.BodyId, Lives = player.Lives,
                    NextJumpTick = player.NextJumpTick });
            }
            return frame;
        }
    }
}
