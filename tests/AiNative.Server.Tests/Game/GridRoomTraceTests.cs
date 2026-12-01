using AiNative.GridGame.Multiplayer.Protocol;
using System;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AiNative.GridGame.Hosting;
using AiNative.GridGame.Server;
using AiNative.Hosting;
using AiNative.Server.Diagnostics;
using AiNative.Server.Game;
using Xunit;

namespace AiNative.Server.Tests.Game;

public sealed class GridRoomTraceTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("ainative-room-trace-").FullName;
    private readonly GridRoomFixture _match = new();
    private readonly HostEnvironment _environment = new("test", "test-os", "x64", JsonData.EmptyObject);

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [Fact]
    public async Task CompletedRoomReplaysAuthoritativeInputsAndKeepsNetworkRejectionsSeparate()
    {
        var writer = new RoomEvidenceWriter(_directory);
        await using var room = Create(writer);
        await _match.Start(room);
        var duplicate = _match.Request(_match.A, 1, 0, GridRoomFixture.MoveRight);
        var move = await room.SubmitAsync(duplicate);
        Assert.Equal("Ok", move.Code);
        Assert.Equal(move.InputSequence, (await room.SubmitAsync(duplicate)).InputSequence);
        var stale = _match.Request(_match.A, 2, 0, GridRoomFixture.EndTurn);
        Assert.Equal("StaleTick", (await room.SubmitAsync(stale)).Code);
        Assert.Equal("RuleRejected", (await room.SubmitAsync(_match.Request(_match.B, 1, 1, GridRoomFixture.EndTurn))).Code);
        var win = await room.SubmitAsync(_match.Request(_match.A, 3, 2, GridRoomFixture.Attack));
        Assert.Equal("Finished", win.Status);
        await room.StopAsync();
        await writer.CompleteAsync();

        var module = new GridGameModule();
        ReplayRecord record = ReplayRecord.Read(Read("replay.json"), new GameRegistry(module));
        Assert.Equal(6, record.Checkpoints.Count);
        Assert.Equal("B", record.Commands.Operations[2].Command!.Value.GetProperty("side").GetString());
        using IHostedGame restored = StateCodec.Restore(record.Initial, _environment);
        var run = HostVerification.Record(module, record.Initial.Configuration, restored, record.Commands, _environment, record);
        Assert.Equal(2, run.Accepted);
        Assert.Equal(1, run.Rejected);
        Assert.True(JsonElement.DeepEquals(GridWireJson.DecodeObservation(win.Observation!), run.Observation));

        JsonElement network = Read("network-trace.json");
        Assert.Equal(JsonValueKind.Null, network.GetProperty("failure").ValueKind);
        JsonElement submissions = network.GetProperty("submissions");
        Assert.Equal(3, submissions.GetArrayLength());
        Assert.Equal(duplicate.OperationId, submissions[0].GetProperty("operationId").GetGuid());
        Assert.Equal(move.InputSequence, submissions[0].GetProperty("inputSequence").GetInt64());
        JsonElement rejection = Assert.Single(network.GetProperty("rejections").EnumerateArray());
        Assert.Equal(stale.OperationId, rejection.GetProperty("operationId").GetGuid());
        Assert.Equal("StaleTick", rejection.GetProperty("code").GetString());
        Assert.Equal(1, rejection.GetProperty("tick").GetInt64());
    }

    [Fact]
    public async Task ThousandthCommandFinishesAndNextSubmissionFailsEvidenceBeforeEnteringSimulation()
    {
        var writer = new RoomEvidenceWriter(_directory);
        await using var room = Create(writer);
        await _match.Start(room);
        for (int tick = 0; tick < 1000; tick++)
        {
            var player = tick % 2 == 0 ? _match.A : _match.B;
            var request = _match.Request(player, tick / 2 + 1, tick, GridRoomFixture.EndTurn);
            Assert.Equal("Ok", (await room.SubmitAsync(request)).Code);
        }
        var overLimit = await room.SubmitAsync(_match.Request(_match.A, 501, 1000, GridRoomFixture.EndTurn));
        Assert.False(overLimit.Consumed);
        Assert.Null(overLimit.InputSequence);
        Assert.Equal("RoomOverloaded", (await room.ClosedSummary).EndReason);
        await room.StopAsync();
        await Assert.ThrowsAsync<IOException>(writer.CompleteAsync);
        JsonElement network = Read("network-trace.json");
        Assert.Equal("TraceCommandLimit", network.GetProperty("failure").GetString());
        Assert.Equal(1000, network.GetProperty("simulatedCommands").GetInt32());
        JsonElement checkpoints = Read("replay.json").GetProperty("checkpoints");
        Assert.Equal(2000, checkpoints.GetArrayLength());
        Assert.Equal("1000", checkpoints[1999].GetProperty("runtime").GetProperty("submitted").GetString());
    }

    [Fact]
    public async Task RepeatedNetworkRejectionsAreBoundedAndNeverCreateDomainCheckpoints()
    {
        var writer = new RoomEvidenceWriter(_directory);
        await using var room = Create(writer);
        await _match.Start(room);
        var gap = _match.Request(_match.A, 3, 0, GridRoomFixture.EndTurn);
        for (int i = 0; i <= 1000; i++)
        { Assert.Equal("SequenceGap", (await room.SubmitAsync(gap)).Code); }
        Assert.Equal("RoomOverloaded", (await room.ClosedSummary).EndReason);
        await room.StopAsync();
        await Assert.ThrowsAsync<IOException>(writer.CompleteAsync);
        JsonElement network = Read("network-trace.json");
        Assert.Equal("TraceRejectionLimit", network.GetProperty("failure").GetString());
        Assert.Equal(1000, network.GetProperty("rejections").GetArrayLength());
        Assert.Empty(Read("replay.json").GetProperty("checkpoints").EnumerateArray());
    }

    [Fact]
    public async Task CreationFaultPublishesAnExplicitFailureWithoutFabricatingAnInitialCheckpoint()
    {
        var writer = new RoomEvidenceWriter(_directory);
        await using var room = new GridGameRoom(_match.Route, GridRoomFixture.ScenarioConfiguration,
            _ => throw new InvalidOperationException("Injected host failure"), trace: new(_environment, writer));
        await room.AdmitAsync(_match.A.PlayerId);
        await room.AdmitAsync(_match.B.PlayerId);
        await room.StopAsync();
        await Assert.ThrowsAsync<IOException>(writer.CompleteAsync);
        var network = Read("network-trace.json");
        Assert.Equal("SimulationFaulted", network.GetProperty("failure").GetString());
        Assert.Equal(0, network.GetProperty("trustedOperations").GetInt32());
        Assert.False(File.Exists(Path.Combine(_directory, _match.Route.RoomId.ToString("D"), "replay.json")));
    }

    private sealed class FaultClock : TimeProvider
    {
        public Action? OnRead;
        public override long GetTimestamp()
        {
            Interlocked.Exchange(ref OnRead, null)?.Invoke();
            return base.GetTimestamp();
        }
    }

    [Fact]
    public async Task KnownRoomFaultPublishesRecordedPrefixWithoutReadingDisposedHost()
    {
        var writer = new RoomEvidenceWriter(_directory);
        var clock = new FaultClock();
        GridHost? ownerHost = null;
        await using var room = new GridGameRoom(_match.Route, GridRoomFixture.ScenarioConfiguration,
            configuration => ownerHost = GridRoomFixture.CreateHost(configuration), clock, new(_environment, writer));
        await _match.Start(room);
        Assert.Equal("Ok", (await room.SubmitAsync(_match.Request(_match.A, 1, 0, GridRoomFixture.EndTurn))).Code);

        // 下一条提交前由房间线程注入释放，确保之后读取模拟必定失败。
        clock.OnRead = () => ownerHost!.Dispose();
        var failure = await Assert.ThrowsAsync<RoomAdmissionException>(() =>
            room.SubmitAsync(_match.Request(_match.B, 1, 1, GridRoomFixture.EndTurn)));
        Assert.Equal("OutcomeUnknown", failure.Code);
        await room.StopAsync();
        await Assert.ThrowsAsync<IOException>(writer.CompleteAsync);
        JsonElement network = Read("network-trace.json");
        Assert.Equal("SimulationFaulted", network.GetProperty("failure").GetString());
        ReplayRecord prefix = ReplayRecord.Read(Read("replay.json"), new GameRegistry(new GridGameModule()));
        Assert.Equal(2, prefix.Checkpoints.Count);
    }

    [Fact]
    public void PendingSubmissionAfterLastTickRemainsLocatableAfterHostDisposal()
    {
        var module = new GridGameModule();
        var configuration = module.ReadConfiguration(GridRoomFixture.ScenarioConfiguration);
        using GridHost host = module.CreatePlay(configuration, 42);
        var recorder = new HostTraceRecorder(module, configuration, host, _environment);
        var first = new AiNative.GridGame.EndTurn(AiNative.GridGame.Side.A);
        recorder.Submitted(GridGameModule.EncodePlayCommand(first), host.Submit(first));
        recorder.Advanced(host.Advance());
        var next = new AiNative.GridGame.EndTurn(AiNative.GridGame.Side.B);
        recorder.Submitted(GridGameModule.EncodePlayCommand(next), host.Submit(next));
        // 故障后的可信数据导出不能读取运行时，已提交但未推进的输入单独定位。
        host.Dispose();
        JsonElement last = recorder.LastCheckpoint;
        Assert.Equal("2", last.GetProperty("runtime").GetProperty("submitted").GetString());
        var prefix = ReplayRecord.Read(recorder.CaptureReplayPrefix(), new GameRegistry(module));
        Assert.Equal(2, prefix.Checkpoints.Count);
        Assert.Equal("1", prefix.Checkpoints[1].GetProperty("runtime").GetProperty("submitted").GetString());
    }

    private GridGameRoom Create(RoomEvidenceWriter writer) =>
        GridGameRoom.Create(_match.Route, GridRoomFixture.ScenarioConfiguration, 42, trace: new(_environment, writer));

    private JsonElement Read(string name) =>
        JsonData.Parse(File.ReadAllBytes(Path.Combine(_directory, _match.Route.RoomId.ToString("D"), name)));
}
