#nullable enable
using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using AiNative.Core;
using AiNative.GridGame;
using AiNative.GridGame.Hosting;
using AiNative.Hosting;
using AiNative.Unity;
using UnityEngine;

namespace AiNative.Examples.GridGame.Play
{
    [DefaultExecutionOrder(100)]
    public sealed partial class GridGameBootstrap : PlaySceneHost<GridCommand, GridGameView>, AiNative.UnityCore.Config.IConfigPreview
#if UNITY_EDITOR
        , ITrialTarget
#endif
    {
        [SerializeField] private Camera boardCamera = null!;
        [SerializeField] private GridBoard board = null!;
        private GridHudModel _hud = null!;
        internal GridUiApplication UiApplication { get; private set; } = null!;
        internal bool UIReady => _hud != null && _hud.Ready;
        internal Exception? UIError => _hud?.Error ?? UiApplication.LastError;
        [SerializeField, Min(0)] private float secondsPerEvent = 0.18f;

        private TickResult<GridGameView>? _active;
        private GridBoard? _display;
        private GridBoardArt? _art;
        private double _start;
        private double? _returnToMenuAt;
        private int? _selected;
        private string _feedback = "";
        internal GridGameModule Module { get; } = new GridGameModule();
        internal GridHost Session { get; private set; } = null!;
        internal JsonElement Configuration { get; private set; }
        internal SequentialPresentationQueue<GridGameView> Frames => Host.Sequential!;
        internal float SecondsPerEvent { get => secondsPerEvent; set => secondsPerEvent = value; }
        internal int? Selected => _selected;

        protected override void ConnectScene()
        {
            // 只在场景绑定时解析应用级依赖。
            UiApplication = FindFirstObjectByType<GridUiApplication>();
            if (UiApplication == null)
            {
                UiApplication = GridUiApplication.Create();
            }
            _hud = new GridHudModel(EndTurn, Restart, this);
            UiApplication.Attach(_hud, "Assets/Art/GridBoardArt", art =>
            {
                _art = art;
                StartMatch();
            });
        }

        private static string ConfigDirectory => Path.Combine(Application.streamingAssetsPath, "Config");
        public string MatchVersion { get; private set; } = "";
        public string NextVersion { get; private set; } = "";

        internal static JsonElement ReadGrid(AiNative.Config.ConfigSet version)
        {
            var tables = new GridSettings.GameConfigs(version);
            var level = tables.Levels.Get("tutorial");
            var rules = tables.Rules.Get(level.RulesId);
            string file = Path.Combine(Application.streamingAssetsPath, "grid.scenario.json");
            JsonElement source = JsonData.Parse(File.ReadAllBytes(file)).GetProperty("configuration");
            JsonElement selected = JsonData.Write(writer =>
            {
                writer.WriteStartObject();
                writer.WriteNumber("width", level.Width);
                writer.WriteNumber("height", level.Height);
                writer.WriteNumber("attackDamage", rules.AttackDamage);
                writer.WriteNumber("actionPointsPerTurn", rules.ActionPointsPerTurn);
                writer.WritePropertyName("units");
                source.GetProperty("units").WriteTo(writer);
                writer.WritePropertyName("obstacles");
                source.GetProperty("obstacles").WriteTo(writer);
                writer.WriteEndObject();
            });
            return new GridGameModule().ReadConfiguration(selected);
        }

        public void ReloadGameConfig() => ReloadGameConfig(ConfigDirectory);

        internal void ReloadGameConfig(string directory)
        {
            NextVersion = UiApplication.Configs.Reload(directory).Plan.Version;
        }

        internal void StartMatch()
        {
            if (_art == null) { return; }
            try
            {
                if (NextVersion.Length != 0 || Directory.Exists(ConfigDirectory))
                {
                    if (NextVersion.Length == 0) { ReloadGameConfig(); }
                    ReplaceMatch(ReadGrid(UiApplication.Configs.Current));
                    MatchVersion = NextVersion;
                }
                else
                {
                    string file = Path.Combine(Application.streamingAssetsPath, "grid.scenario.json");
                    ReplaceMatch(new GameRegistry(Module).ReadScenario(JsonData.Parse(File.ReadAllBytes(file))).Configuration);
                }
            }
            catch (Exception error)
            {
                _feedback = error.Message;
                _hud.ShowFailure(_feedback);
                Debug.LogException(error, this);
            }
        }

        internal void ReplaceMatch(JsonElement config)
        {
            Install(config, () => Module.CreatePlay(config, 42));
            ResetSaveState();
#if UNITY_EDITOR
            BindTrialControls(config);
#endif
        }

#if UNITY_EDITOR
        public TrialControls? TrialControls { get; private set; }

        private void BindTrialControls(JsonElement config)
        {
            TrialControls = new TrialControls(Module, Session, config, TrialEnvironment,
                (game, next) => Install(next, () => (GridHost)game),
                () => JsonData.Require(!SaveBusy && !SaveFailed && !PositionPending &&
                    UiApplication.Player?.UnresolvedCommit == null, "PendingCommands", "$.save"))
            {
                NextConfiguration = () => ReadGrid(UiApplication.Configs.Current)
            };
        }

        private HostEnvironment TrialEnvironment()
        {
            var assemblies = Module.CodeTypes.Select(type => type.Assembly).Concat(new[]
            {
                typeof(GridGameBootstrap).Assembly, typeof(PlayHost<,>).Assembly, typeof(RuntimeState).Assembly,
                typeof(IGameModule).Assembly, typeof(Application).Assembly, typeof(JsonDocument).Assembly
            });
            return new HostEnvironment("Unity Editor " + Application.unityVersion + " / Mono " + Environment.Version,
                Application.platform.ToString(), System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture.ToString(),
                JsonData.Write(writer =>
                {
                    writer.WriteStartObject();
                    foreach (var assembly in assemblies.Distinct())
                    {
                        writer.WriteString(assembly.GetName().Name, JsonData.Hash(File.ReadAllBytes(assembly.Location)));
                    }
                    writer.WriteEndObject();
                }));
        }
#endif

        private void Install(JsonElement config, Func<GridHost> create)
        {
            GridHost? candidate = null;
            GridBoard? staged = null;
            try
            {
                Host.Replace(() =>
                {
                    candidate = create();
                    try
                    {
                        staged = board.Stage(candidate.CaptureObservation().State, boardCamera, _art!);
                        return candidate;
                    }
                    catch
                    {
                        candidate.Dispose();
                        throw;
                    }
                });
            }
            catch
            {
                if (staged != null)
                {
                    staged.Retire();
                }
                if (Host.IsFaulted && Host.Sequential == null)
                {
                    RemoveDisplay();
                    _active = null;
                    Session = null!;
                }
                throw;
            }
            RemoveDisplay();
            _display = staged!;
            _display.gameObject.SetActive(true);
            Session = candidate!;
            UiApplication.ResetBoard();
            Configuration = config;
            _returnToMenuAt = null;
            _selected = null;
            _active = null;
            _feedback = TextKeys.SelectUnit;
            Draw(0);
        }

        private void RemoveDisplay()
        {
            if (_display != null)
            {
                _display.Retire();
                _display = null;
            }
        }

        protected override void DisconnectScene()
        {
            RemoveDisplay();
#if UNITY_EDITOR
            TrialControls = null;
#endif
            _art = null;
            if (_hud != null) { UiApplication.Detach(_hud); }
            _active = null;
            Session = null!;
        }

        protected override void SampleInput()
        {
            if (UiApplication.TakeBoardClick(UIReady && !SaveBusy && Frames.PendingCount == 0, out Vector2 screen)) { HandlePointer(screen); }
        }

        protected override void PresentFrame()
        {
            if (_active == null)
            {
                _active = Frames.BeginNext();
                _start = Time.timeAsDouble;
            }
            float progress = 0;
            if (_active != null && Frames.IsActive(_active))
            {
                double duration = secondsPerEvent * Math.Max(1, _active.Events.Count);
                progress = duration <= 0 ? 1 : Mathf.Clamp01((float)((Time.timeAsDouble - _start) / duration));
                if (progress >= 1)
                {
                    var rejection = _active.Inputs.FirstOrDefault(input => !input.Result.Succeeded);
                    _feedback = rejection?.Result.Error ?? "";
                    Frames.Complete(_active);
                    _active = null;
                }
            }
            Draw(progress);
#if UNITY_EDITOR
            if (TrialControls?.Active != null) { return; }
#endif
            PumpSaveRequests();
            if (Frames.Presented.State.Winner.HasValue)
            {
                _returnToMenuAt ??= Time.unscaledTimeAsDouble + GridUiApplication.ResultDisplaySeconds;
                if (Time.unscaledTimeAsDouble >= _returnToMenuAt.Value && !SaveBusy && !ExitBlocked)
                { ReturnToMenu(); }
            }
        }

        private void Draw(float progress)
        {
            _display!.Fit(Frames.Presented.State, boardCamera);
            _display.Draw(Frames.Presented.State, _selected, _active?.Events, progress);
            _hud.Show(Frames.Presented, _selected, _feedback, Frames.PendingCount == 0);
        }

        internal void HandlePointer(Vector2 screen)
        {
            if (SaveBusy || !UIReady || UiApplication.BlocksPointer(screen) || Frames.PendingCount != 0 || Frames.Presented.State.Winner.HasValue)
            {
                return;
            }
            Vector3 world = boardCamera.ScreenToWorldPoint(screen);
            Vector3 local = board.transform.InverseTransformPoint(world);
            GridPosition cell = new GridPosition(Mathf.FloorToInt(local.x + 0.5f), Mathf.FloorToInt(local.y + 0.5f));
            var view = Frames.Presented.State;
            var input = GridBoardInput.Choose(view, cell, _selected);
            if (input.SelectedUnit.HasValue)
            {
                _selected = input.SelectedUnit;
                _feedback = TextKeys.SelectTarget;
            }
            if (input.Command != null) { Act(input.Command); }
        }

        private void EndTurn()
        {
            if (!SaveBusy && Session != null && Frames.PendingCount == 0 && !Frames.Presented.State.Winner.HasValue)
            {
                Act(new EndTurn(Frames.Presented.State.ActiveSide));
                _selected = null;
            }
        }

        private void Act(GridCommand command)
        {
            long sequence = Submit(command);
            var step = Advance();
#if UNITY_EDITOR || DEVELOPMENT_BUILD || AINATIVE_ACCEPTANCE
            var history = UiApplication.Controls.History;
            if (history != null)
            {
                history.Add(new AiNative.Input.InputRecord { Stage = AiNative.Input.InputStage.Command, Tick = step.Tick,
                    Sequence = sequence, Detail = command.GetType().Name });
                foreach (var result in step.Inputs)
                {
                    if (result.Sequence == sequence)
                    {
                        history.Add(new AiNative.Input.InputRecord { Stage = AiNative.Input.InputStage.Settled,
                            Tick = step.Tick, Sequence = sequence, Flag = result.Result.Succeeded,
                            Request = history.Request, Session = history.Session });
                    }
                }
            }
#endif
        }

        internal long Submit(GridCommand command)
        {
            long sequence = Host.Submit(command);
#if UNITY_EDITOR
            TrialControls?.Active?.Submitted(GridGameModule.EncodePlayCommand(command));
#endif
            return sequence;
        }

        internal TickResult<GridGameView> Advance()
        {
            var frame = Host.AdvanceManual();
#if UNITY_EDITOR
            TrialControls?.Active?.Advanced();
#endif
            return frame;
        }
    }
}
