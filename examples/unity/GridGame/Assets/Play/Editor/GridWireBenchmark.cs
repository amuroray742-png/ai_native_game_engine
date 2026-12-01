using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using AiNative.Multiplayer.Protocol.Messages;
using AiNative.Multiplayer.Protocol.Serialization;
using AiNative.Multiplayer.Protocol.Wire;
using Google.Protobuf;
using Grid = AiNative.GridGame.Multiplayer.Protocol.Wire;
using UnityEditor;
using UnityEditor.Profiling;
using UnityEditorInternal;
using UnityEngine.Profiling;

namespace AiNative.Examples.GridGame.Play.Editor
{
    // Run on the Editor main thread. Each delegate processes the same logical message on every iteration.
    public static class GridWireBenchmark
    {
        private const int Iterations = 4096;
        private const int AllocationIterations = 8;
        private const string CalibrationMarker = "GridWire.PositiveControl";
        private static readonly List<Sample> Measurements = new List<Sample>();
        private static string _output;
        private static int _profiledFrame;
        private static int _phase;
        private static double _deadline;

        private sealed class Sample
        {
            internal string Type;
            internal string EncodeMarker;
            internal string DecodeMarker;
            internal int Size;
            internal Action Encode;
            internal Action Decode;
            internal double EncodeTime;
            internal double DecodeTime;
            internal long EncodeBytes;
            internal long DecodeBytes;
        }

        // Run with unity open --batchmode and -executeMethod. The Editor exits after its profiler
        // publishes the marked frame. Timings are measured before enabling the allocation profiler.
        public static void Run()
        {
            string[] args = Environment.GetCommandLineArgs();
            int option = Array.IndexOf(args, "-wireBenchmarkOutput");
            if (option < 0 || option + 1 == args.Length) { throw new ArgumentException("Missing -wireBenchmarkOutput"); }
            _output = args[option + 1];
            Samples((type, encode, decode) =>
            {
                byte[] body = encode();
                var sample = new Sample { Type = type, Size = body.Length + 4,
                    EncodeMarker = "GridWire.Encode." + type, DecodeMarker = "GridWire.Decode." + type,
                    Encode = () => encode(), Decode = () => decode(body) };
                for (int warm = 0; warm < 64; warm++) { sample.Encode(); sample.Decode(); }
                sample.EncodeTime = MeasureTime(sample.Encode);
                sample.DecodeTime = MeasureTime(sample.Decode);
                Measurements.Add(sample);
            });

            ProfilerDriver.profileEditor = true;
            ProfilerDriver.enabled = true;
            _deadline = EditorApplication.timeSinceStartup + 30;
            EditorApplication.update += Advance;
        }

        private static double MeasureTime(Action operation)
        {
            long start = Stopwatch.GetTimestamp();
            for (int i = 0; i < Iterations; i++) { operation(); }
            return (Stopwatch.GetTimestamp() - start) * 1000000.0 / Stopwatch.Frequency / Iterations;
        }

        private static void Advance()
        {
            try
            {
                if (EditorApplication.timeSinceStartup > _deadline)
                { throw new InvalidOperationException("Profiler did not capture the marked Editor main-thread samples."); }
                // The headless Editor connects its in-process profiler asynchronously.
                if (ProfilerDriver.lastFrameIndex < 2 || _phase++ < 4) { return; }
                if (_phase == 5)
                {
                    _profiledFrame = ProfilerDriver.lastFrameIndex;
                    Profile(CalibrationMarker, AllocateControl);
                    foreach (var sample in Measurements)
                    {
                        Profile(sample.EncodeMarker, sample.Encode);
                        Profile(sample.DecodeMarker, sample.Decode);
                    }
                    return;
                }
                for (int frame = Math.Max(ProfilerDriver.firstFrameIndex, _profiledFrame); frame <= ProfilerDriver.lastFrameIndex; frame++)
                {
                    using var data = ProfilerDriver.GetRawFrameDataView(frame, 0);
                    if (!data.valid || !TryBytes(data, CalibrationMarker, out long calibration)) { continue; }
                    if (calibration < 1024L * AllocationIterations)
                    { throw new InvalidOperationException("Profiler GC.Alloc positive control did not record the expected allocation."); }
                    var lines = new List<string> { "type,frameBytes,encodeMicroseconds,decodeMicroseconds,encodeAllocatedBytes,decodeAllocatedBytes" };
                    foreach (var sample in Measurements)
                    {
                        if (!TryBytes(data, sample.EncodeMarker, out sample.EncodeBytes) || !TryBytes(data, sample.DecodeMarker, out sample.DecodeBytes))
                        { throw new InvalidOperationException("Incomplete GC.Alloc profile for " + sample.Type); }
                        lines.Add(FormattableString.Invariant($"{sample.Type},{sample.Size},{sample.EncodeTime:F3},{sample.DecodeTime:F3},{(double)sample.EncodeBytes/AllocationIterations:F1},{(double)sample.DecodeBytes/AllocationIterations:F1}"));
                    }
                    File.WriteAllLines(_output, lines);
                    UnityEngine.Debug.Log($"GridWire allocation calibration: {calibration} bytes across {AllocationIterations} arrays; {data.threadName}, frame {frame}.");
                    Finish(0);
                    return;
                }
            }
            catch (Exception error)
            {
                UnityEngine.Debug.LogException(error);
                Finish(1);
            }
        }

