using System;
using System.Text.Json;
using AiNative.Core;
using AiNative.GridGame.Hosting;
using AiNative.GridGame.Multiplayer.Protocol;
using AiNative.Server.Diagnostics;
using AiNative.Server.Protocol.Messages;
using AiNative.Server.Rooms;
using Google.Protobuf;

namespace AiNative.GridGame.Server
{
    /// <summary>只在 DedicatedThreadActor 的线程访问，包括创建、编码公开观察与释放。</summary>
    internal sealed class GridGameRoomState : TwoPlayerRoomState
    {
        private readonly Func<GridHost> _createHost;
        private readonly GridRoomTrace? _trace;
        private readonly JsonElement _configuration;
        private GridHost? _host;

        internal GridGameRoomState(TwoPlayerRoom room, RoomRoute route, ByteString board, Func<GridHost> createHost,
            TimeProvider clock, GridRoomTrace? trace, JsonElement configuration)
            : base(room, route, board, clock)
        {
            _createHost = createHost;
            _trace = trace;
            _configuration = configuration;
        }

        protected override ByteString? StartGame()
        {
            try
            {
                _host = _createHost();
                if (_host.Tick != 0 || _host.Submitted != 0 || _host.Processed != 0 || _host.Pending != 0)
                {
                    Terminate("SimulationFaulted", faulted: true);
                    return null;
                }
            }
            catch { Terminate("SimulationFaulted", faulted: true); return null; }
            try
            {
                var observation = GridWire.EncodeObservation(_host.CaptureObservation().State);
                _trace?.Start(_configuration, _host);
                return observation;
            }
            catch { Terminate("ResultEncodingFailed", faulted: true); return null; }
        }

        protected override void DisposeGame() => _host?.Dispose();
        protected override bool RecordRejection(RoomInput request, RoomCommandReply reply) =>
            _trace?.RecordRejection(request, reply, Tick, Revision) ?? true;
        protected override void FinishTrace(bool faulted) => _trace?.Finish(faulted);
        protected override void PublishTrace(string? failure) => _trace?.Publish(failure);

        protected override RoomCommandReply Apply(RoomInput input, int seat, Action<RoomCommandReply> complete)
        {
            var request = (GridRoomRequest)input;
            if (request.Prepare(seat == 0 ? Side.A : Side.B) is not GridCommand command)
            { return Reject(request, "InvalidCommand", consumed: true); }
            if (Tick != request.ExpectedTick)
            { return Reject(request, "StaleTick", consumed: true); }
            if (_trace != null && !_trace.CanSubmit())
            {
                Terminate("RoomOverloaded", faulted: true);
                return Reject(request, "RoomLost");
            }
            return Advance(request, command, seat);
        }

        private RoomCommandReply Advance(GridRoomRequest request, GridCommand command, int actorSeat)
        {
            GridHost host = _host!;
            long sequence = host.Submit(command);
            _trace?.Submitted(request, command, sequence, Revision);
            long start = ServerMetrics.Start(ServerMetrics.Simulation);
            TickResult<GridGameView> frame = host.AdvanceTick();
            ServerMetrics.Finish(ServerMetrics.Simulation, start);
            ByteString events;
            ByteString observation;
            try
            {
                _trace?.Advanced(host.EncodeTick(frame));
                events = GridWire.EncodeEvents(frame.Events);
                observation = GridWire.EncodeObservation(frame.Observation.State);
            }
            catch
            {
                Terminate("ResultEncodingFailed", faulted: true);
                throw;
            }
            InputResult input = frame.Inputs[0];
            if (input.Result.Succeeded)
            { RecordActivity(); }
            if (frame.Observation.State.Winner.HasValue)
            {
                FinishGame("GameWon");
            }
            PublishFrame(frame.Tick, observation);
            return new RoomCommandReply(request.RequestId, request.RequestSequence,
                input.Result.Succeeded ? "Ok" : "RuleRejected", true, input.Sequence, Tick,
                input.Result.Succeeded, input.Result.Error, Revision, events, observation, actorSeat, Status, EndReason);
        }
    }
}
