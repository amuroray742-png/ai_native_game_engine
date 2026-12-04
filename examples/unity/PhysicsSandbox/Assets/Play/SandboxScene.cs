#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using AiNative.Core;
using AiNative.Hosting;
using AiNative.Physics;
using AiNative.Physics.Jolt;
using AiNative.PhysicsSandbox;
using AiNative.PhysicsSandbox.Hosting;
using AiNative.Unity;
using UnityEngine;
using NVector = System.Numerics.Vector3;

namespace AiNative.Examples.PhysicsPlay
{
    public sealed class SandboxScene : PlaySceneHost<SandboxCommand, IReadOnlyList<ObservedBody>>
    {
        internal PhysicsSandboxModule Module { get; } = new PhysicsSandboxModule(new JoltWorldFactory(), "ainative_jolt");
        internal SandboxHost Session { get; private set; } = null!;
        internal HostEnvironment EnvironmentIdentity { get; private set; } = null!;
        internal JsonElement Configuration { get; private set; }
        internal SandboxDisplay Display { get; private set; } = null!;
        internal RealtimePresentationBuffer<IReadOnlyList<ObservedBody>> Frames => Host.Realtime!;
        internal HostTraceRecorder? Recorder { get; set; }
        internal Func<double> FrameSeconds { get; set; } = () => Time.deltaTime;
        internal event Action<PresentationEvents>? EventsPresented;
        internal bool Paused { get; set; }
        internal string Feedback { get; private set; } = "";
        internal int Contacts { get; private set; }
        private GameRegistry _registry = null!;
        internal string SavePath { private get; set; } = "";
        internal SandboxApplication ApplicationHost { get; private set; } = null!;
        internal Exception? StartupError { get; private set; }
        internal bool Ready => Session != null;
        internal event Action? RefreshHud;
        internal event Action? WorldChanged;
        internal event Action? Disconnecting;
        private GameObject _box = null!, _sphere = null!;

        protected override void ConnectScene()
        {
            _registry = new GameRegistry(Module);
            EnvironmentIdentity = SandboxIdentity.Read(Module);
            SavePath = Path.Combine(Application.persistentDataPath, "physics-v2.snapshot.json");
            StartupError = null;
            ApplicationHost = FindFirstObjectByType<SandboxApplication>();
            if (ApplicationHost == null)
            {
                ApplicationHost = SandboxApplication.Create();
            }
            ApplicationHost.Attach(this);
        }

        internal void StartWorld(GameObject box, GameObject sphere)
        {
            _box = box;
            _sphere = sphere;
            Restart();
            RefreshHud?.Invoke();
        }

        internal void ReportStartupFailure(Exception error)
        {
            StartupError = error;
            Debug.LogException(error, this);
            enabled = false;
        }

        internal void Restart()
        {
            var scene = JsonData.Parse(File.ReadAllBytes(Path.Combine(Application.streamingAssetsPath, "physics.scenario.json")));
            var configuration = _registry.ReadScenario(scene).Configuration;
            Replace(() => Module.CreatePlay(configuration, 42), configuration);
            Paused = false;
        }

        internal JsonElement Save() => StateCodec.Encode(Module, Configuration, Session, EnvironmentIdentity);

        internal void Load(JsonElement json)
        {
            var snapshot = StateCodec.Read(json, _registry);
            JsonData.Require(JsonData.Hash(snapshot.Configuration) == JsonData.Hash(Configuration),
                "ExpectedConfigMismatch", "$.configuration");
            Replace(() => (SandboxHost)StateCodec.Restore(snapshot, EnvironmentIdentity), snapshot.Configuration);
            Paused = true;
        }

