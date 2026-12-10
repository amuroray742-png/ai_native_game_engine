#nullable enable
using System;
using System.Collections.Generic;
using Google.Protobuf;
using System.Threading;
using AiNative.Multiplayer.Protocol.Wire;
using Body = AiNative.Multiplayer.Protocol.Wire.ClientEnvelope.BodyOneofCase;
using AiNative.Hosting;
using AiNative.Multiplayer.Protocol.Messages;
using AiNative.Multiplayer.Protocol.Serialization;
using AiNative.UnityCore.Network;
using Cysharp.Threading.Tasks;

namespace AiNative.Unity.Multiplayer
{
    /// <summary>主线程上的一个玩家。只发送操作意图，并以 Gateway 的基线和连续 Tick 更新画面。</summary>
    public abstract class RoomClientSession : IDisposable
    {
        private readonly IMessageClient _client;
        private RoomLatencySimulator? _simulatedLatency;
        private IMessageConnection? _connection;
        private CancellationTokenSource? _connecting;
        private CancellationTokenSource? _deadline;
        private string? _requestId, _resumeToken, _joiningRoom;
        private Body _requestType;
        private long? _confirmedTick;
        private long _generation, _sentSequence, _snapshotRevision = -1;
        private long? _probeSentUnixMs;
        private double _probeStartedAt, _nextProbeAt;
        private readonly Dictionary<string, (long Sequence, CancellationTokenSource Deadline)> _inFlight = new();
        private bool _refreshAfterCommands;
        private bool _disposed, _controlAvailable = true;
        private readonly string _gameId, _version;
        protected abstract string PayloadError { get; }
        protected virtual bool UsesContinuousSnapshots => false;

        protected RoomClientSession(IMessageClient client, string gameId, string version)
        {
            _client = client ?? throw new ArgumentNullException(nameof(client));
            _gameId = gameId;
            _version = version;
        }

        public string? ControlEpoch { get; private set; }
        public string? RoomId { get; private set; }
        public string? Status { get; private set; }
        public string? LastError { get; private set; }
        public string? EndReason { get; private set; }
        public string? PlayerId { get; private set; }
        public long ConnectionGeneration { get; private set; }
        public int PlayerCount { get; private set; }
        public int ReadyPlayerCount { get; private set; }
        public int? Seat { get; private set; }
        public long? Tick { get; private set; }
        public long Revision { get; private set; }
        /// <summary>Highest request this room has confirmed for this player, across receipts and snapshots.</summary>
        public long LastRequestSequence { get; private set; }
        /// <summary>Requests included in the snapshot currently being presented.</summary>
        protected long SnapshotRequestSequence { get; private set; }
        public bool Welcomed { get; private set; }
        /// <summary>Estimated time from this client to its Gateway, assuming synchronized UTC clocks.</summary>
        public long? UplinkMilliseconds { get; private set; }
        public double? RoundTripMilliseconds { get; private set; }
        /// <summary>可选的双向延迟模拟。设置延迟后，宿主需每帧调用 ProcessDueFrames。</summary>
        public RoomLatencySimulator SimulatedLatency => _simulatedLatency ??= new RoomLatencySimulator(ReceiveFrame);
        public bool HasBaseline { get; private set; }
        public bool Busy => _connecting != null || _requestId != null || _inFlight.Count != 0;
        protected bool ControlAvailable => _controlAvailable;
        protected bool CanPipelineCommand => UsesContinuousSnapshots && Welcomed && HasBaseline && _controlAvailable &&
            Status == "Running" && _connecting == null && _requestId == null && !_refreshAfterCommands &&
            _inFlight.Count < MultiplayerCodec.MaximumPipelinedCommands;
        protected long NextCommandSequence => checked((_inFlight.Count == 0 ? LastRequestSequence : Math.Max(_sentSequence, LastRequestSequence)) + 1);
        protected bool CanSendRoomRequest => Welcomed && HasBaseline && _controlAvailable && !Busy;
        protected bool CanSendCommand => CanSendRoomRequest && Status == "Running";
        public event Action? Changed;
        protected abstract void ResetView();
        protected virtual void OnDisconnected() { }
        protected abstract void ReadSnapshot(RoomSnapshot snapshot);
        protected virtual void AfterSnapshot() { }
        protected abstract void ReadUpdate(StateUpdate update);
        protected virtual void AfterUpdate() { }
        protected virtual void OnCommandResult(AiNative.Multiplayer.Protocol.Wire.CommandResult result) { }
        protected virtual void OnPipelinedCommandError(long sequence) { }

