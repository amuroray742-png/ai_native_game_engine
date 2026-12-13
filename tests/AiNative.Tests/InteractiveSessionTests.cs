using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using AiNative.Headless;
using AiNative.Hosting;
using Xunit;

namespace AiNative.Tests
{
    public sealed class InteractiveSessionTests
    {
        private static JsonElement[] Run(string[] args, params string[] requests)
        {
            using var input = new StringReader(string.Join("\n", requests));
            using var output = new StringWriter();
            var cli = new CliRunner(Fixtures.Registry(), _ => Fixtures.Environment());
            Assert.Equal(0, cli.Run(args, input, output, TextWriter.Null));
            return output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(Fixtures.Json).ToArray();
        }

        private static string[] Game(string name = "grid") =>
            new[] { "session", "--scenario", Fixtures.Data(name + ".scenario.json"), "--seed", "42" };

        [Fact]
        public void MalformedInputAndPendingCommandsCannotOverwriteTheSnapshot()
        {
            var replies = Run(Game(), "bad", """{"op":"exit","extra":0}""", """{"op":"restore"}""",
                """{"op":"save"}""", """{"op":"submit","command":{"type":"Move"}}""",
                """{"op":"submit","command":{"type":"EndTurn","side":"A"}}""",
                """{"op":"save"}""", """{"op":"actions"}""", """{"op":"restore"}""",
                """{"op":"observe"}""", """{"op":"advance"}""", """{"op":"restore"}""", """{"op":"save"}""",
                """{"op":"exit"}""", """{"op":"advance"}""");
            Assert.Equal(14, replies.Length);
            Assert.Equal("InvalidJson", replies[0].GetProperty("code").GetString());
            Assert.False(replies[1].GetProperty("ok").GetBoolean());
            Assert.Equal("NoSnapshot", replies[2].GetProperty("code").GetString());
            Assert.False(replies[4].GetProperty("ok").GetBoolean());
            Assert.Equal(1, replies[5].GetProperty("pending").GetInt32());
            foreach (var reply in replies.Skip(6).Take(3))
            {
                Assert.Equal("PendingCommands", reply.GetProperty("code").GetString());
            }
            Assert.Equal("A", replies[9].GetProperty("data").GetProperty("activeSide").GetString());
            Assert.Equal("B", replies[10].GetProperty("data").GetProperty("observation").GetProperty("activeSide").GetString());
            Assert.Equal("0", replies[11].GetProperty("tick").GetString());
            Assert.Equal(replies[3].GetRawText(), replies[12].GetRawText());
        }

        [Fact]
        public void GridQueryIsReadOnlyAndOffersExactlyTheThreeInitialMoves()
        {
            var replies = Run(Game(), """{"op":"describe"}""", """{"op":"save"}""",
                """{"op":"actions"}""", """{"op":"save"}""");
            Assert.True(replies[0].GetProperty("data").GetProperty("game").GetProperty("commandSchema").TryGetProperty("Move", out _));
            var data = replies[2].GetProperty("data");
            Assert.True(data.GetProperty("exhaustive").GetBoolean());
            var choices = data.GetProperty("commands").EnumerateArray().ToArray();
            Assert.Equal(3, choices.Length);
            Assert.Equal(replies[1].GetRawText(), replies[3].GetRawText());
            using var directory = new TestDirectory();
            string file = directory.Write("game.json", replies[1].GetProperty("data"));
            foreach (var choice in choices)
            {
                var trace = Run(new[] { "session", "--snapshot", file },
                    JsonSerializer.Serialize(new { op = "submit", command = choice }), """{"op":"advance"}""");
                Assert.True(trace[1].GetProperty("data").GetProperty("result").GetProperty("inputs")[0].GetProperty("accepted").GetBoolean());
            }
        }

        [Fact]
        public void PhysicsActionsAreSamplesAndRestoreReplaysTheSameImpulse()
        {
            const string action = """{"op":"submit","command":{"type":"Input","seat":0,"stickX":100,"stickZ":0,"jump":true}}""";
            var replies = Run(Game("physics"), """{"op":"actions"}""", """{"op":"save"}""",
                action, """{"op":"advance"}""", """{"op":"restore"}""", action, """{"op":"advance"}""");
            Assert.False(replies[0].GetProperty("data").GetProperty("exhaustive").GetBoolean());
            Assert.True(replies[3].GetProperty("ok").GetBoolean());
            Assert.Equal(replies[3].GetRawText(), replies[6].GetRawText());
        }
    }
}
