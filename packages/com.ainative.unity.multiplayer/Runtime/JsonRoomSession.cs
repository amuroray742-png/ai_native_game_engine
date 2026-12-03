#nullable enable
using System;
using System.Text.Json;
using AiNative.Hosting;
using AiNative.Multiplayer.Protocol.Wire;
using AiNative.UnityCore.Network;
using Cysharp.Threading.Tasks;
using Google.Protobuf;

namespace AiNative.Unity.Multiplayer
{
    public sealed class JsonRoomSession : RoomClientSession
    {
        public JsonRoomSession(IMessageClient client, string gameId, string version) : base(client, gameId, version) { }
        protected override string PayloadError => "InvalidRoomPayload";
        protected override bool UsesContinuousSnapshots => true;
        public int HostSeat { get; private set; } = -1;
        public int MinPlayers { get; private set; }
        public int MaxPlayers { get; private set; }
        public int OnlineCount { get; private set; }
        public bool HostStarts { get; private set; }
        public JsonElement Observation { get; private set; }
        public JsonElement Events { get; private set; }
        public bool CanAct => CanSendCommand;
        public bool CanStart => CanSendRoomRequest && Status == "WaitingForPlayers" && HostStarts &&
            Seat == HostSeat && OnlineCount >= MinPlayers;

        public event Action<long, long, JsonElement>? FrameReceived;
        public event Action<long, JsonElement>? InputSent;
        public event Action<long, bool, long?>? InputResult;
        public event Action? Cleared;

        public UniTask SubmitAsync(JsonElement input)
        {
            var command = JsonData.Bytes(writer =>
            {
                writer.WriteStartObject();
                writer.WriteString("op", "input");
                writer.WritePropertyName("command");
                input.WriteTo(writer);
                writer.WriteEndObject();
            });
            long sequence = checked(LastRequestSequence + 1);
            var sent = SendCommandAsync(ByteString.CopyFrom(command));
            if (Welcomed && HasBaseline) { InputSent?.Invoke(sequence, input); }
            return sent;
        }

        public UniTask StartRoomAsync()
        {
            if (!CanStart) { throw new InvalidOperationException("Only a ready room's host can start the game."); }
            return SendCommandAsync(ByteString.CopyFromUtf8("{\"op\":\"start\"}"), waitingForStart: true);
        }

        protected override void ReadSnapshot(RoomSnapshot snapshot)
        {
            try
            {
                var configuration = JsonData.Parse(snapshot.Configuration.ToByteArray());
                HostSeat = configuration.GetProperty("hostSeat").GetInt32();
                MinPlayers = configuration.GetProperty("minPlayers").GetInt32();
                MaxPlayers = configuration.GetProperty("maxPlayers").GetInt32();
                HostStarts = configuration.GetProperty("startMode").GetString() == "host";
                Events = configuration.GetProperty("events");
                OnlineCount = 0;
                foreach (var player in snapshot.Players.Items) { if (player.Online) { OnlineCount++; } }
                Observation = snapshot.ObservationNull ? default : JsonData.Parse(snapshot.Observation.ToByteArray());
            }
            catch (Exception error) when (error is JsonException || error is InvalidOperationException ||
                error is System.Collections.Generic.KeyNotFoundException || error is FormatException)
            { throw new ProtocolException("InvalidRoomPayload", "Invalid room snapshot."); }
        }

        protected override void AfterSnapshot()
        {
            if (Tick.HasValue) { FrameReceived?.Invoke(Tick.Value, LastRequestSequence, Observation); }
        }

        protected override void OnCommandResult(CommandResult result) =>
            InputResult?.Invoke(result.RequestSequence, result.Accepted, result.TickNull ? (long?)null : result.Tick);

        protected override void OnDisconnected() => Cleared?.Invoke();
        protected override void ResetView()
        {
            HostSeat = -1;
            MinPlayers = MaxPlayers = OnlineCount = 0;
            HostStarts = false;
            Observation = Events = default;
            Cleared?.Invoke();
        }

        protected override void ReadUpdate(StateUpdate update) =>
            throw new ProtocolException("InvalidRoomPayload", "JSON rooms send full snapshots.");
    }
}
