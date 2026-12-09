using System;
using AiNative.Multiplayer.Protocol.Messages;
using AiNative.Multiplayer.Protocol.Wire;
using Google.Protobuf;
using Body = AiNative.Multiplayer.Protocol.Wire.ClientEnvelope.BodyOneofCase;

namespace AiNative.Multiplayer.Protocol.Serialization
{
    /// <summary>公开 v2 正文的编解码与结构校验。游戏字段由对应的游戏适配读取。</summary>
    public static class MultiplayerCodec
    {
        public const int Version = 2;
        public const int MaximumBytes = 64 * 1024;
        public const int MaximumPipelinedCommands = 16;
        public const int MaximumDepth = 16;
        public const string UplinkProbeRequestId = "uplink-probe-v1";

        public static bool TryDecode(ReadOnlyMemory<byte> bytes, MessageDirection direction,
            out ClientEnvelope? message, out MessageError error) =>
            TryDecodeSpan(bytes.Span, direction, out message, out error);

        // Unity's pooled receive span is valid only during the callback. Generated messages own their data.
        public static bool TryDecodeSpan(ReadOnlySpan<byte> bytes, MessageDirection direction,
            out ClientEnvelope? message, out MessageError error)
        {
            message = null;
            error = MessageError.InvalidMessage;
            if (bytes.IsEmpty || bytes.Length > MaximumBytes ||
                !WireValidation.TryValidate(bytes, ClientEnvelope.Descriptor, MaximumDepth))
            { return false; }
            ClientEnvelope decoded;
            try
            { decoded = ClientEnvelope.Parser.ParseFrom(bytes); }
            catch (InvalidProtocolBufferException) { return false; }
            if (!decoded.HasProtocolVersion)
            { return false; }
            if (decoded.ProtocolVersion != Version)
            {
                error = MessageError.UnsupportedProtocolVersion;
                return false;
            }
            if (!ValidMessage(decoded, direction))
            { return false; }
            message = decoded;
            error = MessageError.None;
            return true;
        }

        public static byte[] Encode(ClientEnvelope message, MessageDirection direction)
        {
            if (message == null || !message.HasProtocolVersion || message.ProtocolVersion != Version ||
                !ValidMessage(message, direction) || message.CalculateSize() > MaximumBytes)
            { throw new ArgumentException("联机消息不符合公开 v2 契约。", nameof(message)); }
            byte[] bytes = message.ToByteArray();
            // Proto parsers outside this codec can retain unknown fields on otherwise valid typed objects.
            if (!WireValidation.TryValidate(bytes, ClientEnvelope.Descriptor, MaximumDepth))
            { throw new ArgumentException("联机消息含未定义的字段。", nameof(message)); }
            return bytes;
        }

        private static bool ValidMessage(ClientEnvelope value, MessageDirection direction)
        {
            if (!ValidRequest(value, direction))
            { return false; }
            switch (value.BodyCase)
            {
                case Body.Hello:
                    return value.Hello.ResumeTokenNull || Text(value.Hello.ResumeToken, 512);
                case Body.Welcome:
                    Welcome welcome = value.Welcome;
                    return Uuid(welcome.ControlEpoch) && Uuid(welcome.PlayerId) && Text(welcome.ResumeToken, 512) &&
                        welcome.HasConnectionGeneration && welcome.ConnectionGeneration >= 0 &&
                        (welcome.ActiveMatchNull || Match(welcome.ActiveMatch));
                case Body.CreateRoom:
                    return Text(value.CreateRoom.GameId) && Text(value.CreateRoom.GameVersion);
                case Body.JoinRoom:
                    return Match(value.JoinRoom.Match);
                case Body.ResumeRoom:
                    return Match(value.ResumeRoom.Match);
                case Body.GetRoom:
                    return Match(value.GetRoom.Match);
                case Body.LeaveRoom:
                    return Match(value.LeaveRoom.Match);
                case Body.RoomLeft:
                    return Match(value.RoomLeft.Match);
                case Body.SubmitCommand:
                    SubmitCommand submit = value.SubmitCommand;
                    return Match(submit.Match) && submit.HasRequestSequence && submit.RequestSequence >= 0 &&
                        submit.HasExpectedTick && submit.ExpectedTick >= 0 && submit.HasCommand && (!submit.ScheduledInput || submit.Pipelined);
                case Body.CommandResult:
                    return ValidResult(value.CommandResult);
                case Body.RoomSnapshot:
                    return Snapshot(value.RoomSnapshot);
                case Body.StateUpdate:
                    return Update(value.StateUpdate);
                case Body.RoomStatus:
                    RoomStatus status = value.RoomStatus;
                    return Match(status.Match) && status.HasRevision && status.Revision >= 0 && Status(status.Status) &&
                        Players(status.Players) && (status.EndReasonNull || Reason(status.EndReason));
                case Body.ServiceStatus:
                    return Text(value.ServiceStatus.Code) && (value.ServiceStatus.MatchNull || Match(value.ServiceStatus.Match));
                case Body.Error:
                    return Text(value.Error.Code) && (value.Error.MatchNull || Match(value.Error.Match)) &&
                        (!value.Error.HasMessage || Text(value.Error.Message, 1024));
                case Body.Ping:
                    return value.Ping.HasNonce && value.Ping.Nonce >= 0 && !value.Ping.HasGatewayReceivedUnixMs;
                case Body.Pong:
                    return value.Pong.HasNonce && value.Pong.Nonce >= 0 &&
                        (!value.Pong.HasGatewayReceivedUnixMs || (direction == MessageDirection.ServerToClient &&
                        value.RequestId == UplinkProbeRequestId && value.Pong.GatewayReceivedUnixMs >= 0));
                default:
                    return false;
            }
        }

