#nullable enable
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using AiNative.GridGame.Multiplayer.Protocol;
using AiNative.GridGame.Multiplayer.Protocol.Wire;
using AiNative.Multiplayer.Protocol.Wire;
using Google.Protobuf;
using System.Threading;
using AiNative.Examples.GridGame.Play;
using AiNative.GridGame;
using AiNative.Multiplayer.Protocol.Messages;
using AiNative.Multiplayer.Protocol.Serialization;
using AiNative.Unity.Multiplayer;
using AiNative.UnityCore.Network;
using Cysharp.Threading.Tasks;
using NUnit.Framework;
using UnityEngine.TestTools;

namespace AiNative.Examples.GridGame.PlayTests
{
    public sealed class GridRemoteOrderingTests
    {
        private const string Epoch = "12345678-1234-1234-1234-123456781234";
        private const string Room = "12345678-1234-1234-1234-123456782222";
        private const string Player = "12345678-1234-1234-1234-123456783333";
        private const string Opponent = "12345678-1234-1234-1234-123456784444";
        private static ByteString Uuid(string value) => WireUuid.Encode(Guid.Parse(value));
        private static MatchRef Match => new MatchRef { ControlEpoch = Uuid(Epoch), RoomId = Uuid(Room) };

        [Test]
        public void RoomCodePreservesBothClientFormatsAndRejectsOtherGames()
        {
            string legacy = RoomInvitation.Format(null, Epoch, Room);
            string qualified = RoomInvitation.Format("physics-sandbox", Epoch, Room);
            Assert.AreEqual(Epoch + "/" + Room, legacy);
            Assert.AreEqual("physics-sandbox/" + legacy, qualified);
            Assert.IsTrue(RoomInvitation.TryParse("  " + legacy + "  ", null, out string epoch, out string room));
            Assert.AreEqual(Epoch, epoch);
            Assert.AreEqual(Room, room);
            Assert.IsTrue(RoomInvitation.TryParse(qualified, "physics-sandbox", out epoch, out room));
            Assert.AreEqual(Epoch, epoch);
            Assert.AreEqual(Room, room);
            Assert.IsFalse(RoomInvitation.TryParse(legacy, "physics-sandbox", out _, out _));
            Assert.IsFalse(RoomInvitation.TryParse(qualified, null, out _, out _));
            Assert.IsFalse(RoomInvitation.TryParse(qualified, "another-game", out _, out _));
            Assert.IsFalse(RoomInvitation.TryParse("physics-sandbox/" + Epoch + "/broken", "physics-sandbox", out _, out _));
        }

        [UnityTest]
        public IEnumerator DuplicateGapAndOldConnectionNeverReplayAnimations()
        {
            var transport = new ScriptedClient();
            using var session = new GridRemoteSession(transport);
            var presented = new List<string>();
            session.Frame += (baseline, events) =>
            {
                if (baseline) { Assert.AreEqual(0, events.Count); }
                else { Assert.IsInstanceOf<TurnChanged>(events.Single()); }
                presented.Add((baseline ? "snapshot-" : "action-") + session.Tick);
            };
            yield return session.ConnectAsync("first", 1001).ToCoroutine();
            var first = transport.Current;
            first.Welcome(1);
            yield return session.JoinRoomAsync(Epoch, Room).ToCoroutine();
            first.Reply("JoinRoom", Snapshot(0, 10));
            first.Push(Update(1, 11));
            first.Push(Update(1, 11));
            CollectionAssert.AreEqual(new[] { "snapshot-0", "action-1" }, presented);

            first.Push(Update(3, 13));
            Assert.IsFalse(session.CanSubmit);
            Assert.AreEqual(1, session.Tick, "A missing Tick must freeze the last rendered board");
            first.Push(Update(4, 14));
            Assert.AreEqual(1, first.Requests.Count(message => message.BodyCase == ClientEnvelope.BodyOneofCase.GetRoom),
                "Resynchronization must have only one outstanding request");
            first.Reply("GetRoom", Snapshot(4, 14));
            CollectionAssert.AreEqual(new[] { "snapshot-0", "action-1", "snapshot-4" }, presented);

            var lateMessage = first.CaptureReceiver();
            var lateClose = first.CaptureDisconnect();
            yield return session.DisconnectAsync().ToCoroutine();
            yield return session.ConnectAsync("second", 1002).ToCoroutine();
            var second = transport.Current;
            Assert.AreNotSame(first, second);
            second.Welcome(2);
            second.Push(Update(5, 17)); // arrives before the new connection's baseline
            Assert.AreEqual(3, presented.Count);
            Assert.IsFalse(session.HasBaseline);
            second.Reply("ResumeRoom", Snapshot(4, 16));
            lateMessage(Update(5, 17));
            lateClose(DisconnectReason.TransportError);
            Assert.IsTrue(session.HasBaseline, "Old callbacks must not close or advance the new connection");
            Assert.AreEqual(4, session.Tick);
            second.Push(Update(5, 17));
            CollectionAssert.AreEqual(new[] { "snapshot-0", "action-1", "snapshot-4", "snapshot-4", "action-5" }, presented);
            Assert.AreEqual(5, session.Tick);
        }