        public async UniTask ConnectAsync(string host, int port)
        {
            if (_disposed) { throw new ObjectDisposedException(nameof(RoomClientSession)); }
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
                next.MessageReceived += bytes =>
                {
                    if (_generation != generation) { return; }
                    if (_simulatedLatency == null) { ReceiveFrame(generation, bytes); }
                    else { _simulatedLatency.ReceiveFrame(generation, bytes); }
                };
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
            var cancelRetiredWrites = _simulatedLatency?.DetachConnection();
            ClearPipelinedCommands();
            _connecting?.Cancel();
            _connecting = null;
            FinishRequest();
            Welcomed = false;
            _probeSentUnixMs = UplinkMilliseconds = null;
            RoundTripMilliseconds = null;
            _nextProbeAt = 0;
            HasBaseline = false;
            _controlAvailable = true;
            LastError = error;
            OnDisconnected();
            cancelRetiredWrites?.Invoke();
            Changed?.Invoke();
        }

        public UniTask CreateRoomAsync()
        {
            RequireLobby();
            return RequestAsync(new ClientEnvelope { CreateRoom = new CreateRoom { GameId = _gameId, GameVersion = _version } });
        }

        /// <summary>Call from the main loop to sample this connection without occupying a room request.</summary>
        public void PollUplinkLatency()
        {
            if (!Welcomed) { return; }
            double now = UnityEngine.Time.realtimeSinceStartupAsDouble;
            if (now < _nextProbeAt) { return; }

            bool expired = _probeSentUnixMs.HasValue && UplinkMilliseconds.HasValue;
            long sent = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            _probeSentUnixMs = sent;
            _probeStartedAt = now;
            _nextProbeAt = now + 5;
            var ping = new ClientEnvelope { ProtocolVersion = MultiplayerCodec.Version,
                RequestId = MultiplayerCodec.UplinkProbeRequestId, Ping = new Heartbeat { Nonce = sent } };
            if (expired) { UplinkMilliseconds = null; }
            SendAsync(MultiplayerCodec.Encode(ping, MessageDirection.ClientToServer)).Forget();
            if (expired) { Changed?.Invoke(); }
        }

