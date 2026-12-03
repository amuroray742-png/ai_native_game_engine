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
            public readonly Guid Epoch = Guid.NewGuid(), Room = Guid.NewGuid(), Player = Guid.NewGuid();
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
                if (reply) { frame.RequestId = Requests[Requests.Count - 1].RequestId; }
                frame.ProtocolVersion = MultiplayerCodec.Version;
                MessageReceived!(MultiplayerCodec.Encode(frame, MessageDirection.ServerToClient));
            }
            public void Hello() => Receive(new ClientEnvelope { Welcome = new Welcome {
                ControlEpoch = WireUuid.Encode(Epoch), PlayerId = WireUuid.Encode(Player), ConnectionGeneration = 1,
                ResumeToken = "sandbox-fixture", ActiveMatchNull = true } }, true);
            public void Snapshot(IReadOnlyList<ObservedBody> bodies, long tick, long processed, bool reply) =>
                Snapshot(SandboxWire.EncodeWorld(bodies, 1, false, prediction: true), ByteString.Empty, tick, processed, reply);
            public void Snapshot(ByteString observation, ByteString configuration, long tick, long processed, bool reply)
            {
                var frame = new RoomSnapshot { Match = Match, Status = "Running", Tick = tick, Seat = 0, Revision = tick + 2,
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
                Receive(new ClientEnvelope { CommandResult = result }, true);
            }
        }

        private sealed class Counter : IDisposable
        {
            public int Score;
            public Counter(int score) { Score = score; }
            public void Dispose() { }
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
            link.Ack(1, false, 1);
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
                Assert.AreEqual(1, link.Requests.Count(f => f.SubmitCommand != null), "second local push is queued");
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
