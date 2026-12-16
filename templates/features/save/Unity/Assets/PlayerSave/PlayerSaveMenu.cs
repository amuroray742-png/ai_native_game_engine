using System;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using AiNative.Hosting;
using AiNative.Save;
using AiNative.Unity;
using AiNative.UnityCore.Save;
using Cysharp.Threading.Tasks;
using UnityEngine;
using UnityEngine.UI;

namespace GameClient
{
    public sealed class PlayerSaveMenu : MonoBehaviour
    {
        private ISaveService service;
        private GameSessionView game;
        private Text message;
        private Canvas panel;
        private string profile = "player";
#if UNITY_EDITOR
        private SavePoint start;
#endif
        private bool busy;
        private long savedRevision;
        private long generation;
        private SaveChange pendingPosition;
        private Guid? pendingId;
        private static readonly SavePoint A = new SavePoint("story", "a");
        private static readonly SavePoint B = new SavePoint("story", "b");
        private static readonly SavePoint Auto = new SavePoint("story", "auto");

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        private static void Register()
        {
            var saves = new SaveService("game");
#if UNITY_EDITOR
            const string key = "AiNative.Save.Start.game";
            string[] launch = UnityEditor.SessionState.GetString(key, "").Split('/');
            UnityEditor.SessionState.EraseString(key);
            saves.UseTestStore = launch.Length == 3;
            bool pendingLaunch = saves.UseTestStore;
#endif
            GameApplication.Configure += core => core.RegisterModule(saves);
            GameApplication.ViewReady += view =>
            {
                if (view.Module.Id is "click-game" or "relay-run" or "last-stone" or "puck-rush")
                {
                    var menu = view.gameObject.AddComponent<PlayerSaveMenu>();
#if UNITY_EDITOR
                    if (saves.UseTestStore)
                    {
                        menu.profile = SaveId.Check(launch[0]);
                        if (pendingLaunch)
                        {
                            menu.start = new SavePoint(launch[1], launch[2]);
                            pendingLaunch = false;
                        }
                    }
#endif
                    menu.Bind(view, saves);
                }
            };
        }

        private void Bind(GameSessionView view, ISaveService saves)
        {
            service = saves;
            game = view;
            var root = new GameObject("Player save menu", typeof(Canvas), typeof(CanvasScaler), typeof(GraphicRaycaster));
            root.transform.SetParent(transform, false);
            panel = root.GetComponent<Canvas>();
            panel.renderMode = RenderMode.ScreenSpaceOverlay;
            panel.sortingOrder = 10;
            CanvasScaler scaler = root.GetComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = new Vector2(1000, 600);
            AddButton("Save A", 0, () => Save(A));
            AddButton(Checkpoint ? "Restart A" : "Load A", 1, () => Load(A));
            AddButton("Save B", 2, () => Save(B));
            AddButton(Checkpoint ? "Restart B" : "Load B", 3, () => Load(B));
            AddButton(Checkpoint ? "Restart" : "Continue", 4, () => Load(service.Current?.ContinuePoint));
            AddButton("Retry", 5, Retry);
            message = Label(root.transform, "Save status", 6, 370);
            service.SaveRequested += AutoSave;
            Run(Open).Forget(Debug.LogException);
        }

        private Text Label(Transform parent, string title, int index, float width)
        {
            var label = new GameObject(title, typeof(RectTransform), typeof(Text)).GetComponent<Text>();
            label.transform.SetParent(parent, false);
            RectTransform rect = label.rectTransform;
            rect.anchorMin = rect.anchorMax = rect.pivot = new Vector2(0, 1);
            rect.anchoredPosition = new Vector2(12 + 100 * index, -10);
            rect.sizeDelta = new Vector2(width, 38);
            label.font = Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf");
            label.fontSize = 17;
            label.text = title;
            label.alignment = TextAnchor.MiddleCenter;
            return label;
        }

        private void AddButton(string title, int index, Func<Task<string>> action)
        {
            Text label = Label(panel.transform, title, index, 96);
            Button button = label.gameObject.AddComponent<Button>();
            button.targetGraphic = label;
            button.onClick.AddListener(() => Run(action).Forget(Debug.LogException));
        }

