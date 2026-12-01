#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Text.Json;
using AiNative.Core;
using AiNative.GridGame;
using AiNative.GridGame.Hosting;
using AiNative.Hosting;
using AiNative.Multiplayer.Protocol.Messages;
using AiNative.Multiplayer.Protocol.Serialization;
using AiNative.UnityCore.Network;
using Cysharp.Threading.Tasks;

namespace AiNative.Examples.GridGame.Play
{
    /// <summary>主线程上的一个玩家。只发送操作意图，并以 Gateway 的基线和连续 Tick 更新画面。</summary>
    public sealed class GridRemoteSession : IDisposable
    {
        private readonly IMessageClient _client;
        private IMessageConnection? _connection;
        private CancellationTokenSource? _connecting;
        private CancellationTokenSource? _deadline;
        private string? _requestId, _requestType, _resumeToken, _joiningRoom;
        private long? _confirmedTick;
        private long _generation;
        private bool _disposed, _controlAvailable = true;
        private GridRemoteBoard? _board;

        public GridRemoteSession(IMessageClient client) { _client = client ?? throw new ArgumentNullException(nameof(client)); }

        public string? ControlEpoch { get; private set; }
        public string? RoomId { get; private set; }
        public string? Status { get; private set; }
        public string? LastError { get; private set; }
        public string? EndReason { get; private set; }
        public string? PlayerId { get; private set; }
        public long ConnectionGeneration { get; private set; }
        public int? Seat { get; private set; }
        public long? Tick { get; private set; }
        public long Revision { get; private set; }
        public long LastRequestSequence { get; private set; }
        public bool Welcomed { get; private set; }
        public bool HasBaseline { get; private set; }
        public bool Busy => _connecting != null || _requestId != null;
        public bool CanSubmit => Welcomed && HasBaseline && _controlAvailable && _requestId == null &&
            Status == "Running" && View != null && Seat == (View.ActiveSide == Side.A ? 0 : 1);
        public GridGameView? View { get; private set; }

        public event Action? Changed;
        // true rebuilds from a baseline; false presents the events of a single newly completed Tick.
        public event Action<bool, IReadOnlyList<GameEvent>>? Frame;

        public async UniTask ConnectAsync(string host, int port)
        {
            if (_disposed) { throw new ObjectDisposedException(nameof(GridRemoteSession)); }
            var retiring = DisconnectAsync();
            long generation = _generation;
            await retiring;
            if (generation != _generation || _disposed) { return; }
            using var attempt = new CancellationTokenSource();
            _connecting = attempt;
            LastError = null;
            Changed?.Invoke();
            try
            {
                var next = await _client.ConnectAsync(host, port, attempt.Token);
                if (_generation != generation) { await next.CloseAsync(); return; }
                _connection = next;
                next.MessageReceived += bytes => Receive(generation, bytes);
                next.Disconnected += reason =>
                {
                    if (_generation == generation) { Retire(LastError ?? reason.ToString()); }
                };
                await RequestAsync("Hello", w => w.WriteString("resumeToken", _resumeToken));
            }
            catch (OperationCanceledException) when (generation != _generation) { }
            catch
            {
                if (generation == _generation) { await CloseAsync("ConnectFailed"); }
                throw;
            }
            finally
            {
                if (ReferenceEquals(_connecting, attempt)) { _connecting = null; Changed?.Invoke(); }
            }
        }

        public UniTask DisconnectAsync() => CloseAsync(null);

        private UniTask CloseAsync(string? error)
        {
            var previous = _connection;
            Retire(error);
            return previous == null ? UniTask.CompletedTask : previous.CloseAsync();
        }

        private void Retire(string? error)
        {
            ++_generation;
            _connection = null;
            _connecting?.Cancel();
            _connecting = null;
            FinishRequest();
            Welcomed = false;
            HasBaseline = false;
            _controlAvailable = true;
            LastError = error;
            Changed?.Invoke();
        }

        public UniTask CreateRoomAsync()
        {
            RequireLobby();
            return RequestAsync("CreateRoom", writer =>
            {
                writer.WriteString("gameId", "grid-game");
                writer.WriteString("gameVersion", "1");
            });
        }

