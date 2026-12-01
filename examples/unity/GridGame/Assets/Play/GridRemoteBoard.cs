#nullable enable
using System;
using System.Collections.Generic;
using System.Text.Json;
using AiNative.GridGame;
using AiNative.Hosting;

namespace AiNative.Examples.GridGame.Play
{
    // The public snapshot only supplies board geometry. Units and turn data come from each observation.
    internal sealed class GridRemoteBoard
    {
        private readonly int _width;
        private readonly int _height;
        private readonly GridPosition[] _obstacles;

        internal GridRemoteBoard(JsonElement geometry)
        {
            ProtocolJson.Object(geometry, "configuration", "width", "height", "obstacles");
            _width = Integer(geometry, "width");
            _height = Integer(geometry, "height");
            Require(_width > 0 && _height > 0 && (long)_width * _height <= 4096, "configuration");
            var obstacles = new List<GridPosition>();
            foreach (JsonElement wall in ProtocolJson.Array(geometry.GetProperty("obstacles"), "obstacles"))
            {
                ProtocolJson.Object(wall, "obstacle", "x", "y");
                obstacles.Add(Position(wall));
            }
            _obstacles = obstacles.ToArray();
        }

        internal GridGameView Read(JsonElement observation, GridGameView? previous)
        {
            ProtocolJson.Object(observation, "observation", "units", "activeSide", "actionPoints", "turnIndex", "winner");
            var units = new List<UnitDefinition>();
            var ids = new HashSet<int>();
            foreach (JsonElement unit in ProtocolJson.Array(observation.GetProperty("units"), "units"))
            {
                ProtocolJson.Object(unit, "unit", "id", "side", "health", "x", "y");
                int id = Integer(unit, "id");
                int health = Integer(unit, "health");
                Require(id > 0 && ids.Add(id) && health >= 0, "unit");
                units.Add(new UnitDefinition(id, ReadSide(unit, "side"), Position(unit), health));
            }
            Require(units.Count == 2 && units[0].Side != units[1].Side, "units");
            if (previous != null)
            {
                // Both scene pieces keep their IDs and sides for the lifetime of this room.
                foreach (UnitDefinition piece in previous.Units)
                {
                    Require(units.Exists(unit => unit.Id == piece.Id && unit.Side == piece.Side), "units");
                }
            }
            Side? winner = observation.GetProperty("winner").ValueKind == JsonValueKind.Null ? (Side?)null : ReadSide(observation, "winner");
            return new GridGameView(_width, _height, _obstacles, units.ToArray(), ReadSide(observation, "activeSide"),
                Integer(observation, "actionPoints"), ProtocolJson.Int64(observation.GetProperty("turnIndex"), "turnIndex"), winner);
        }

        private GridPosition Position(JsonElement value)
        {
            int x = Integer(value, "x");
            int y = Integer(value, "y");
            Require(x >= 0 && x < _width && y >= 0 && y < _height, "position");
            return new GridPosition(x, y);
        }

        private static int Integer(JsonElement parent, string name) => ProtocolJson.Int32(parent.GetProperty(name), name);
        private static Side ReadSide(JsonElement value, string name) => ProtocolJson.String(value.GetProperty(name), name) switch
        {
            "A" => Side.A,
            "B" => Side.B,
            _ => throw new ProtocolException("InvalidProtocol", "Unknown GridGame side.", name)
        };

        private static void Require(bool condition, string field)
        {
            if (!condition) { throw new ProtocolException("InvalidProtocol", "Invalid GridGame board.", field); }
        }
    }
}
