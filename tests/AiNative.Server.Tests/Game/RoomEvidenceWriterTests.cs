using System;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using AiNative.Server.Diagnostics;
using Xunit;

namespace AiNative.Server.Tests.Game;

public sealed class RoomEvidenceWriterTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("room-evidence-").FullName;
    private readonly Guid _roomId = Guid.NewGuid();

    [Fact]
    public async Task CompletionPublishesDetachedJsonAndClosesAdmission()
    {
        var writer = new RoomEvidenceWriter(_directory);
        using (var source = JsonDocument.Parse("""{"replay":{"operations":2},"network":[1]}"""))
        {
            Assert.True(writer.TryPublish(_roomId, source.RootElement.GetProperty("replay"),
                source.RootElement.GetProperty("network")));
        }
        await writer.CompleteAsync();
        Assert.Equal(0, writer.IncompleteCount);
        Assert.Equal("""{"operations":2}""", Read("replay.json"));
        Assert.Equal("[1]", Read("network-trace.json"));
        JsonElement empty = JsonSerializer.SerializeToElement(Array.Empty<int>());
        Assert.False(writer.TryPublish(_roomId, empty, empty));
        Assert.Contains("EvidenceWriterStopped", (await Assert.ThrowsAsync<IOException>(writer.CompleteAsync)).Message);
    }

    [Fact]
    public async Task CollisionPreservesPublishedPairAndContinuesDrainingOtherRooms()
    {
        var writer = new RoomEvidenceWriter(_directory);
        Guid next = Guid.NewGuid();
        JsonElement original = JsonSerializer.SerializeToElement(1);
        JsonElement collision = JsonSerializer.SerializeToElement(2);
        Assert.True(writer.TryPublish(_roomId, original, original));
        Assert.True(writer.TryPublish(_roomId, collision, collision));
        Assert.True(writer.TryPublish(next, collision, collision));
        Assert.Contains(_roomId.ToString("D"), (await Assert.ThrowsAsync<IOException>(writer.CompleteAsync)).Message);
        Assert.Equal(1, writer.IncompleteCount);
        Assert.Equal("1", Read("replay.json"));
        Assert.Equal("1", Read("network-trace.json"));
        Assert.Equal("2", File.ReadAllText(Path.Combine(_directory, next.ToString("D"), "replay.json")));
        Assert.Empty(Directory.EnumerateDirectories(_directory, ".pending-*"));
    }

    [Fact]
    public async Task OverBudgetRefusesBeforeTouchingDiskAndFailsStrictCompletion()
    {
        var writer = new RoomEvidenceWriter(_directory, maxBytes: 3);
        JsonElement empty = JsonSerializer.SerializeToElement(Array.Empty<int>());
        Assert.False(writer.TryPublish(_roomId, empty, empty));
        Assert.Contains("EvidenceQueueFull", (await Assert.ThrowsAsync<IOException>(writer.CompleteAsync)).Message);
        Assert.Empty(Directory.EnumerateFileSystemEntries(_directory));
    }

    [Fact]
    public async Task UnwritableDestinationFailsOnDrainWithoutOverwritingExistingFile()
    {
        string path = Path.Combine(_directory, "occupied");
        await File.WriteAllTextAsync(path, "previous evidence");
        var writer = new RoomEvidenceWriter(path);
        JsonElement record = JsonSerializer.SerializeToElement(1);
        Assert.True(writer.TryPublish(_roomId, record, record));
        Assert.Contains("EvidenceIncomplete", (await Assert.ThrowsAsync<IOException>(writer.CompleteAsync)).Message);
        Assert.Equal(1, writer.IncompleteCount);
        Assert.Equal("previous evidence", await File.ReadAllTextAsync(path));
    }

    [Fact]
    public async Task FailedRoomCanPublishItsFaultTraceWithoutReportingSuccessfulAcceptance()
    {
        var writer = new RoomEvidenceWriter(_directory);
        writer.MarkIncomplete(_roomId, "SimulationFault");
        Assert.True(writer.TryPublish(_roomId, null, JsonSerializer.SerializeToElement("fault")));
        Assert.Contains("SimulationFault", (await Assert.ThrowsAsync<IOException>(writer.CompleteAsync)).Message);
        Assert.Equal("\"fault\"", Read("network-trace.json"));
        Assert.False(File.Exists(Path.Combine(_directory, _roomId.ToString("D"), "replay.json")));
    }

    private string Read(string name) => File.ReadAllText(Path.Combine(_directory, _roomId.ToString("D"), name));
    public void Dispose() => Directory.Delete(_directory, recursive: true);
}