        public UniTask JoinRoomAsync(string epoch, string roomId)
        {
            RequireLobby();
            if (!Guid.TryParseExact(epoch, "D", out Guid targetEpoch) || !Guid.TryParseExact(roomId, "D", out Guid room) ||
                !string.Equals(targetEpoch.ToString("D"), ControlEpoch, StringComparison.OrdinalIgnoreCase))
            { throw new ArgumentException("Invalid room address for this Gateway."); }
            if (_requestId != null) { throw new InvalidOperationException("Waiting for a Gateway response."); }
            _joiningRoom = room.ToString("D");
            return RequestAsync("JoinRoom", w => WriteMatch(w, epoch, _joiningRoom));
        }

        private void RequireLobby()
        {
            if (!Welcomed || RoomId != null) { throw new InvalidOperationException("A connected lobby session is required."); }
        }

        public UniTask LeaveRoomAsync()
        {
            if (!Welcomed || RoomId == null) { throw new InvalidOperationException("No room is connected."); }
            return RoomRequestAsync("LeaveRoom");
        }

        public UniTask SubmitAsync(GridCommand command)
        {
            if (!CanSubmit) { throw new InvalidOperationException("Waiting for a synchronized turn."); }
            var action = GridGameModule.EncodePlayCommand(command);
            return RequestAsync("SubmitCommand", writer =>
            {
                WriteMatch(writer, ControlEpoch!, RoomId!);
                writer.WriteString("requestSequence", checked(LastRequestSequence + 1).ToString(CultureInfo.InvariantCulture));
                writer.WriteString("expectedTick", Tick!.Value.ToString(CultureInfo.InvariantCulture));
                writer.WriteStartObject("command");
                foreach (JsonProperty field in action.EnumerateObject())
                {
                    if (field.Name != "side") { field.WriteTo(writer); }
                }
                writer.WriteEndObject();
            });
        }

        private UniTask RoomRequestAsync(string type) => RequestAsync(type, w => WriteMatch(w, ControlEpoch!, RoomId!));

        private static void WriteMatch(Utf8JsonWriter writer, string epoch, string room)
        {
            writer.WriteStartObject("match");
            writer.WriteString("controlEpoch", epoch);
            writer.WriteString("roomId", room);
            writer.WriteEndObject();
        }

        private UniTask RequestAsync(string type, Action<Utf8JsonWriter> fields)
        {
            if (_requestId != null) { throw new InvalidOperationException("Waiting for a Gateway response."); }
            string id = Guid.NewGuid().ToString("N");
            JsonElement payload = JsonData.Write(writer =>
            {
                writer.WriteStartObject();
                fields(writer);
                writer.WriteEndObject();
            });
            byte[] bytes = MultiplayerCodec.Encode(type, id, payload, MessageDirection.ClientToServer);
            _requestType = type;
            _requestId = id;
            _deadline = new CancellationTokenSource();
            WatchReplyAsync(_deadline.Token).Forget();
            var sent = SendAsync(bytes);
            Changed?.Invoke();
            return sent;
        }

        private async UniTask WatchReplyAsync(CancellationToken cancellation)
        {
            try { await UniTask.Delay(TimeSpan.FromSeconds(15), ignoreTimeScale: true, cancellationToken: cancellation); }
            catch (OperationCanceledException) { return; }
            await CloseAsync("ResponseTimeout");
        }

        private async UniTask SendAsync(byte[] bytes)
        {
            var connection = _connection!;
            try { await connection.SendAsync(bytes); }
            catch (Exception)
            {
                // An interrupted write has an unknown outcome. Resume from the server's high-water mark.
                if (ReferenceEquals(_connection, connection)) { await CloseAsync("SendFailed"); }
            }
        }

        private void FinishRequest()
        {
            _requestId = _requestType = _joiningRoom = null;
            _confirmedTick = null;
            _deadline?.Cancel();
            _deadline?.Dispose();
            _deadline = null;
        }

        private void Receive(long generation, ReadOnlySpan<byte> bytes)
        {
            if (_generation != generation) { return; }
            if (!MultiplayerCodec.TryDecode(bytes.ToArray(), MessageDirection.ServerToClient, out var message, out _) || message == null)
            { CloseAsync("InvalidMessage").Forget(); return; }
            try { Apply(message); }
            catch (ProtocolException) { CloseAsync("InvalidGridPayload").Forget(); }
        }