        private static bool ValidRequest(ClientEnvelope value, MessageDirection direction)
        {
            Body body = value.BodyCase;
            bool both = body is Body.Ping or Body.Pong;
            bool request = body is Body.Hello or Body.CreateRoom or Body.JoinRoom or Body.ResumeRoom or
                Body.GetRoom or Body.LeaveRoom or Body.SubmitCommand;
            if (body == Body.None || !(direction switch
            {
                MessageDirection.ClientToServer => request || both,
                MessageDirection.ServerToClient => !request,
                _ => false
            }))
            { return false; }
            if (body is Body.StateUpdate or Body.RoomStatus or Body.ServiceStatus)
            { return !value.HasRequestId; }
            if (!value.HasRequestId)
            { return direction == MessageDirection.ServerToClient && (both || body is Body.RoomSnapshot or Body.Error); }
            if (!Text(value.RequestId, 64))
            { return false; }
            foreach (char ch in value.RequestId)
            {
                if (!(ch is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '-'))
                { return false; }
            }
            return true;
        }

        private static bool ValidResult(CommandResult item) =>
            Match(item.Match) && item.HasRequestSequence && item.RequestSequence >= 0 && item.HasConsumed &&
            Text(item.Code) && (item.InputSequenceNull ||
                (item.InputSequenceValueCase == CommandResult.InputSequenceValueOneofCase.InputSequence && item.InputSequence >= 0)) &&
            (item.TickNull || (item.TickValueCase == CommandResult.TickValueOneofCase.Tick && item.Tick >= 0)) &&
            item.HasAccepted && item.HasRevision && item.Revision >= 0 && (item.RuleErrorNull || Text(item.RuleError));

        private static bool Snapshot(RoomSnapshot item) =>
            Match(item.Match) && item.HasRevision && item.Revision >= 0 && Status(item.Status) &&
            item.HasSeat && Seat(item.Seat) && Players(item.Players) && item.HasConfiguration &&
            (item.TickNull || (item.TickValueCase == RoomSnapshot.TickValueOneofCase.Tick && item.Tick >= 0)) &&
            (item.ObservationNull || item.ObservationValueCase == RoomSnapshot.ObservationValueOneofCase.Observation) &&
            item.HasLastRequestSequence && item.LastRequestSequence >= 0 &&
            (item.LastCommandResultNull || (item.LastCommandResult != null && ValidResult(item.LastCommandResult))) &&
            (item.EndReasonNull || Reason(item.EndReason));

        private static bool Update(StateUpdate item) =>
            Match(item.Match) && item.HasRevision && item.Revision >= 0 && Status(item.Status) &&
            item.HasTick && item.Tick >= 0 && item.HasInputSequence && item.InputSequence >= 0 &&
            item.HasActorSeat && Seat(item.ActorSeat) && item.HasRequestSequence && item.RequestSequence >= 0 &&
            item.HasAccepted && (item.RuleErrorNull || Text(item.RuleError)) &&
            item.HasEvents && item.HasObservation && (item.EndReasonNull || Reason(item.EndReason));

        private static bool Players(RoomPlayers? list)
        {
            if (list == null || list.Items.Count > 8)
            { return false; }
            int last = -1;
            var seen = new System.Collections.Generic.HashSet<ByteString>();
            foreach (RoomPlayer player in list.Items)
            {
                if (!Uuid(player.PlayerId) || !player.HasSeat || !Seat(player.Seat) || !player.HasOnline ||
                    player.Seat <= last || !seen.Add(player.PlayerId))
                { return false; }
                last = player.Seat;
            }
            return true;
        }

        private static bool Match(MatchRef? match) => match != null && Uuid(match.ControlEpoch) && Uuid(match.RoomId);
        private static bool Uuid(ByteString value) => value.Length == 16;
        private static bool Text(string value, int limit = 128) => value.Length > 0 && value.Length <= limit;
        private static bool Seat(int value) => value is >= 0 and < 8;
        private static bool Status(string value) => value is "WaitingForPlayers" or "WaitingForReconnect" or
            "Running" or "Finished" or "Closed" or "Faulted";
        private static bool Reason(string value) => value is "GameWon" or "GameDraw" or "PlayerLeft" or "ReconnectTimeout" or
            "WaitingTimeout" or "IdleTimeout" or "ServerStopping" or "RoomLost" or "ControlUnavailable" or
            "SimulationFaulted" or "ResultEncodingFailed" or "RoomOverloaded";
    }
}
