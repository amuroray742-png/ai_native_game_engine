using System;
using System.Globalization;
using System.Linq;
using AiNative.Save.Storage;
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
    public sealed partial class PlayerSaveMenu : MonoBehaviour
    {
        private ISaveService service;
        private GameSessionView game;
        private Text message;
        private Text reward;
        private Canvas panel;
        private string profile = "player";
#if UNITY_EDITOR
        private SavePoint start;
#endif
        private bool rebuild;
        private Button skipPosition;
        private bool busy;
        private long savedRevision;
        private long generation;
        private LoadCandidate pendingPosition;
        private SavePoint retryPoint;
        private Guid? pendingId;
        private SaveSlot slot;
        private bool requested;
        private bool chosen;
        private SaveStatus lastWrite;
        private SaveRegistry registry;

        public static Action<GameSessionView> Configure(AiNative.UnityCore.Core core)
        {
#if AINATIVE_SAVE_ACCEPTANCE
            var saves = new SaveService("acceptance");
#else
            var saves = new SaveService("game");
#endif
#if UNITY_EDITOR
            const string key = "AiNative.Save.Start.game";
            string[] launch = UnityEditor.SessionState.GetString(key, "").Split('/');
            UnityEditor.SessionState.EraseString(key);
            saves.UseTestStore = launch.Length == 3;
            bool pendingLaunch = saves.UseTestStore;
#endif
            core.RegisterModule(saves);
            return view =>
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
            profile = saves.Current?.Image.ProfileId ?? profile;
            game = view;
            var root = new GameObject("Player save menu", typeof(Canvas), typeof(CanvasScaler), typeof(GraphicRaycaster));
            root.transform.SetParent(transform, false);
            panel = root.GetComponent<Canvas>();
            panel.renderMode = RenderMode.ScreenSpaceOverlay;
            panel.sortingOrder = 10;
            CanvasScaler scaler = root.GetComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = new Vector2(1000, 600);
            AddButton("Save A", 0, () => Save(slot?.Point("a")));
            AddButton(Checkpoint ? "Restart A" : "Load A", 1, () => Load(Manual("a")));
            AddButton("Save B", 2, () => Save(slot?.Point("b")));
            AddButton(Checkpoint ? "Restart B" : "Load B", 3, () => Load(Manual("b")));
            AddButton(Checkpoint ? "Restart" : "Continue", 4, () => Load(service.Current?.ContinuePoint));
            AddButton("Retry", 5, Retry);
            message = Label(root.transform, "Save status", 6, 370);
            if (Basic)
            {
                reward = Label(root.transform, "Upgrade reward", 0, 370);
                reward.rectTransform.anchorMin = reward.rectTransform.anchorMax = new Vector2(0, 0);
                reward.rectTransform.anchoredPosition = new Vector2(12, 48);
                reward.text = "";
            }
            BuildNavigation();
            skipPosition = Navigation("Skip position", 4, () => Run(SkipPosition).Forget(Debug.LogException));
            skipPosition.gameObject.SetActive(false);
            service.SaveRequested += AutoSave;
            service.SaveBeforeExit += SaveBeforeExit;
            service.ExitBlocked += ShowBlocked;
            game.BeforeLeavingLocal = Leave;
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
            if (busy)
            {
                if (choice == null) { message.text = "Saving or loading. Please wait."; }
                return;
            }
            busy = true;
            HideExitActions();
            try
            {
                string text = await action();
                if (this != null && text != null) { message.text = text; }
                if (reward != null)
                {
                    var session = service.Current;
                    var point = new SavePoint("story", "a");
                    reward.text = session != null && session.Image.Blocks.ContainsKey(ScoreProgress.Coins.Key(point))
                        ? "Coins " + session.Read(point, ScoreProgress.Coins) + "    Grants " + session.Read(point, ScoreProgress.Grants)
                        : "";
                }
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

        private Task<string> Open() => OpenProfile(service.UnresolvedProfile ?? profile);

        private async Task<string> OpenProfile(string requestedProfile)
        {
            if (!Basic)
            {
                if (!Rounds.TryGetValue(game.Module.Id, out progress))
                {
                    progress = new SaveModule<byte[]>(game.Module.Id, 1, SaveScope.Point, b => b, b => b, b => b.Length > 0);
                    Rounds.Add(game.Module.Id, progress);
                }
                roundMigration = new MigrationPlan(validate: draft => draft.Has(progress));
                registry = new SaveRegistry(progress);
            }
            else { registry = ScoreProgress.Registry; }
            bool rejectedByRules = false;
            async Task<SaveStatus> PrepareForOpen(ProfileSession session)
            {
                SaveStatus prepared = await PrepareProfile(session);
                rejectedByRules = prepared is SaveStatus.Incompatible or SaveStatus.Invalid;
                return prepared;
            }
            SaveStatus status = await service.OpenAsync(requestedProfile, registry, createIfMissing: requestedProfile == profile && !profile.StartsWith("rescue-", StringComparison.Ordinal), prepare: PrepareForOpen);
            if (this == null) { return "Closed"; }
            if (status != SaveStatus.Success)
            {
#if UNITY_EDITOR
                start = null;
#endif
                if (requestedProfile != profile)
                {
                    if (service.UnresolvedProfile != null) { return "Copy pending. Retry to verify."; }
                    return "Copy unavailable. " + await InspectDamage();
                }
                string reason = status == SaveStatus.Corrupt || rejectedByRules ? await InspectDamage() : status.ToString();
                return "Temporary game. Retry save. " + reason;
            }
            profile = requestedProfile;
            ClearRecovery();
            BeginAdventure();
            if (!Basic) { return status.ToString(); }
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
                ? "Best " + ScoreProgress.Highest(service.Current, new SavePoint("story", "a")) : status.ToString();
        }

        private async Task<SaveStatus> PrepareProfile(ProfileSession session)
        {
            var load = await (Basic ? ScoreProgress.Migration : roundMigration).PrepareProfileAsync(session);
            if (load.Candidate == null || !load.Candidate.Migrated) { return load.Status; }
            return (await Resolve(session, await session.CommitAsync(load.Candidate.Accept()))).Status;
        }

        private void BeginAdventure()
        {
            slot = service.Current?.NewSlot();
            chosen = service.Current != null && service.Current.ListPoints().Count == 0;
            generation = game.LocalGeneration;
            savedRevision = 0;
            pendingPosition = null;
            retryPoint = null;
            lastWrite = SaveStatus.Success;
        }

        private SavePoint Manual(string id)
        {
            if (slot == null) { return null; }
            if (slot.Points.Count > 0) { return slot.Point(id); }
            return service.Current.ListPoints().FirstOrDefault(p => p.Point.Id == id)?.Point;
        }

        private bool Dirty => game.IsLocal && (game.LocalGeneration == generation
            ? game.LocalRevision > savedRevision && (chosen || game.HasLocalInput)
            : game.HasLocalInput);

        private void Update()
        {
            if (game.IsLocal) { rebuild = false; }
            panel.enabled = game.IsLocal || rebuild;
            skipPosition.gameObject.SetActive(!busy && pendingPosition != null && !pendingId.HasValue);
            if (!game.IsLocal) { return; }
            if (generation != game.LocalGeneration) { BeginAdventure(); }
            // 故障局不会恢复到可保存状态。等待新局，避免每帧重试并收起退出按钮。
            if (requested && !busy && game.CanCaptureLocal && pendingPosition == null && retryPoint == null && slot != null)
            {
                requested = false;
                if (Dirty) { Run(() => Save(slot.NextAuto(), true)).Forget(Debug.LogException); }
            }
        }

        private void AutoSave() => requested = true;

        private async Task<string> Save(SavePoint point, bool automatic = false, bool updateContinue = true)
        {
            ProfileSession session = service.Current;
            lastWrite = SaveStatus.Busy;
            if (point == null || session == null || !game.IsLocal) { return "Temporary game. Retry save."; }
            if (pendingPosition != null || pendingId.HasValue) { return "Retry pending save first"; }
            if (retryPoint != null && point.Prefix != retryPoint.Prefix) { return "Retry or discard the failed save"; }
            if (!game.CanCaptureLocal) { requested |= automatic; return "Not ready"; }
            long sessionGeneration = game.LocalGeneration;
            long revision = game.LocalRevision;
            SaveChange change;
            string label;
            if (Basic)
            {
                if (!game.TryCaptureLocal(out var state)) { requested |= automatic; return "Not ready"; }
                int value = state.GetInt32();
                change = ScoreProgress.Capture(session, point, value, updateContinue);
                label = value.ToString(CultureInfo.InvariantCulture);
            }
            else
            {
                var data = game.LocalConfiguration;
                if (!Checkpoint && !game.TryCaptureSnapshot(Identity(), out data)) { requested |= automatic; return "Pending input"; }
                label = Checkpoint ? "level start" : "round";
                change = session.Begin(point).Set(progress, JsonData.CanonicalBytes(data)).Describe(label);
                if (updateContinue) { change.ContinueHere(); }
            }
            Guid changeBaseline = session.Image.CommitId;
            SaveResult result = automatic ? await session.RequestAutoSave(change).Completion : await session.CommitAsync(change);
            result = await Resolve(session, result);
            if (this == null || service.Current != session || game.LocalGeneration != sessionGeneration) { return null; }
            lastWrite = result.Status;
            retryPoint = result.Succeeded ? null : point;
            if (automatic && result.Status == SaveStatus.Conflict && session.Image.CommitId != changeBaseline)
            {
                retryPoint = null;
                requested = true;
            }
            if (result.Succeeded)
            {
                chosen = true;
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
            try
            {
                return await Prepare(session, point, sessionGeneration);
            }
            catch (Exception error) when (this != null && !game.IsLocal)
            {
                rebuild = true;
                Debug.LogException(error);
                return "Load failed. Choose New game to restart.";
            }
            catch (ProtocolException) { return "Incompatible save"; }
            finally { if (this != null) { game.EndLoad(sessionGeneration); } }
        }

        private async Task<string> Prepare(ProfileSession session, SavePoint point, long sessionGeneration, bool confirmLeave = true)
        {
            long revision = game.LocalRevision;
            PreparedLoad result = await (Basic ? ScoreProgress.Migration : roundMigration).PrepareLoadAsync(session, point);
            LoadCandidate candidate = result.Candidate;
            if (candidate == null) { return result.Status.ToString(); }
            if (!await candidate.IsCurrentAsync()) { return "Session changed"; }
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
            // Never ask the player to discard progress until the target can actually be restored.
            bool transferred = false;
            try
            {
                if (confirmLeave && (Dirty || retryPoint != null || pendingPosition != null || pendingId.HasValue))
                {
                    Guid baseline = session.Image.CommitId;
                    if (!await AllowLeave(point)) { return null; }
                    if (this == null || session != service.Current || game.LocalGeneration != sessionGeneration) { return "Session changed"; }
                    if (session.Image.CommitId != baseline)
                    {
                        // The protective save may have raised shared progress. Re-read it exactly once.
                        return await Prepare(session, point, sessionGeneration, false);
                    }
                    if (!await candidate.IsCurrentAsync()) { return "Session changed"; }
                }
                if (this == null || service.Current != session || !candidate.IsCurrent ||
                    sessionGeneration != game.LocalGeneration || revision != game.LocalRevision) { return "Session changed"; }
                transferred = true;
                transferred = game.ReplaceLocal(local);
                if (!transferred) { return "Session changed"; }
            }
            finally { if (!transferred) { local.Dispose(); } }
            generation = game.LocalGeneration;
            savedRevision = 0;
            slot = session.SelectSlot(point.Slot);
            chosen = true;
            pendingPosition = candidate;
            string status = await RecordPosition(session);
            if (status != null) { return status; }
            return "Loaded " + label + (Basic ? "    Best " + candidate.Get(ScoreProgress.Best) : "");
        }

        private async Task<string> SkipPosition()
        {
            var session = service.Current;
            var pending = pendingPosition;
            if (pending == null || pendingId.HasValue || session == null) { return "Retry pending save first"; }
            if (pending.Migrated)
            {
                if (await Ask("Discard uncommitted upgrade and position?", abandonUpgrade: true) != Decision.Discard || this == null)
                { return "Kept pending upgrade"; }
                if (pending != pendingPosition || session != service.Current || !session.DiscardFailed(pending.Point))
                { return "Retry pending save first"; }
            }
            var result = await session.SkipPositionAsync(pending.Point);
            if (this == null || session != service.Current || pendingPosition != pending) { return "Session changed"; }
            if (result != SaveStatus.Success) { return result.ToString(); }
            pendingPosition = null;
            slot = session.NewSlot();
            requested = false;
            return "Kept this game. Continue position unchanged.";
        }

        private async Task<string> RecordPosition(ProfileSession session)
        {
            LoadCandidate candidate = pendingPosition;
            if (candidate == null || !await candidate.IsCurrentAsync()) { return "Position conflict"; }
            if (this == null || session != service.Current || candidate != pendingPosition) { return "Session changed"; }
            var change = candidate.Accept().ContinueHere();
            SaveResult receipt = await Resolve(session, await session.CommitAsync(change));
            if (this == null || session != service.Current || candidate != pendingPosition) { return "Session changed"; }
            if (!receipt.Succeeded) { return "Loaded, continue position pending: " + receipt.Status; }
            pendingPosition = null;
            return null;
        }

        private async Task<SaveResult> Resolve(ProfileSession session, SaveResult result)
        {
            if (result.Status == SaveStatus.OutcomeUnknown)
            {
                result = await session.ResolveCommitAsync(result.CommitId);
            }
            if (this != null && service.Current == session) { pendingId = session.UnresolvedCommit; }
            return result;
        }

        private async Task<string> Retry()
        {
            ProfileSession session = service.Current;
            if (session == null)
            {
                string result = await Open();
                if (this == null || service.Current == null || !Dirty) { return result; }
                requested = false;
                return await Save(slot.NextAuto());
            }
            if (pendingId.HasValue)
            {
                SaveResult resolved = await Resolve(session, await session.ResolveCommitAsync(pendingId.Value));
                if (resolved.Succeeded)
                {
                    pendingPosition = null;
                    retryPoint = null;
                    return "Save confirmed";
                }
                if (pendingId.HasValue) { return resolved.Status.ToString(); }
            }
            if (pendingPosition != null) { return await RecordPosition(session) ?? "Continue position saved"; }
            if (retryPoint != null) { return await Save(retryPoint); }
            return "No pending operation";
        }

        private void OnDestroy()
        {
            if (service == null) { return; }
            service.SaveRequested -= AutoSave;
            service.SaveBeforeExit -= SaveBeforeExit;
            service.ExitBlocked -= ShowBlocked;
            if (game != null) { game.BeforeLeavingLocal = null; }
            choice?.TrySetResult(Decision.Cancel);
        }
    }
}