        private void Apply(MultiplayerMessage message)
        {
            JsonElement p = message.Payload;
            if (message.Type == "Ping")
            {
                SendAsync(MultiplayerCodec.Encode("Pong", message.RequestId ?? "heartbeat", p,
                    MessageDirection.ClientToServer)).Forget();
                return;
            }
            if (message.RequestId != null && message.RequestId != _requestId) { return; }
            switch (message.Type)
            {
                case "Welcome" when _requestType == "Hello":
                    FinishRequest();
                    Welcomed = true;
                    _resumeToken = p.GetProperty("resumeToken").GetString();
                    PlayerId = p.GetProperty("playerId").GetString();
                    ConnectionGeneration = Count(p, "connectionGeneration");
                    ControlEpoch = p.GetProperty("controlEpoch").GetString();
                    var active = p.GetProperty("activeMatch");
                    if (active.ValueKind != JsonValueKind.Null)
                    {
                        string room = active.GetProperty("roomId").GetString()!;
                        if (RoomId != room) { ClearRoom(); }
                        RoomId = room;
                        RoomRequestAsync("ResumeRoom").Forget();
                    }
                    else { ClearRoom(); }
                    break;
                case "Error":
                    ApplyError(p.GetProperty("code").GetString()!);
                    break;
                case "RoomSnapshot" when Welcomed:
                    ApplySnapshot(message);
                    break;
                case "StateUpdate" when Matches(p) && HasBaseline:
                    ApplyUpdate(p);
                    break;
                case "RoomStatus" when Matches(p) && HasBaseline && Count(p, "revision") >= Revision:
                    Status = p.GetProperty("status").GetString();
                    EndReason = p.GetProperty("endReason").GetString();
                    Revision = Count(p, "revision");
                    break;
                case "CommandResult" when Matches(p) && _requestType == "SubmitCommand":
                    ApplyResult(p);
                    break;
                case "RoomLeft" when Matches(p) && _requestType == "LeaveRoom":
                    FinishRequest();
                    ClearRoom();
                    break;
                case "ServiceStatus" when p.GetProperty("match").ValueKind == JsonValueKind.Null || Matches(p):
                    string code = p.GetProperty("code").GetString()!;
                    if (code == "ControlUnavailable" || code == "ServiceUnavailable") { _controlAvailable = false; }
                    if (code == "ControlAvailable") { _controlAvailable = true; }
                    LastError = code == "ControlAvailable" ? null : code;
                    break;
                default: return;
            }
            Changed?.Invoke();
        }

        private void ClearRoom()
        {
            RoomId = Status = EndReason = null;
            Seat = null;
            Revision = LastRequestSequence = 0;
            Tick = null;
            _board = null;
            View = null;
            HasBaseline = false;
            _controlAvailable = true;
        }

        private bool Matches(JsonElement payload)
        {
            JsonElement match = payload.GetProperty("match");
            return match.ValueKind == JsonValueKind.Object && match.GetProperty("roomId").GetString() == RoomId &&
                match.GetProperty("controlEpoch").GetString() == ControlEpoch;
        }

        private void ApplySnapshot(MultiplayerMessage message)
        {
            JsonElement p = message.Payload;
            if (message.RequestId == null)
            {
                // Worker may push the first board to the waiting creator. A resync still requires its own reply.
                if (!HasBaseline || !Matches(p)) { return; }
            }
            else if (_requestType != "CreateRoom" && _requestType != "JoinRoom" && _requestType != "ResumeRoom" && _requestType != "GetRoom")
            { return; }

            var match = p.GetProperty("match");
            if (match.GetProperty("controlEpoch").GetString() != ControlEpoch || (RoomId != null && !Matches(p))) { return; }
            if (_joiningRoom != null && match.GetProperty("roomId").GetString() != _joiningRoom) { return; }
            long revision = Count(p, "revision");
            if (revision < Revision) { return; }
            var board = new GridRemoteBoard(p.GetProperty("configuration"));
            long? tick = NullableCount(p, "tick");
            if (Tick.HasValue && (!tick.HasValue || tick < Tick)) { return; }
            if (message.RequestId == null && revision == Revision && tick == Tick) { return; }
            var observation = p.GetProperty("observation");
            if (tick.HasValue != (observation.ValueKind != JsonValueKind.Null))
            { throw new ProtocolException("InvalidProtocol", "Snapshot tick and observation must arrive together."); }
            var view = tick.HasValue ? board.Read(observation, View) : null;

            if (message.RequestId != null) { FinishRequest(); }
            _board = board;
            View = view;
            Tick = tick;
            Revision = revision;
            RoomId = match.GetProperty("roomId").GetString();
            Seat = p.GetProperty("seat").GetInt32();
            Status = p.GetProperty("status").GetString();
            EndReason = p.GetProperty("endReason").GetString();
            LastRequestSequence = Count(p, "lastRequestSequence");
            var last = p.GetProperty("lastCommandResult");
            LastError = last.ValueKind == JsonValueKind.Object ? ResultError(last) : null;
            HasBaseline = true;
            Frame?.Invoke(true, Array.Empty<GameEvent>());
        }

