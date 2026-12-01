using System;
using System.Collections.Generic;
using AiNative.Core;
using AiNative.GridGame.Multiplayer.Protocol.Wire;
using AiNative.Hosting;
using AiNative.Multiplayer.Protocol.Serialization;
using Google.Protobuf;
using Google.Protobuf.Reflection;

namespace AiNative.GridGame.Multiplayer.Protocol
{
    /// <summary>GridGame-specific binary messages. Only the Worker and players interpret these bytes.</summary>
    public static class GridWire
    {
        private static T Read<T>(ByteString bytes, MessageParser<T> parser, MessageDescriptor descriptor) where T : IMessage<T>
        {
            Require(bytes.Length <= MultiplayerCodec.MaximumBytes && WireValidation.TryValidate(bytes.Span, descriptor, 16), descriptor.Name);
            try
            { return parser.ParseFrom(bytes); }
            catch (InvalidProtocolBufferException e) { throw new ProtocolException("InvalidMessage", "Invalid GridGame message.", descriptor.Name, e); }
        }

        internal static void Require(bool condition, string field)
        {
            if (!condition)
            { throw new ProtocolException("InvalidMessage", "Invalid GridGame message.", field); }
        }

        public static Command ReadCommand(ByteString bytes)
        {
            Command command = Read(bytes, Command.Parser, Command.Descriptor);
            Require(command.ActionCase switch
            {
                Command.ActionOneofCase.Move => command.Move.HasUnitId && command.Move.HasDirection,
                Command.ActionOneofCase.Attack => command.Attack.HasUnitId && command.Attack.HasTargetId,
                Command.ActionOneofCase.EndTurn => true,
                _ => false
            }, "command");
            return command;
        }

        public static ByteString EncodeCommand(GridCommand command)
        {
            Command body = command switch
            {
                Move move => new Command { Move = new MoveIntent { UnitId = move.UnitId, Direction = move.Direction.ToString() } },
                Attack attack => new Command { Attack = new AttackIntent { UnitId = attack.UnitId, TargetId = attack.TargetId } },
                EndTurn _ => new Command { EndTurn = new EndTurnIntent() },
                _ => throw new ArgumentException("Unknown GridGame command.", nameof(command))
            };
            return body.ToByteString();
        }

        internal static Point Point(GridPosition point) => new Point { X = point.X, Y = point.Y };

        private static bool ValidPoint(Point? p) => p != null && p.HasX && p.HasY;
        private static bool ValidSide(string value) => value == "A" || value == "B";
        internal static Side SideFrom(string value) => value switch
        {
            "A" => Side.A,
            "B" => Side.B,
            _ => throw new ProtocolException("InvalidMessage", "Invalid GridGame side.")
        };

        public static Board ReadBoard(ByteString bytes)
        {
            Board board = Read(bytes, Board.Parser, Board.Descriptor);
            Require(board.HasWidth && board.HasHeight && board.Obstacles != null, "configuration");
            foreach (Point p in board.Obstacles!.Items)
            { Require(ValidPoint(p), "obstacles"); }
            return board;
        }

        public static ByteString EncodeObservation(GridGameView view)
        {
            var observation = new Observation
            {
                Units = new Pawns(),
                ActiveSide = view.ActiveSide.ToString(),
                ActionPoints = view.ActionPoints,
                TurnIndex = view.TurnIndex
            };
            if (view.Winner.HasValue)
            { observation.Winner = view.Winner.Value.ToString(); }
            else
            { observation.WinnerNull = true; }
            foreach (UnitDefinition unit in view.Units)
            {
                observation.Units.Items.Add(new Pawn
                {
                    Id = unit.Id,
                    Side = unit.Side.ToString(),
                    Position = Point(unit.Position),
                    Health = unit.Health
                });
            }
            return observation.ToByteString();
        }

        public static Observation ReadObservation(ByteString bytes)
        {
            Observation state = Read(bytes, Observation.Parser, Observation.Descriptor);
            Require(state.Units != null && state.HasActiveSide && ValidSide(state.ActiveSide) &&
                state.HasActionPoints && state.HasTurnIndex && state.TurnIndex >= 0 &&
                (state.OutcomeCase == Observation.OutcomeOneofCase.Winner && ValidSide(state.Winner) || state.WinnerNull), "observation");
            foreach (Pawn unit in state.Units!.Items)
            {
                Require(unit.HasId && unit.HasSide && ValidSide(unit.Side) && ValidPoint(unit.Position) && unit.HasHealth, "unit");
            }
            return state;
        }

        public static ByteString EncodeEvents(IReadOnlyList<GameEvent> events)
        {
            var result = new Events { List = new EventList() };
            foreach (GameEvent item in events)
            {
                result.List.Items.Add(item switch
                {
                    UnitMoved moved => new Event { Moved = new Moved { UnitId = moved.UnitId, From = Point(moved.From), To = Point(moved.To) } },
                    UnitDamaged damaged => new Event { Damaged = new Damaged { UnitId = damaged.UnitId, Damage = damaged.Damage, Health = damaged.Health } },
                    TurnChanged changed => new Event { Changed = new Changed { Side = changed.Side.ToString(), TurnIndex = changed.TurnIndex } },
                    GameEnded ended => new Event { Ended = new Ended { Winner = ended.Winner.ToString() } },
                    _ => throw new ArgumentException("Unknown GridGame event.", nameof(events))
                });
            }
            return result.ToByteString();
        }

        public static IReadOnlyList<GameEvent> ReadEvents(ByteString bytes)
        {
            Events events = Read(bytes, Events.Parser, Events.Descriptor);
            Require(events.List != null, "events");
            var result = new List<GameEvent>(events.List!.Items.Count);
            foreach (Event item in events.List.Items)
            {
                GameEvent next = item.KindCase switch
                {
                    Event.KindOneofCase.Moved when item.Moved.HasUnitId && ValidPoint(item.Moved.From) && ValidPoint(item.Moved.To) =>
                        new UnitMoved(item.Moved.UnitId, new GridPosition(item.Moved.From.X, item.Moved.From.Y), new GridPosition(item.Moved.To.X, item.Moved.To.Y)),
                    Event.KindOneofCase.Damaged when item.Damaged.HasUnitId && item.Damaged.HasDamage && item.Damaged.Damage >= 0 &&
                        item.Damaged.HasHealth && item.Damaged.Health >= 0 => new UnitDamaged(item.Damaged.UnitId, item.Damaged.Damage, item.Damaged.Health),
                    Event.KindOneofCase.Changed when item.Changed.HasSide && item.Changed.HasTurnIndex && item.Changed.TurnIndex > 0 =>
                        new TurnChanged(SideFrom(item.Changed.Side), item.Changed.TurnIndex),
                    Event.KindOneofCase.Ended when item.Ended.HasWinner => new GameEnded(SideFrom(item.Ended.Winner)),
                    _ => throw new ProtocolException("InvalidMessage", "Invalid GridGame event.")
                };
                result.Add(next);
            }
            return result.AsReadOnly();
        }
    }
}