        private async UniTask Run(Func<Task<string>> action)
        {
            if (busy) { return; }
            busy = true;
            try
            {
                string text = await action();
                if (this != null) { message.text = text; }
            }
            finally { busy = false; }
        }

        private bool Basic => game.Module.Id == "click-game";
        private bool Checkpoint => game.Module.NativeLibraries.Count != 0;
        private static readonly System.Collections.Generic.Dictionary<string, SaveModule<byte[]>> Rounds =
            new System.Collections.Generic.Dictionary<string, SaveModule<byte[]>>();
        private SaveModule<byte[]> progress;
        private MigrationPlan roundMigration;

        private HostEnvironment Identity()
        {
            return new HostEnvironment(Application.unityVersion, Application.platform.ToString(),
                System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture.ToString(), JsonData.Write(w =>
                {
                    w.WriteStartObject();
#if UNITY_EDITOR
                    var types = new System.Collections.Generic.HashSet<Type>(game.Module.CodeTypes)
                    {
                        typeof(IGameModule), typeof(GameSessionView), typeof(AiNative.Core.RuntimeState),
                        typeof(System.Text.Json.JsonDocument)
                    };
                    foreach (Type type in types)
                    {
                        w.WriteString(type.FullName, JsonData.Hash(File.ReadAllBytes(type.Assembly.Location)));
                    }
#else
                    w.WriteString("player", JsonData.Hash(Encoding.UTF8.GetBytes(Application.buildGUID)));
#endif
                    w.WriteEndObject();
                }));
        }

        private async Task<string> Open()
        {
            if (!Basic)
            {
                if (!Rounds.TryGetValue(game.Module.Id, out progress))
                {
                    progress = new SaveModule<byte[]>(game.Module.Id, 1, SaveScope.Point, b => b, b => b, b => b.Length > 0);
                    Rounds.Add(game.Module.Id, progress);
                }
                roundMigration = new MigrationPlan(validate: draft => draft.Has(progress));
                return (await service.OpenAsync("player", new SaveRegistry(progress))).ToString();
            }
            SaveStatus status = await service.OpenAsync(profile, ScoreProgress.Registry);
#if UNITY_EDITOR
            if (start != null && status == SaveStatus.Success)
            {
                // A multiplayer host retains its menu until the user chooses Single.
                while (this != null && !game.IsLocal) { await UniTask.Yield(); }
                if (this == null) { return "Closed"; }
                SavePoint point = start;
                start = null;
                return await Load(point);
            }
#endif
            return status == SaveStatus.Success && service.Current != null
                ? "Best " + ScoreProgress.Highest(service.Current, A) : status.ToString();
        }

        private void Update()
        {
            panel.enabled = game.IsLocal;
            if (generation != game.LocalGeneration)
            {
                generation = game.LocalGeneration;
                savedRevision = 0;
                pendingPosition = null;
            }
        }
        private void AutoSave()
        {
            if (game.IsLocal && generation == game.LocalGeneration && game.LocalRevision > savedRevision && !busy) { Run(() => Save(Auto)).Forget(Debug.LogException); }
        }

        private async Task<string> Save(SavePoint point)
        {
            ProfileSession session = service.Current;
            if (session == null || !game.IsLocal) { return "Not ready"; }
            long sessionGeneration = game.LocalGeneration;
            long revision = game.LocalRevision;
            SaveChange change;
            string label;
            if (Basic)
            {
                if (!game.TryCaptureLocal(out var state)) { return "Not ready"; }
                int value = state.GetInt32();
                change = ScoreProgress.Capture(session, point, value);
                label = value.ToString(CultureInfo.InvariantCulture);
            }
            else
            {
                var data = game.LocalConfiguration;
                if (!Checkpoint && !game.TryCaptureSnapshot(Identity(), out data)) { return "Pending input"; }
                label = Checkpoint ? "level start" : "round";
                change = session.Begin(point).Set(progress, JsonData.CanonicalBytes(data)).Describe(label).ContinueHere();
            }
            SaveResult result = point == Auto ? await session.RequestAutoSave(change).Completion : await session.CommitAsync(change);
            result = await Resolve(session, result);
            if (this == null || game.LocalGeneration != sessionGeneration) { return "Session changed"; }
            if (result.Succeeded)
            {
                savedRevision = revision;
                pendingPosition = null;
            }
            if (!result.Succeeded) { return result.Status.ToString(); }
            return "Saved " + label + (Basic ? "    Best " + ScoreProgress.Highest(session, point) : "");
        }