        private void ApplyUpdate(JsonElement payload)
        {
            long next = Count(payload, "tick");
            if (Tick.HasValue && next <= Tick.Value) { return; }
            if (!Tick.HasValue || next - Tick.Value != 1 || Count(payload, "revision") <= Revision)
            { Resync(); return; }
            GridGameView view = _board!.Read(payload.GetProperty("observation"), View);
            var events = new List<GameEvent>();
            foreach (JsonElement item in payload.GetProperty("events").EnumerateArray())
            { events.Add(GridGameModule.DecodePlayEvent(item)); }
            View = view;
            Tick = next;
            Revision = Count(payload, "revision");
            Status = payload.GetProperty("status").GetString();
            EndReason = payload.GetProperty("endReason").GetString();
            if (_confirmedTick == next) { FinishRequest(); }
            Frame?.Invoke(false, events.AsReadOnly());
        }

        private void ApplyResult(JsonElement payload)
        {
            long sequence = Count(payload, "requestSequence");
            LastError = ResultError(payload);
            if (sequence != LastRequestSequence + 1)
            { FinishRequest(); Resync(); return; }
            if (payload.GetProperty("consumed").GetBoolean()) { LastRequestSequence = sequence; }
            if (payload.GetProperty("inputSequence").ValueKind != JsonValueKind.Null && HasBaseline)
            {
                _confirmedTick = NullableCount(payload, "tick");
                if (_confirmedTick.HasValue && _confirmedTick > Tick) { return; }
            }
            FinishRequest();
            if (!HasBaseline || LastError == "StaleTick" || LastError == "SequenceGap" || LastError == "SequenceTooOld")
            { Resync(); }
        }

        private static string? ResultError(JsonElement payload) => payload.GetProperty("accepted").GetBoolean()
            ? null : payload.GetProperty("ruleError").GetString() ?? payload.GetProperty("code").GetString();

        private void Resync()
        {
            HasBaseline = false;
            // If a command is awaiting confirmation the Gateway is busy. Its result releases the query.
            if (_confirmedTick.HasValue) { FinishRequest(); }
            if (_requestId == null) { RoomRequestAsync("GetRoom").Forget(); }
        }

        private void ApplyError(string code)
        {
            string? request = _requestType;
            FinishRequest();
            LastError = code;
            if (code == "SessionExpired" || code == "InvalidResumeToken")
            {
                _resumeToken = ControlEpoch = null;
                PlayerId = null;
                ConnectionGeneration = 0;
                ClearRoom();
            }
            if (code == "RoomLost" || code == "NotRoomMember" || code == "RoomNotFound")
            { ClearRoom(); }
            if (request == "Hello" || request == "GetRoom" || request == "ResumeRoom" || code == "OutcomeUnknown" || code == "StaleConnection")
            { CloseAsync(code).Forget(); }
            else if (request == "SubmitCommand" && !HasBaseline && RoomId != null)
            { Resync(); }
        }

        private static long Count(JsonElement p, string name) => ProtocolJson.Int64(p.GetProperty(name), name);
        private static long? NullableCount(JsonElement p, string name) => p.GetProperty(name).ValueKind == JsonValueKind.Null
            ? (long?)null : Count(p, name);

        public void Dispose()
        {
            if (_disposed) { return; }
            _disposed = true;
            Changed = null;
            Frame = null;
            _resumeToken = null;
            DisconnectAsync().Forget();
        }
    }
}
