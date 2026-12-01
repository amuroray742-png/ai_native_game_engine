#nullable enable
using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using AiNative.Examples.GridGame.Play;
using AiNative.GridGame;
using AiNative.Multiplayer.Protocol.Messages;
using AiNative.Multiplayer.Protocol.Serialization;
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
        private static object Match => new { controlEpoch = Epoch, roomId = Room };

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
            first.Reply("RoomSnapshot", "JoinRoom", Snapshot(0, 10));
            first.Push(Update(1, 11));
            first.Push(Update(1, 11));
            CollectionAssert.AreEqual(new[] { "snapshot-0", "action-1" }, presented);

            first.Push(Update(3, 13));
            Assert.IsFalse(session.CanSubmit);
            Assert.AreEqual(1, session.Tick, "A missing Tick must freeze the last rendered board");
            first.Push(Update(4, 14));
            Assert.AreEqual(1, first.Requests.Count(message => message.Type == "GetRoom"),
                "Resynchronization must have only one outstanding request");
            first.Reply("RoomSnapshot", "GetRoom", Snapshot(4, 14));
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
            second.Reply("RoomSnapshot", "ResumeRoom", Snapshot(4, 16));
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
                connection.Reply("RoomSnapshot", "JoinRoom", Snapshot(0, 10));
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

        private static object Snapshot(int tick, int revision)
        {
            return new
            {
                match = Match, revision = Count(revision), status = "Running", seat = 1,
                players = new[] { new { playerId = Opponent, seat = 0, online = true }, new { playerId = Player, seat = 1, online = true } },
                configuration = new { width = 5, height = 5, obstacles = new[] { new { x = 2, y = 2 } } },
                tick = Count(tick), observation = Observation(tick),
                lastRequestSequence = Count(tick / 2), lastCommandResult = tick == 0 ? null : new {
                    match = Match, requestSequence = Count(tick / 2), consumed = true, code = "Ok", inputSequence = Count(tick),
                    tick = Count(tick), accepted = true, revision = Count(10 + tick), ruleError = (string?)null },
                endReason = (string?)null
            };
        }

        private static byte[] Update(int tick, int revision, int unitA = 1, int unitB = 2)
        {
            return Body("StateUpdate", null, new
            {
                match = Match, revision = Count(revision), status = "Running", tick = Count(tick),
                inputSequence = Count(tick), actorSeat = (tick - 1) % 2, requestSequence = Count((tick + 1) / 2),
                accepted = true, ruleError = (string?)null,
                events = new[] { new { type = "TurnChanged", side = SideAfter(tick), turnIndex = Count(tick + 1) } },
                observation = Observation(tick, unitA, unitB), endReason = (string?)null
            });
        }

        private static object Observation(int tick, int unitA = 1, int unitB = 2) => new
        {
            units = new[] { new { id = unitA, side = "A", x = 0, y = 0, health = 4 },
                            new { id = unitB, side = "B", x = 2, y = 0, health = 4 } },
            activeSide = SideAfter(tick), actionPoints = 2, turnIndex = Count(tick + 1), winner = (string?)null
        };

        private static string SideAfter(int tick) => tick % 2 == 0 ? "A" : "B";
        private static string Count(int value) => value.ToString(CultureInfo.InvariantCulture);
        private static byte[] Body(string type, string? id, object payload) =>
            MultiplayerCodec.Encode(type, id, JsonSerializer.SerializeToElement(payload), MessageDirection.ServerToClient);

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
            public readonly List<MultiplayerMessage> Requests = new List<MultiplayerMessage>();
            public event MessageReceivedHandler? MessageReceived;
            public event Action<DisconnectReason>? Disconnected;

            public MessageReceivedHandler CaptureReceiver() => MessageReceived!;
            public Action<DisconnectReason> CaptureDisconnect() => Disconnected!;
            public void Push(byte[] bytes) => MessageReceived!(bytes);
            public void Reply(string type, string request, object payload) =>
                Push(Body(type, Requests.Last(message => message.Type == request).RequestId, payload));
            public void Welcome(int generation) => Reply("Welcome", "Hello", new
            {
                controlEpoch = Epoch, playerId = Player, resumeToken = "fixture-token",
                connectionGeneration = Count(generation), activeMatch = generation == 1 ? null : Match
            });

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