        private static void Finish(int code)
        {
            EditorApplication.update -= Advance;
            ProfilerDriver.enabled = false;
            EditorApplication.Exit(code);
        }

        private static void AllocateControl() => GC.KeepAlive(new byte[1024]);

        private static void Profile(string marker, Action operation)
        {
            Profiler.BeginSample(marker);
            try
            {
                for (int i = 0; i < AllocationIterations; i++) { operation(); }
            }
            finally { Profiler.EndSample(); }
        }

        private static bool TryBytes(RawFrameDataView data, string marker, out long result)
        {
            result = 0;
            int root = data.GetMarkerId(marker);
            int alloc = data.GetMarkerId("GC.Alloc");
            if (root == FrameDataView.invalidMarkerId || alloc == FrameDataView.invalidMarkerId) { return false; }
            for (int i = 0; i < data.sampleCount; i++)
            {
                if (data.GetSampleMarkerId(i) != root) { continue; }
                int last = i + data.GetSampleChildrenCountRecursive(i);
                for (int child = i + 1; child <= last; child++)
                {
                    if (data.GetSampleMarkerId(child) == alloc)
                    { result += data.GetSampleMetadataAsLong(child, 0); }
                }
                return true;
            }
            return false;
        }

        private static void Samples(Action<string, Func<byte[]>, Action<byte[]>> sample)
        {
            var incoming = MessageDirection.ClientToServer;
            var outgoing = MessageDirection.ServerToClient;
            var match = new MatchRef { ControlEpoch = WireUuid.Encode(new Guid("00000000-0000-4000-8000-000000000001")),
                RoomId = WireUuid.Encode(new Guid("00000000-0000-4000-8000-000000000002")) };
            var players = new RoomPlayers();
            players.Items.Add(new RoomPlayer { PlayerId = WireUuid.Encode(new Guid("00000000-0000-4000-8000-000000000003")), Seat = 0, Online = true });
            players.Items.Add(new RoomPlayer { PlayerId = WireUuid.Encode(new Guid("00000000-0000-4000-8000-000000000004")), Seat = 1, Online = true });
            var observation = new Grid.Observation { Units = new Grid.Pawns(), ActiveSide = "A", ActionPoints = 1, TurnIndex = 1, WinnerNull = true };
            observation.Units.Items.Add(new Grid.Pawn { Id = 1, Side = "A", Position = new Grid.Point { X = 1, Y = 0 }, Health = 3 });
            observation.Units.Items.Add(new Grid.Pawn { Id = 2, Side = "B", Position = new Grid.Point { X = 2, Y = 0 }, Health = 3 });
            var events = new Grid.Events { List = new Grid.EventList() };
            events.List.Items.Add(new Grid.Event { Moved = new Grid.Moved { UnitId = 1,
                From = new Grid.Point { X = 0, Y = 0 }, To = new Grid.Point { X = 1, Y = 0 } } });
            Add(new ClientEnvelope { RequestId = "r1", Ping = new Heartbeat { Nonce = 1 } }, incoming);
            Add(new ClientEnvelope { RequestId = "r1", SubmitCommand = new SubmitCommand { Match = match,
                RequestSequence = 1, ExpectedTick = 0, Command = new Grid.Command { Move = new Grid.MoveIntent { UnitId = 1, Direction = "Right" } }.ToByteString() } }, incoming);
            Add(new ClientEnvelope { StateUpdate = new StateUpdate { Match = match, Revision = 3, Status = "Running", Tick = 1,
                InputSequence = 1, ActorSeat = 0, RequestSequence = 1, Accepted = true, RuleErrorNull = true,
                Events = events.ToByteString(), Observation = observation.ToByteString(), EndReasonNull = true } }, outgoing);
            Add(new ClientEnvelope { RequestId = "r1", RoomSnapshot = new RoomSnapshot { Match = match, Revision = 4,
                Status = "Running", Seat = 0, Players = players, Configuration = new Grid.Board { Width = 4, Height = 3, Obstacles = new Grid.Points() }.ToByteString(),
                Tick = 1, Observation = observation.ToByteString(), LastRequestSequence = 1, LastCommandResultNull = true, EndReasonNull = true } }, outgoing);

            void Add(ClientEnvelope envelope, MessageDirection direction)
            {
                envelope.ProtocolVersion = MultiplayerCodec.Version;
                sample(envelope.BodyCase.ToString(), () => MultiplayerCodec.Encode(envelope, direction),
                    body => { if (!MultiplayerCodec.TryDecode(body, direction, out _, out _)) { throw new InvalidDataException(envelope.BodyCase.ToString()); } });
            }
        }
    }
}