        private async Task<string> Load(SavePoint point)
        {
            ProfileSession session = service.Current;
            if (session == null || point == null || !game.IsLocal) { return "No save"; }
            long sessionGeneration = game.LocalGeneration;
            if (!game.TryPauseForLoad()) { return "Pending input"; }
            try { return await Prepare(session, point, sessionGeneration); }
            catch (ProtocolException) { return "Incompatible save"; }
            finally { if (this != null) { game.EndLoad(sessionGeneration); } }
        }

        private async Task<string> Prepare(ProfileSession session, SavePoint point, long sessionGeneration)
        {
            long revision = game.LocalRevision;
            PreparedLoad result = await (Basic ? ScoreProgress.Migration : roundMigration).PrepareLoadAsync(session, point);
            LoadCandidate candidate = result.Candidate;
            if (candidate == null) { return result.Status.ToString(); }
            if (this == null || service.Current != session || !game.IsLocal || !candidate.IsCurrent ||
                sessionGeneration != game.LocalGeneration || revision != game.LocalRevision) { return "Session changed"; }
            string label;
            IHostedGame local;
            if (Basic)
            {
                int score = candidate.Get(ScoreProgress.Score);
                label = score.ToString(CultureInfo.InvariantCulture);
                var config = JsonData.Write(w =>
                {
                    w.WriteStartObject();
                    w.WriteNumber("initialScore", score);
                    w.WriteEndObject();
                });
                local = game.Module.Create(config, 0);
            }
            else
            {
                var data = JsonData.Parse(candidate.Get(progress));
                label = Checkpoint ? "level start" : "round";
                if (Checkpoint)
                {
                    if (JsonData.Hash(data) != JsonData.Hash(game.LocalConfiguration)) { return "Level changed"; }
                    local = game.Module.Create(game.LocalConfiguration, 0);
                }
                else
                {
                    SnapshotData snapshot = StateCodec.Read(data, new GameRegistry(game.Module));
                    if (JsonData.Hash(snapshot.Configuration) != JsonData.Hash(game.LocalConfiguration)) { return "Level changed"; }
                    local = StateCodec.Restore(snapshot, Identity());
                }
            }
            if (!game.ReplaceLocal(local))
            {
                local.Dispose();
                return "Session changed";
            }
            generation = game.LocalGeneration;
            savedRevision = 0;
            pendingPosition = candidate.Accept().Describe(label).ContinueHere();
            SaveResult receipt = await Resolve(session, await session.CommitAsync(pendingPosition));
            if (!receipt.Succeeded && candidate.IsCurrent)
            {
                pendingPosition = candidate.Accept().Describe(label).ContinueHere();
            }
            else { pendingPosition = null; }
            return receipt.Succeeded ? "Loaded " + label + (Basic ? "    Best " + candidate.Get(ScoreProgress.Best) : "")
                : "Loaded, continue position pending: " + receipt.Status;
        }

        private async Task<SaveResult> Resolve(ProfileSession session, SaveResult result)
        {
            if (result.Status == SaveStatus.OutcomeUnknown)
            {
                result = await session.ResolveCommitAsync(result.CommitId);
            }
            pendingId = session.UnresolvedCommit;
            return result;
        }

        private async Task<string> Retry()
        {
            ProfileSession session = service.Current;
            if (session == null) { return await Open(); }
            if (pendingId.HasValue)
            {
                SaveResult resolved = await Resolve(session, await session.ResolveCommitAsync(pendingId.Value));
                if (resolved.Succeeded) { pendingPosition = null; }
                return resolved.Status.ToString();
            }
            if (pendingPosition == null) { return "No pending operation"; }
            SaveResult result = await Resolve(session, await session.CommitAsync(pendingPosition));
            pendingPosition = null;
            return result.Status.ToString();
        }

        private void OnDestroy()
        {
            if (service != null) { service.SaveRequested -= AutoSave; }
        }
    }
}