        private void Replace(Func<SandboxHost> create, JsonElement configuration)
        {
            SandboxHost? candidate = null;
            SandboxDisplay? staged = null;
            try
            {
                Host.Replace(() =>
                {
                    candidate = create();
                    try
                    {
                        staged = new SandboxDisplay(transform, _box, _sphere);
                        var initial = candidate.CaptureObservation();
                        staged.Draw(initial, initial, 1);
                        if (Camera.main == null) { throw new InvalidOperationException("A MainCamera is required."); }
                        return candidate;
                    }
                    catch { candidate.Dispose(); throw; }
                });
            }
            catch
            {
                staged?.Dispose();
                if (Host.IsFaulted && Host.Realtime == null) { ReleaseDisplay(); }
                throw;
            }
            ReleaseDisplay();
            Display = staged!;
            Session = candidate!;
            Configuration = configuration;
            Display.Root.SetActive(true);
            Feedback = "";
            Contacts = 0;
            WorldChanged?.Invoke();
        }

        private void ReleaseDisplay()
        {
            Display?.Dispose();
            Display = null!;
            Session = null!;
            Recorder = null;
        }

        internal long Submit(SandboxCommand command)
        {
            long sequence = Host.Submit(command);
            Recorder?.Submitted(Module.EncodePlayCommand(command), sequence);
            Feedback = $"操作 {sequence} 已排队";
            return sequence;
        }

        protected override void SampleInput()
        {
            if (Input.GetMouseButtonDown(0)) { HandlePointer(Input.mousePosition); }
        }

        internal void HandlePointer(Vector2 screen)
        {
            if (Ready) { ApplicationHost.SelectBodyAt(Display, screen); }
        }

        protected override void PumpFrame() => Host.Pump(FrameSeconds(), Paused || Time.timeScale == 0,
            Recorder == null ? null : RecordStep);

        private void RecordStep(TickResult<IReadOnlyList<ObservedBody>> frame) =>
            Recorder!.Advanced(Session.EncodeTick(frame));

        protected override void PresentFrame()
        {
            PresentationEvents? batch;
            while ((batch = Frames.TakeEvents()) != null)
            {
                foreach (var input in batch.Inputs)
                {
                    Feedback = input.Result.Succeeded ? $"操作 {input.Sequence} 已于第 {batch.Tick} 步执行" :
                        $"Tick {batch.Tick}   {input.Result.Error}";
                }
                foreach (var value in batch.Events)
                {
                    if (value is ContactChanged contact && contact.Contact.Started) { Contacts++; }
                }
                EventsPresented?.Invoke(batch);
            }
            Display.Draw(Frames.Previous, Frames.Current, (float)Host.Interpolation);
            RefreshHud?.Invoke();
        }

        internal void SaveToFile(string path)
        {
            byte[] bytes = JsonData.CanonicalBytes(Save());
            string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllBytes(temp, bytes);
                if (File.Exists(path)) { File.Replace(temp, path, null); }
                else { File.Move(temp, path); }
            }
            finally { if (File.Exists(temp)) { File.Delete(temp); } }
            Feedback = $"已保存第 {Session.Tick} 步";
        }

        internal void LoadFile(string path) => Load(JsonData.Parse(File.ReadAllBytes(path)));

        protected override void DisconnectScene()
        {
            Disconnecting?.Invoke();
            RefreshHud = null;
            WorldChanged = null;
            Disconnecting = null;
            EventsPresented = null;
            ReleaseDisplay();
            _box = _sphere = null!;
            ApplicationHost?.Detach(this);
        }

        internal void SaveSlot() => TryAction(() => SaveToFile(SavePath));
        internal void LoadSlot() => TryAction(() => LoadFile(SavePath));
        internal void NewWorld() => TryAction(Restart);

        internal long Impulse(ulong id, NVector value) => Submit(new ApplyImpulse(id, value));
        internal long Remove(ulong id) => Submit(new RemoveBody(id));

        internal void Spawn(ShapeKind shape)
        {
            int lane = (int)(Session.Submitted % 5) - 2;
            Submit(new SpawnBody(shape, new NVector(.45f), new NVector(lane, 4, 0)));
        }

        private void TryAction(Action action)
        {
            try { action(); }
            catch (Exception error) { Feedback = error is ProtocolException protocol ? protocol.Code : error.Message; }
        }
    }
}
