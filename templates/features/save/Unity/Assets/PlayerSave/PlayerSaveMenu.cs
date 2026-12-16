using System;
using System.Globalization;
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
            GameApplication.Configure += core => core.RegisterModule(saves);
            GameApplication.ViewReady += view =>
            {
                if (view.Module.Id == "click-game")
                {
                    view.gameObject.AddComponent<PlayerSaveMenu>().Bind(view, saves);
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
            AddButton("Load A", 1, () => Load(A));
            AddButton("Save B", 2, () => Save(B));
            AddButton("Load B", 3, () => Load(B));
            AddButton("Continue", 4, () => Load(service.Current?.ContinuePoint));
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

        private async Task<string> Open()
        {
            SaveStatus status = await service.OpenAsync("player", ScoreProgress.Registry);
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
            if (session == null || !game.TryCaptureLocal(out var state)) { return "Not ready"; }
            long sessionGeneration = game.LocalGeneration;
            long revision = game.LocalRevision;
            int value = state.GetInt32();
            SaveChange change = ScoreProgress.Capture(session, point, value);
            SaveResult result = point == Auto ? await session.RequestAutoSave(change).Completion : await session.CommitAsync(change);
            result = await Resolve(session, result);
            if (this == null || game.LocalGeneration != sessionGeneration) { return "Session changed"; }
            if (result.Succeeded)
            {
                savedRevision = revision;
                pendingPosition = null;
            }
            return result.Succeeded ? "Saved " + value + "    Best " + ScoreProgress.Highest(session, point) : result.Status.ToString();
        }

        private async Task<string> Load(SavePoint point)
        {
            ProfileSession session = service.Current;
            if (session == null || point == null || !game.IsLocal) { return "No save"; }
            long sessionGeneration = game.LocalGeneration;
            long revision = game.LocalRevision;
            PreparedLoad result = await ScoreProgress.Migration.PrepareLoadAsync(session, point);
            LoadCandidate candidate = result.Candidate;
            if (candidate == null) { return result.Status.ToString(); }
            if (this == null || service.Current != session || !game.IsLocal || !candidate.IsCurrent ||
                sessionGeneration != game.LocalGeneration || revision != game.LocalRevision) { return "Session changed"; }
            int score = candidate.Get(ScoreProgress.Score);
            var config = JsonData.Write(w =>
            {
                w.WriteStartObject();
                w.WriteNumber("initialScore", score);
                w.WriteEndObject();
            });
            IHostedGame local = game.Module.Create(config, 0);
            if (!game.ReplaceLocal(local))
            {
                local.Dispose();
                return "Session changed";
            }
            generation = game.LocalGeneration;
            savedRevision = 0;
            pendingPosition = candidate.Accept().Describe(score.ToString(CultureInfo.InvariantCulture)).ContinueHere();
            SaveResult receipt = await Resolve(session, await session.CommitAsync(pendingPosition));
            if (!receipt.Succeeded && candidate.IsCurrent)
            {
                pendingPosition = candidate.Accept().Describe(score.ToString(CultureInfo.InvariantCulture)).ContinueHere();
            }
            else { pendingPosition = null; }
            return receipt.Succeeded ? "Loaded " + score + "    Best " + candidate.Get(ScoreProgress.Best)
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