        public UniTask JoinRoomAsync(string epoch, string roomId)
        {
            RequireLobby();
            if (!Guid.TryParseExact(epoch, "D", out Guid targetEpoch) || !Guid.TryParseExact(roomId, "D", out Guid room) ||
                !string.Equals(targetEpoch.ToString("D"), ControlEpoch, StringComparison.OrdinalIgnoreCase))
            { throw new ArgumentException("Invalid room address for this Gateway."); }
            if (_requestId != null || _inFlight.Count != 0) { throw new InvalidOperationException("Waiting for a Gateway response."); }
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

        protected UniTask SendCommandAsync(ByteString command, bool waitingForStart = false)
        {
            if (!CanSendRoomRequest || Status != (waitingForStart ? "WaitingForPlayers" : "Running"))
            { throw new InvalidOperationException("Waiting for a synchronized room."); }
            _sentSequence = checked(LastRequestSequence + 1);
            return RequestAsync(new ClientEnvelope { SubmitCommand = new SubmitCommand {
                Match = CurrentMatch(), RequestSequence = _sentSequence,
                ExpectedTick = Tick ?? 0, Command = command
            } });
        }

        protected UniTask SendPipelinedCommandAsync(long sequence, ByteString command, bool scheduledInput = false)
        {
            if (!CanPipelineCommand || sequence != NextCommandSequence)
            { throw new InvalidOperationException("Cannot send another pipelined command."); }
            string id = Guid.NewGuid().ToString("N");
            var message = new ClientEnvelope { ProtocolVersion = MultiplayerCodec.Version, RequestId = id,
                SubmitCommand = new SubmitCommand { Match = CurrentMatch(), RequestSequence = sequence,
                    ExpectedTick = Tick ?? 0, Command = command, Pipelined = true, ScheduledInput = scheduledInput } };
            byte[] bytes = MultiplayerCodec.Encode(message, MessageDirection.ClientToServer);
            _sentSequence = sequence;
            var deadline = new CancellationTokenSource();
            _inFlight.Add(id, (sequence, deadline));
            WatchReplyAsync(deadline.Token).Forget();
            var sent = SendAsync(bytes);
            Changed?.Invoke();
            return sent;
        }

        private void ClearPipelinedCommands()
        {
            foreach (var entry in _inFlight.Values)
            {
                entry.Deadline.Cancel();
                entry.Deadline.Dispose();
            }
            _inFlight.Clear();
            _sentSequence = 0;
            _refreshAfterCommands = false;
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
            if (_requestId != null || _inFlight.Count != 0) { throw new InvalidOperationException("Waiting for a Gateway response."); }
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
            long generation = _generation;
            try
            {
                if (_simulatedLatency != null) { await _simulatedLatency.WaitForUplinkAsync(); }
                await WriteFrameAsync(connection, bytes);
            }
            catch (Exception)
            {
                // An interrupted write has an unknown outcome. Resume from the server's high-water mark.
                if (_generation == generation) { await CloseAsync("SendFailed"); }
            }
        }

        /// <summary>Writes one outbound frame. A host that delays writes must preserve their order and cancel pending frames on disconnect.</summary>
        protected virtual UniTask WriteFrameAsync(IMessageConnection connection, byte[] bytes) => connection.SendAsync(bytes);

        private void FinishRequest()
        {
            if (_requestType == Body.GetRoom) { _refreshAfterCommands = false; }
            _requestId = _joiningRoom = null;
            _requestType = Body.None;
            _confirmedTick = null;
            _deadline?.Cancel();
            _deadline?.Dispose();
            _deadline = null;
        }

        // A host may defer delivery. The transport only lends the span for this callback.
        protected virtual void ReceiveFrame(long generation, ReadOnlySpan<byte> bytes) => DeliverFrame(generation, bytes);

        protected void DeliverFrame(long generation, ReadOnlySpan<byte> bytes)
        {
            if (_generation != generation) { return; }
            if (!MultiplayerCodec.TryDecodeSpan(bytes, MessageDirection.ServerToClient, out var message, out _) || message == null)
            { CloseAsync("InvalidMessage").Forget(); return; }
            try { Apply(message); }
            catch (ProtocolException) { CloseAsync(PayloadError).Forget(); }
        }

        private void Apply(ClientEnvelope message)
        {
            if (message.BodyCase == Body.Pong && message.RequestId == MultiplayerCodec.UplinkProbeRequestId)
            {
                ReceiveUplinkSample(message.Pong);
                return;
            }
            if (message.BodyCase == Body.Ping)
            {
                var pong = new ClientEnvelope { ProtocolVersion = MultiplayerCodec.Version,
                    RequestId = message.HasRequestId ? message.RequestId : "heartbeat", Pong = new Heartbeat { Nonce = message.Ping.Nonce } };
                SendAsync(MultiplayerCodec.Encode(pong, MessageDirection.ClientToServer)).Forget();
                return;
            }
            if (message.HasRequestId && _inFlight.TryGetValue(message.RequestId, out var entry))
            {
                _inFlight.Remove(message.RequestId);
                entry.Deadline.Cancel();
                entry.Deadline.Dispose();
                var result = message.CommandResult;
                if (result != null && Matches(result.Match) && result.RequestSequence == entry.Sequence)
                {
                    if (result.Consumed) { LastRequestSequence = Math.Max(LastRequestSequence, entry.Sequence); }
                    else { _refreshAfterCommands = true; }
                    LastError = ResultError(result);
                    OnCommandResult(result);
                }
                else if (message.Error != null && (message.Error.MatchNull || Matches(message.Error.Match)))
                {
                    _refreshAfterCommands = true;
                    OnPipelinedCommandError(entry.Sequence);
                    ApplyError(message.Error.Code);
                }
                else { CloseAsync("InvalidMessage").Forget(); return; }

                if (_inFlight.Count == 0 && _refreshAfterCommands)
                {
                    _sentSequence = 0;
                    Resync();
                }
                Changed?.Invoke();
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
                    string epoch = Id(welcome.ControlEpoch);
                    string player = Id(welcome.PlayerId);
                    if (RoomId != null && (ControlEpoch != epoch || PlayerId != player)) { ClearRoom(); }
                    PlayerId = player;
                    ConnectionGeneration = welcome.ConnectionGeneration;
                    ControlEpoch = epoch;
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
                    ReadPlayers(status.Players);
                    Status = status.Status;
                    EndReason = status.EndReasonNull ? null : status.EndReason;
                    Revision = status.Revision;
                    if (UsesContinuousSnapshots && (Status == "Closed" || Status == "Faulted"))
                    {
                        string? reason = EndReason;
                        FinishRequest();
                        ClearRoom();
                        LastError = reason;
                    }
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

        private void ReceiveUplinkSample(Heartbeat pong)
        {
            if (_probeSentUnixMs != pong.Nonce) { return; }
            long? sample = null;
            double now = UnityEngine.Time.realtimeSinceStartupAsDouble;
            if (pong.HasGatewayReceivedUnixMs && now < _nextProbeAt)
            {
                RoundTripMilliseconds = (now - _probeStartedAt) * 1000;
                long upstream = pong.GatewayReceivedUnixMs - pong.Nonce;
                // A one-way duration outside the measured round trip indicates incompatible clocks.
                if (upstream >= 0 && upstream <= Math.Ceiling((now - _probeStartedAt) * 1000))
                { sample = upstream; }
            }
            _probeSentUnixMs = null;
            _nextProbeAt = now + 2;
            if (UplinkMilliseconds == sample) { return; }
            UplinkMilliseconds = sample;
            Changed?.Invoke();
        }

        private void ClearRoom()
        {
            ClearPipelinedCommands();
            RoomId = Status = EndReason = null;
            Seat = null;
            PlayerCount = ReadyPlayerCount = 0;
            Revision = LastRequestSequence = SnapshotRequestSequence = 0;
            _snapshotRevision = -1;
            Tick = null;
            ResetView();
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
                // Full frames queued before an in-room refresh still carry live events. A new
                // connection must wait for its own ResumeRoom baseline before accepting pushes.
                bool refreshing = UsesContinuousSnapshots && _requestType == Body.GetRoom && _snapshotRevision >= 0;
                if ((!HasBaseline && !refreshing) || !Matches(snapshot.Match)) { return; }
            }
            else if (_requestType != Body.CreateRoom && _requestType != Body.JoinRoom && _requestType != Body.ResumeRoom && _requestType != Body.GetRoom)
            { return; }
            if (Id(snapshot.Match.ControlEpoch) != ControlEpoch || (RoomId != null && !Matches(snapshot.Match))) { return; }
            string room = Id(snapshot.Match.RoomId);
            if (_joiningRoom != null && room != _joiningRoom) { return; }
            if (snapshot.Revision < Revision)
            {
                // A pushed complete frame may already have satisfied the refresh.
                if (hasRequestId && _requestType == Body.GetRoom && HasBaseline) { FinishRequest(); }
                return;
            }
            long? tick = snapshot.TickNull ? (long?)null : snapshot.Tick;
            if (!UsesContinuousSnapshots && Tick.HasValue && (!tick.HasValue || tick < Tick)) { return; }
            if (!hasRequestId && snapshot.Revision == _snapshotRevision && tick == Tick) { return; }
            if (tick.HasValue == snapshot.ObservationNull)
            { throw new ProtocolException("InvalidProtocol", "Snapshot tick and observation must arrive together."); }
            ReadSnapshot(snapshot);
            _snapshotRevision = snapshot.Revision;
            if (hasRequestId) { FinishRequest(); }
            Tick = tick;
            Revision = snapshot.Revision;
            RoomId = room;
            Seat = snapshot.Seat;
            ReadPlayers(snapshot.Players);
            Status = snapshot.Status;
            EndReason = snapshot.EndReasonNull ? null : snapshot.EndReason;
            SnapshotRequestSequence = snapshot.LastRequestSequence;
            if (SnapshotRequestSequence >= LastRequestSequence)
            {
                LastRequestSequence = SnapshotRequestSequence;
                LastError = snapshot.LastCommandResultNull ? null : ResultError(snapshot.LastCommandResult);
            }
            HasBaseline = true;
            AfterSnapshot();
        }

        private void ReadPlayers(RoomPlayers players)
        {
            PlayerCount = players.Items.Count;
            ReadyPlayerCount = 0;
            foreach (var player in players.Items)
            {
                if (player.Online) { ReadyPlayerCount++; }
            }
        }

        private void ApplyUpdate(StateUpdate update)
        {
            long next = update.Tick;
            if (Tick.HasValue && next <= Tick.Value) { return; }
            if (!Tick.HasValue || next - Tick.Value != 1 || update.Revision <= Revision)
            { Resync(); return; }
            ReadUpdate(update);
            Tick = next;
            Revision = update.Revision;
            Status = update.Status;
            EndReason = update.EndReasonNull ? null : update.EndReason;
            if (_confirmedTick == next) { FinishRequest(); }
            AfterUpdate();
        }

        private void ApplyResult(AiNative.Multiplayer.Protocol.Wire.CommandResult result)
        {
            LastError = ResultError(result);
            if (result.RequestSequence != _sentSequence)
            { FinishRequest(); Resync(); return; }
            if (result.Consumed) { LastRequestSequence = Math.Max(LastRequestSequence, result.RequestSequence); }
            OnCommandResult(result);
            if (!UsesContinuousSnapshots && !result.InputSequenceNull && HasBaseline)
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
            if (_inFlight.Count != 0) { _refreshAfterCommands = true; }
            else if (_requestId == null) { RoomRequestAsync(Body.GetRoom).Forget(); }
        }

        private void ApplyError(string code)
        {
            Body request = _requestType;
            if (request == Body.GetRoom && _refreshAfterCommands && code == "RateLimited")
            {
                // The Gateway did not admit this read. Keep the original timeout and request
                // lock while its budget refills. Disconnect or a completed refresh cancels it.
                RetryBaselineAsync(_requestId!, _deadline!.Token).Forget();
                return;
            }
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

        private async UniTask RetryBaselineAsync(string id, CancellationToken token)
        {
            try { await UniTask.Delay(TimeSpan.FromMilliseconds(150), ignoreTimeScale: true, cancellationToken: token); }
            catch (OperationCanceledException) { return; }
            if (token.IsCancellationRequested || _requestId != id || RoomId == null) { return; }
            var message = new ClientEnvelope { ProtocolVersion = MultiplayerCodec.Version, RequestId = id,
                GetRoom = new MatchRequest { Match = CurrentMatch() } };
            await SendAsync(MultiplayerCodec.Encode(message, MessageDirection.ClientToServer));
        }

        public void Dispose()
        {
            if (_disposed) { return; }
            _disposed = true;
            Changed = null;
            ResetView();
            _resumeToken = null;
            DisconnectAsync().Forget();
        }
    }
}