        [UnityTest]
        public IEnumerator ChangedPieceIdentityClosesBeforePublishingTick()
        {
            // Replace A's ID, then exchange the two existing IDs between sides.
            foreach (var identities in new[] { (a: 3, b: 2), (a: 2, b: 1) })
            {
                var transport = new ScriptedClient();
                using var session = new GridRemoteSession(transport);
                int frames = 0;
                session.Frame += (_, __) => frames++;
                yield return session.ConnectAsync("test", 1001).ToCoroutine();
                var connection = transport.Current;
                connection.Welcome(1);
                yield return session.JoinRoomAsync(Epoch, Room).ToCoroutine();
                connection.Reply("JoinRoom", Snapshot(0, 10));
                var baseline = session.View;
                connection.Push(Update(1, 11, identities.a, identities.b));
                Assert.AreEqual("InvalidGridPayload", session.LastError);
                Assert.IsFalse(session.Welcomed);
                Assert.IsFalse(session.HasBaseline);
                Assert.IsFalse(session.CanSubmit);
                Assert.AreSame(baseline, session.View);
                Assert.AreEqual(0, session.Tick);
                Assert.AreEqual(10, session.Revision);
                Assert.AreEqual(1, frames);
            }
        }

        private static ClientEnvelope Snapshot(int tick, int revision)
        {
            var board = new Board { Width = 5, Height = 5, Obstacles = new Points() };
            board.Obstacles.Items.Add(new Point { X = 2, Y = 2 });
            var snapshot = new RoomSnapshot { Match = Match, Revision = revision, Status = "Running", Seat = 1,
                Players = new RoomPlayers(), Configuration = board.ToByteString(), Tick = tick,
                Observation = Observation(tick), LastRequestSequence = tick / 2, EndReasonNull = true };
            snapshot.Players.Items.Add(new RoomPlayer { PlayerId = Uuid(Opponent), Seat = 0, Online = true });
            snapshot.Players.Items.Add(new RoomPlayer { PlayerId = Uuid(Player), Seat = 1, Online = true });
            if (tick == 0) { snapshot.LastCommandResultNull = true; }
            else
            {
                snapshot.LastCommandResult = new CommandResult { Match = Match, RequestSequence = tick / 2, Consumed = true,
                    Code = "Ok", InputSequence = tick, Tick = tick, Accepted = true, Revision = 10 + tick, RuleErrorNull = true };
            }
            return new ClientEnvelope { RoomSnapshot = snapshot };
        }

        private static byte[] Update(int tick, int revision, int unitA = 1, int unitB = 2)
        {
            var update = new StateUpdate { Match = Match, Revision = revision, Status = "Running", Tick = tick,
                InputSequence = tick, ActorSeat = (tick - 1) % 2, RequestSequence = (tick + 1) / 2,
                Accepted = true, RuleErrorNull = true, EndReasonNull = true, Observation = Observation(tick, unitA, unitB),
                Events = GridWire.EncodeEvents(new[] { new TurnChanged(SideAfter(tick), tick + 1) }) };
            return Body(new ClientEnvelope { StateUpdate = update });
        }

        private static ByteString Observation(int tick, int unitA = 1, int unitB = 2)
        {
            var units = new[] { new UnitDefinition(unitA, Side.A, new GridPosition(0, 0), 4),
                new UnitDefinition(unitB, Side.B, new GridPosition(2, 0), 4) };
            var view = new GridGameView(5, 5, Array.Empty<GridPosition>(), units, SideAfter(tick), 2, tick + 1, null);
            return GridWire.EncodeObservation(view);
        }

        private static Side SideAfter(int tick) => tick % 2 == 0 ? Side.A : Side.B;
        private static byte[] Body(ClientEnvelope envelope)
        {
            envelope.ProtocolVersion = MultiplayerCodec.Version;
            return MultiplayerCodec.Encode(envelope, MessageDirection.ServerToClient);
        }

        private sealed class ScriptedClient : IMessageClient
        {
            public ScriptedConnection Current { get; private set; } = null!;
            public UniTask<IMessageConnection> ConnectAsync(string host, int port, CancellationToken cancellationToken = default)
            {
                Current = new ScriptedConnection();
                return UniTask.FromResult<IMessageConnection>(Current);
            }
        }

        private sealed class ScriptedConnection : IMessageConnection
        {
            public readonly List<ClientEnvelope> Requests = new List<ClientEnvelope>();
            public event MessageReceivedHandler? MessageReceived;
            public event Action<DisconnectReason>? Disconnected;

            public MessageReceivedHandler CaptureReceiver() => MessageReceived!;
            public Action<DisconnectReason> CaptureDisconnect() => Disconnected!;
            public void Push(byte[] bytes) => MessageReceived!(bytes);
            public void Reply(string request, ClientEnvelope response)
            {
                response.RequestId = Requests.Last(message => message.BodyCase.ToString() == request).RequestId;
                Push(Body(response));
            }

            public void Welcome(int generation)
            {
                var welcome = new Welcome { ControlEpoch = Uuid(Epoch), PlayerId = Uuid(Player),
                    ResumeToken = "fixture-token", ConnectionGeneration = generation };
                if (generation == 1) { welcome.ActiveMatchNull = true; }
                else { welcome.ActiveMatch = Match; }
                Reply("Hello", new ClientEnvelope { Welcome = welcome });
            }

            public UniTask SendAsync(byte[] message)
            {
                Assert.IsTrue(MultiplayerCodec.TryDecode(message, MessageDirection.ClientToServer, out var decoded, out _));
                Requests.Add(decoded!);
                return UniTask.CompletedTask;
            }

            public UniTask CloseAsync()
            {
                Disconnected?.Invoke(DisconnectReason.LocalClose);
                return UniTask.CompletedTask;
            }
        }
    }
}
