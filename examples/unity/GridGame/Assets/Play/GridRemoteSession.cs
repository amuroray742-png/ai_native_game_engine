#nullable enable
using System;
using System.Collections.Generic;
using Google.Protobuf;
using System.Threading;
using AiNative.Multiplayer.Protocol.Wire;
using Body = AiNative.Multiplayer.Protocol.Wire.ClientEnvelope.BodyOneofCase;
using AiNative.Core;
using AiNative.GridGame;
using AiNative.GridGame.Multiplayer.Protocol;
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
        private string? _requestId, _resumeToken, _joiningRoom;
        private Body _requestType;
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
                var hello = new Hello();
                if (_resumeToken == null) { hello.ResumeTokenNull = true; }
                else { hello.ResumeToken = _resumeToken; }
                await RequestAsync(new ClientEnvelope { Hello = hello });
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
            return RequestAsync(new ClientEnvelope { CreateRoom = new CreateRoom { GameId = "grid-game", GameVersion = "1" } });
        }

        public UniTask JoinRoomAsync(string epoch, string roomId)
        {
            RequireLobby();
            if (!Guid.TryParseExact(epoch, "D", out Guid targetEpoch) || !Guid.TryParseExact(roomId, "D", out Guid room) ||
                !string.Equals(targetEpoch.ToString("D"), ControlEpoch, StringComparison.OrdinalIgnoreCase))
            { throw new ArgumentException("Invalid room address for this Gateway."); }
            if (_requestId != null) { throw new InvalidOperationException("Waiting for a Gateway response."); }
            _joiningRoom = room.ToString("D");
            return RequestAsync(new ClientEnvelope { JoinRoom = new MatchRequest { Match = Match(targetEpoch, room) } });
        }

        private void RequireLobby()
        {
            if (!Welcomed || RoomId != null) { throw new InvalidOperationException("A connected lobby session is required."); }
        }

        public UniTask LeaveRoomAsync()
        {
            if (!Welcomed || RoomId == null) { throw new InvalidOperationException("No room is connected."); }
            return RoomRequestAsync(Body.LeaveRoom);
        }

        public UniTask SubmitAsync(GridCommand command)
        {
            if (!CanSubmit) { throw new InvalidOperationException("Waiting for a synchronized turn."); }
            return RequestAsync(new ClientEnvelope { SubmitCommand = new SubmitCommand {
                Match = CurrentMatch(), RequestSequence = checked(LastRequestSequence + 1),
                ExpectedTick = Tick!.Value, Command = GridWire.EncodeCommand(command)
            } });
        }

        private static MatchRef Match(Guid epoch, Guid room) => new MatchRef {
            ControlEpoch = WireUuid.Encode(epoch), RoomId = WireUuid.Encode(room)
        };
        private MatchRef CurrentMatch() => Match(Guid.Parse(ControlEpoch!), Guid.Parse(RoomId!));

        private UniTask RoomRequestAsync(Body type)
        {
            var request = new MatchRequest { Match = CurrentMatch() };
            return RequestAsync(type switch
            {
                Body.LeaveRoom => new ClientEnvelope { LeaveRoom = request },
                Body.ResumeRoom => new ClientEnvelope { ResumeRoom = request },
                Body.GetRoom => new ClientEnvelope { GetRoom = request },
                _ => throw new ArgumentOutOfRangeException(nameof(type))
            });
        }

        private UniTask RequestAsync(ClientEnvelope message)
        {
            if (_requestId != null) { throw new InvalidOperationException("Waiting for a Gateway response."); }
            string id = Guid.NewGuid().ToString("N");
            message.ProtocolVersion = MultiplayerCodec.Version;
            message.RequestId = id;
            byte[] bytes = MultiplayerCodec.Encode(message, MessageDirection.ClientToServer);
            _requestType = message.BodyCase;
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
            _requestId = _joiningRoom = null;
            _requestType = Body.None;
            _confirmedTick = null;
            _deadline?.Cancel();
            _deadline?.Dispose();
            _deadline = null;
        }

        private void Receive(long generation, ReadOnlySpan<byte> bytes)
        {
            if (_generation != generation) { return; }
            if (!MultiplayerCodec.TryDecodeSpan(bytes, MessageDirection.ServerToClient, out var message, out _) || message == null)
            { CloseAsync("InvalidMessage").Forget(); return; }
            try { Apply(message); }
            catch (ProtocolException) { CloseAsync("InvalidGridPayload").Forget(); }
        }

        private void Apply(ClientEnvelope message)
        {
            if (message.BodyCase == Body.Ping)
            {
                var pong = new ClientEnvelope { ProtocolVersion = MultiplayerCodec.Version,
                    RequestId = message.HasRequestId ? message.RequestId : "heartbeat", Pong = new Heartbeat { Nonce = message.Ping.Nonce } };
                SendAsync(MultiplayerCodec.Encode(pong, MessageDirection.ClientToServer)).Forget();
                return;
            }
            if (message.HasRequestId && message.RequestId != _requestId) { return; }
            switch (message.BodyCase)
            {
                case Body.Welcome when _requestType == Body.Hello:
                    var welcome = message.Welcome;
                    FinishRequest();
                    Welcomed = true;
                    _resumeToken = welcome.ResumeToken;
                    PlayerId = Id(welcome.PlayerId);
                    ConnectionGeneration = welcome.ConnectionGeneration;
                    ControlEpoch = Id(welcome.ControlEpoch);
                    if (welcome.ActiveMatch != null)
                    {
                        string room = Id(welcome.ActiveMatch.RoomId);
                        if (RoomId != room) { ClearRoom(); }
                        RoomId = room;
                        RoomRequestAsync(Body.ResumeRoom).Forget();
                    }
                    else { ClearRoom(); }
                    break;
                case Body.Error:
                    ApplyError(message.Error.Code);
                    break;
                case Body.RoomSnapshot when Welcomed:
                    ApplySnapshot(message.RoomSnapshot, message.HasRequestId);
                    break;
                case Body.StateUpdate when Matches(message.StateUpdate.Match) && HasBaseline:
                    ApplyUpdate(message.StateUpdate);
                    break;
                case Body.RoomStatus when Matches(message.RoomStatus.Match) && HasBaseline && message.RoomStatus.Revision >= Revision:
                    var status = message.RoomStatus;
                    Status = status.Status;
                    EndReason = status.EndReasonNull ? null : status.EndReason;
                    Revision = status.Revision;
                    break;
                case Body.CommandResult when Matches(message.CommandResult.Match) && _requestType == Body.SubmitCommand:
                    ApplyResult(message.CommandResult);
                    break;
                case Body.RoomLeft when Matches(message.RoomLeft.Match) && _requestType == Body.LeaveRoom:
                    FinishRequest();
                    ClearRoom();
                    break;
                case Body.ServiceStatus when message.ServiceStatus.MatchNull || Matches(message.ServiceStatus.Match):
                    string code = message.ServiceStatus.Code;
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

        private static string Id(ByteString value) => WireUuid.TryDecode(value, out Guid id)
            ? id.ToString("D") : throw new ProtocolException("InvalidMessage", "Invalid UUID.");

        private bool Matches(MatchRef match) => Id(match.RoomId) == RoomId && Id(match.ControlEpoch) == ControlEpoch;

        private void ApplySnapshot(RoomSnapshot snapshot, bool hasRequestId)
        {
            if (!hasRequestId)
            {
                // The server can push the first running board to the waiting creator.
                if (!HasBaseline || !Matches(snapshot.Match)) { return; }
            }
            else if (_requestType != Body.CreateRoom && _requestType != Body.JoinRoom && _requestType != Body.ResumeRoom && _requestType != Body.GetRoom)
            { return; }
            if (Id(snapshot.Match.ControlEpoch) != ControlEpoch || (RoomId != null && !Matches(snapshot.Match))) { return; }
            string room = Id(snapshot.Match.RoomId);
            if (_joiningRoom != null && room != _joiningRoom || snapshot.Revision < Revision) { return; }
            long? tick = snapshot.TickNull ? (long?)null : snapshot.Tick;
            if (Tick.HasValue && (!tick.HasValue || tick < Tick)) { return; }
            if (!hasRequestId && snapshot.Revision == Revision && tick == Tick) { return; }
            if (tick.HasValue == snapshot.ObservationNull)
            { throw new ProtocolException("InvalidProtocol", "Snapshot tick and observation must arrive together."); }
            var board = new GridRemoteBoard(GridWire.ReadBoard(snapshot.Configuration));
            var view = tick.HasValue ? board.Read(GridWire.ReadObservation(snapshot.Observation), View) : null;

            if (hasRequestId) { FinishRequest(); }
            _board = board;
            View = view;
            Tick = tick;
            Revision = snapshot.Revision;
            RoomId = room;
            Seat = snapshot.Seat;
            Status = snapshot.Status;
            EndReason = snapshot.EndReasonNull ? null : snapshot.EndReason;
            LastRequestSequence = snapshot.LastRequestSequence;
            LastError = snapshot.LastCommandResultNull ? null : ResultError(snapshot.LastCommandResult);
            HasBaseline = true;
            Frame?.Invoke(true, Array.Empty<GameEvent>());
        }

        private void ApplyUpdate(StateUpdate update)
        {
            long next = update.Tick;
            if (Tick.HasValue && next <= Tick.Value) { return; }
            if (!Tick.HasValue || next - Tick.Value != 1 || update.Revision <= Revision)
            { Resync(); return; }
            GridGameView view = _board!.Read(GridWire.ReadObservation(update.Observation), View);
            var events = GridWire.ReadEvents(update.Events);
            View = view;
            Tick = next;
            Revision = update.Revision;
            Status = update.Status;
            EndReason = update.EndReasonNull ? null : update.EndReason;
            if (_confirmedTick == next) { FinishRequest(); }
            Frame?.Invoke(false, events);
        }

        private void ApplyResult(AiNative.Multiplayer.Protocol.Wire.CommandResult result)
        {
            LastError = ResultError(result);
            if (result.RequestSequence != LastRequestSequence + 1)
            { FinishRequest(); Resync(); return; }
            if (result.Consumed) { LastRequestSequence = result.RequestSequence; }
            if (!result.InputSequenceNull && HasBaseline)
            {
                _confirmedTick = result.TickNull ? (long?)null : result.Tick;
                if (_confirmedTick.HasValue && _confirmedTick > Tick) { return; }
            }
            FinishRequest();
            if (!HasBaseline || LastError == "StaleTick" || LastError == "SequenceGap" || LastError == "SequenceTooOld")
            { Resync(); }
        }

        private static string? ResultError(AiNative.Multiplayer.Protocol.Wire.CommandResult result) => result.Accepted
            ? null : result.RuleErrorNull ? result.Code : result.RuleError;

        private void Resync()
        {
            HasBaseline = false;
            // If a command is awaiting confirmation the Gateway is busy. Its result releases the query.
            if (_confirmedTick.HasValue) { FinishRequest(); }
            if (_requestId == null) { RoomRequestAsync(Body.GetRoom).Forget(); }
        }

        private void ApplyError(string code)
        {
            Body request = _requestType;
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
            if (request == Body.Hello || request == Body.GetRoom || request == Body.ResumeRoom || code == "OutcomeUnknown" || code == "StaleConnection")
            { CloseAsync(code).Forget(); }
            else if (request == Body.SubmitCommand && !HasBaseline && RoomId != null)
            { Resync(); }
        }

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
