using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;
using AiNative.Core;
using AiNative.GridGame.Hosting;
using AiNative.GridGame.Multiplayer.Protocol.Wire;
using AiNative.Hosting;
using Google.Protobuf;

namespace AiNative.GridGame.Multiplayer.Protocol
{
    /// <summary>Conversions for local CLI JSON, replay comparisons and the room's canonical command digest.</summary>
    public static class GridWireJson
    {
        public static ByteString EncodeCommand(JsonElement value)
        {
            ProtocolJson.ValidateDocument(value, "command");
            GridWire.Require(value.ValueKind == JsonValueKind.Object && value.TryGetProperty("type", out _), "command");
            var command = new Command();
            switch (Text(value, "type"))
            {
                case "Move":
                    ProtocolJson.Object(value, "command", "type", "unitId", "direction");
                    command.Move = new MoveIntent { UnitId = Integer(value, "unitId"), Direction = Text(value, "direction") };
                    break;
                case "Attack":
                    ProtocolJson.Object(value, "command", "type", "unitId", "targetId");
                    command.Attack = new AttackIntent { UnitId = Integer(value, "unitId"), TargetId = Integer(value, "targetId") };
                    break;
                case "EndTurn":
                    ProtocolJson.Object(value, "command", "type");
                    command.EndTurn = new EndTurnIntent();
                    break;
                default:
                    throw new ProtocolException("InvalidMessage", "Unknown GridGame command.");
            }
            return command.ToByteString();
        }

        public static JsonElement DecodeCommand(ByteString bytes) => CommandJson(GridWire.ReadCommand(bytes));

        public static JsonElement CommandJson(Command command) => JsonData.Write(w =>
        {
            w.WriteStartObject();
            w.WriteString("type", command.ActionCase.ToString());
            switch (command.ActionCase)
            {
                case Command.ActionOneofCase.Move:
                    w.WriteNumber("unitId", command.Move.UnitId);
                    w.WriteString("direction", command.Move.Direction);
                    break;
                case Command.ActionOneofCase.Attack:
                    w.WriteNumber("unitId", command.Attack.UnitId);
                    w.WriteNumber("targetId", command.Attack.TargetId);
                    break;
                case Command.ActionOneofCase.EndTurn:
                    break;
                default:
                    throw new ProtocolException("InvalidMessage", "Missing command.");
            }
            w.WriteEndObject();
        });

        public static ByteString EncodeConfiguration(JsonElement value)
        {
            ProtocolJson.Object(value, "configuration", "width", "height", "obstacles");
            var board = new Board { Width = Integer(value, "width"), Height = Integer(value, "height"), Obstacles = new Points() };
            foreach (JsonElement wall in ProtocolJson.Array(value.GetProperty("obstacles"), "obstacles"))
            {
                ProtocolJson.Object(wall, "obstacle", "x", "y");
                board.Obstacles.Items.Add(new Point { X = Integer(wall, "x"), Y = Integer(wall, "y") });
            }
            return board.ToByteString();
        }

        public static JsonElement DecodeConfiguration(ByteString bytes)
        {
            Board board = GridWire.ReadBoard(bytes);
            return JsonData.Write(w =>
            {
                w.WriteStartObject();
                w.WriteNumber("width", board.Width);
                w.WriteNumber("height", board.Height);
                w.WriteStartArray("obstacles");
                foreach (Point point in board.Obstacles.Items)
                {
                    w.WriteStartObject();
                    WritePosition(w, point);
                    w.WriteEndObject();
                }
                w.WriteEndArray();
                w.WriteEndObject();
            });
        }

        public static JsonElement DecodeObservation(ByteString bytes)
        {
            Observation state = GridWire.ReadObservation(bytes);
            return JsonData.Write(w =>
            {
                w.WriteStartObject();
                w.WriteStartArray("units");
                foreach (Pawn unit in state.Units.Items)
                {
                    w.WriteStartObject();
                    w.WriteNumber("id", unit.Id);
                    w.WriteString("side", unit.Side);
                    WritePosition(w, unit.Position);
                    w.WriteNumber("health", unit.Health);
                    w.WriteEndObject();
                }
                w.WriteEndArray();
                w.WriteString("activeSide", state.ActiveSide);
                w.WriteNumber("actionPoints", state.ActionPoints);
                w.WriteString("turnIndex", state.TurnIndex.ToString(CultureInfo.InvariantCulture));
                w.WriteString("winner", state.WinnerNull ? null : state.Winner);
                w.WriteEndObject();
            });
        }

        public static JsonElement DecodeEvents(ByteString bytes)
        {
            IReadOnlyList<GameEvent> events = GridWire.ReadEvents(bytes);
            return JsonData.Write(w =>
            {
                w.WriteStartArray();
                foreach (GameEvent item in events)
                { GridGameModule.EncodePlayEvent(item).WriteTo(w); }
                w.WriteEndArray();
            });
        }

        private static int Integer(JsonElement value, string name) => ProtocolJson.Int32(value.GetProperty(name), name);
        private static string Text(JsonElement value, string name) => ProtocolJson.String(value.GetProperty(name), name);
        private static void WritePosition(Utf8JsonWriter writer, Point position)
        {
            writer.WriteNumber("x", position.X);
            writer.WriteNumber("y", position.Y);
        }
    }
}
