using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using AiNative.Hosting;
using AiNative.Save;
using AiNative.Save.Storage;
using Cysharp.Threading.Tasks;
using UnityEngine;
using UnityEngine.UI;

namespace GameClient
{
    public sealed partial class PlayerSaveMenu
    {
        private enum Decision { Cancel, Save, Discard }
        private TaskCompletionSource<Decision> choice;
        private readonly List<GameObject> actions = new List<GameObject>();
        private Button previous;
        private Button loadSelected;
        private Button confirm;
        private Button cancelExit;
        private IReadOnlyList<RecoveryOption> recovery;
        private ProfileSummary[] copies = Array.Empty<ProfileSummary>();
        private int index;

        private Button Navigation(string text, int column, Action click)
        {
            Text label = Label(panel.transform, text, column, 133);
            label.rectTransform.anchoredPosition = new Vector2(12 + column * 137, -52);
            var button = label.gameObject.AddComponent<Button>();
            button.targetGraphic = label;
            button.onClick.AddListener(() => click());
            return button;
        }

        private void BuildNavigation()
        {
            Navigation("New game", 0, () => game.StartLocal());
            previous = Navigation("Browse saves", 1, () => Run(Browse).Forget(Debug.LogException));
            loadSelected = Navigation("Load selected", 2, () => Run(Selected).Forget(Debug.LogException));
            loadSelected.gameObject.SetActive(false);
            foreach (Decision option in Enum.GetValues(typeof(Decision)))
            {
                var button = Navigation(option == Decision.Save ? "Save changes" : option.ToString(),
                    3 + (int)option, () => choice?.TrySetResult(option));
                actions.Add(button.gameObject);
                button.gameObject.SetActive(false);
            }
            confirm = Navigation("Discard & quit", 6, () => service.DiscardAndQuit());
            cancelExit = Navigation("Cancel exit", 5, () =>
            {
                HideExitActions();
                message.text = "Kept current game";
            });
            HideExitActions();
        }

        private void HideExitActions()
        {
            cancelExit.gameObject.SetActive(false);
            confirm.gameObject.SetActive(false);
        }

        private async Task<string> InspectDamage()
        {
            var verified = new List<RecoveryOption>();
            foreach (var option in await service.InspectRecoveryAsync(profile))
            {
                if (!option.Empty &&
                    await option.PreviewAsync(registry, Basic ? ScoreProgress.Migration : roundMigration) == SaveStatus.Success &&
                    this != null && (Basic || CanRestoreRounds(option)))
                { verified.Add(option); }
            }
            // Rescued saves remain selectable after restarting with the original still damaged.
            string prefix = FileSaveStore.RescuePrefix(profile);
            copies = (await service.ListProfilesAsync()).Where(p => p.Id.StartsWith(prefix, StringComparison.Ordinal) &&
                p.Id != profile && p.Status == SaveStatus.Success).ToArray();
            index = 0;
            recovery = verified;
            if (this == null) { return null; }
            previous.GetComponent<Text>().text = "Backups";
            loadSelected.GetComponent<Text>().text = "Restore";
            loadSelected.gameObject.SetActive(false);
            return await Browse();
        }

        private bool CanRestoreRounds(RecoveryOption option)
        {
            try
            {
                foreach (string id in option.Points)
                {
                    var data = JsonData.Parse(option.Image.Blocks["points/" + id + "/" + progress.Id].CopyBytes());
                    var config = game.LocalConfiguration;
                    if (Checkpoint)
                    {
                        if (JsonData.Hash(data) != JsonData.Hash(config)) { return false; }
                        using var round = game.Module.Create(config, 0);
                    }
                    else
                    {
                        var snapshot = StateCodec.Read(data, new GameRegistry(game.Module));
                        if (JsonData.Hash(snapshot.Configuration) != JsonData.Hash(config)) { return false; }
                        using var round = StateCodec.Restore(snapshot, Identity());
                    }
                }
                return true;
            }
            catch (Exception error) when (error is ProtocolException or ArgumentException or System.Text.Json.JsonException or InvalidOperationException)
            { return false; }
        }

        private Task<string> Browse()
        {
            if (recovery != null)
            {
                int total = recovery.Count + copies.Length;
                if (total == 0) { return Task.FromResult("No verified backup"); }
                index = index % total;
                loadSelected.gameObject.SetActive(true);
                if (index < copies.Length)
                {
                    var copy = copies[index++];
                    loadSelected.GetComponent<Text>().text = "Open copy";
                    return Task.FromResult("Copy " + copy.Id.Substring(copy.Id.Length - 8) + " • " + copy.Points.Count + " saves");
                }
                var item = recovery[index - copies.Length];
                index++;
                loadSelected.GetComponent<Text>().text = item.CopyOnly ? "Rescue copy" : "Restore";
                if (item.CopyOnly)
                { return Task.FromResult(Revision(item) + " • copy only • excludes recycle bin"); }
                return Task.FromResult(Revision(item) + (item.Independent ? " backup" : "") +
                    " • " + string.Join(", ", item.Points) + " • " + string.Join(", ", item.Shared.Concat(item.Preferences)));
            }
            var points = service.Current?.ListPoints();
            if (points == null || points.Count == 0) { return Task.FromResult("No saves"); }
            index %= points.Count;
            var summary = points[index++];
            selected = summary.Point;
            loadSelected.gameObject.SetActive(true);
            string time = summary.UpdatedUtc?.ToLocalTime().ToString("MM-dd HH:mm") ?? "legacy";
            return Task.FromResult(index + "/" + points.Count + "   " + time + "   " + selected.Id + "   " + (summary.HasText ? summary.Text : "No summary"));
        }

        private SavePoint selected;
        private async Task<string> Selected()
        {
            if (service.UnresolvedProfile != null) { return "Retry pending recovery first"; }
            if (recovery == null) { return await Load(selected); }
            if (index <= copies.Length)
            {
                string destination = copies[index - 1].Id;
                if (!destination.StartsWith(FileSaveStore.RescuePrefix(profile), StringComparison.Ordinal)) { return "Wrong profile"; }
                return await OpenProfile(destination);
            }
            var target = recovery[index - 1 - copies.Length];
            if (target.CopyOnly) { return await Rescue(target); }
            Decision result = await Ask("Replace ALL progress with " + Revision(target) + "?", true);
            if (result != Decision.Save || this == null) { return "Restore cancelled"; }
            SaveResult restored = await service.RestoreConfirmedAsync(target, registry, Basic ? ScoreProgress.Migration : roundMigration);
            if (!restored.Succeeded) { return restored.Status.ToString(); }
            ClearRecovery();
            return await Open();
        }

        private static string Revision(RecoveryOption target) =>
            "Rev " + target.Image.Revision + " • " + target.Image.CommitId.ToString("N").Substring(0, 8);

        private async Task<string> Rescue(RecoveryOption target)
        {
            const int pageSize = 5;
            var details = Label(panel.transform, "Excluded entries", 0, 970);
            details.rectTransform.anchoredPosition = new Vector2(12, -100);
            details.rectTransform.sizeDelta = new Vector2(970, 320);
            details.supportRichText = false;
            try
            {
                for (int offset = 0; offset < target.OmittedKeys.Count; offset += pageSize)
                {
                    bool last = offset + pageSize >= target.OmittedKeys.Count;
                    details.text = "The original stays unchanged. The copy excludes these recycle bin entries.\n" +
                        string.Join("\n", target.OmittedKeys.Skip(offset).Take(pageSize));
                    if (await Ask("Copy " + Revision(target) + " without recycle bin?", true,
                        confirmText: last ? "Create copy" : "Next page") != Decision.Save || this == null)
                    { return "Copy cancelled"; }
                }
            }
            finally { if (details != null) { Destroy(details.gameObject); } }
            string destination = FileSaveStore.RescuePrefix(profile) + Guid.NewGuid().ToString("N");
            var result = await service.RescueConfirmedAsync(target, destination, registry, Basic ? ScoreProgress.Migration : roundMigration);
            if (this == null || (!result.Succeeded && result.Status != SaveStatus.OutcomeUnknown)) { return result.Status.ToString(); }
            return await OpenProfile(destination);
        }

        private void ClearRecovery()
        {
            recovery = null;
            index = 0;
            previous.GetComponent<Text>().text = "Browse saves";
            loadSelected.GetComponent<Text>().text = "Load selected";
            loadSelected.gameObject.SetActive(false);
        }

        private async Task<Decision> Ask(string text, bool restore = false, bool abandonUpgrade = false, string confirmText = "Confirm restore")
        {
            message.text = text;
            choice = new TaskCompletionSource<Decision>(TaskCreationOptions.RunContinuationsAsynchronously);
            actions[(int)Decision.Save].GetComponent<Text>().text = restore ? confirmText : "Save changes";
            for (int i = 0; i < actions.Count; i++)
            {
                actions[i].SetActive((!restore || i != (int)Decision.Discard) && (!abandonUpgrade || i != (int)Decision.Save));
            }
            Decision decision = await choice.Task;
            choice = null;
            if (this != null)
            {
                foreach (var action in actions) { action.SetActive(false); }
            }
            return decision;
        }

        private async Task<bool> AllowLeave(SavePoint target = null)
        {
            if (service.UnresolvedProfile != null || pendingPosition != null || pendingId.HasValue)
            {
                message.text = "Retry pending save first";
                return false;
            }
            if (!game.LocalFaulted && !Dirty && retryPoint == null) { return true; }
            Decision result = game.LocalFaulted
                ? await Ask("Session failed. Discard progress?", abandonUpgrade: true)
                : await Ask("Unsaved progress");
            if (this == null) { return false; }
            if (result == Decision.Cancel) { message.text = "Kept current game"; return false; }
            if (result == Decision.Discard)
            {
                if (retryPoint != null && !service.Current.DiscardFailed(retryPoint))
                {
                    message.text = "Save still pending";
                    return false;
                }
                retryPoint = null;
                return true;
            }
            if (slot == null)
            {
                string status = await Retry();
                if (this == null) { return false; }
                message.text = status;
                return service.Current != null && !Dirty && lastWrite == SaveStatus.Success;
            }
            if (target != null && retryPoint?.Prefix == target.Prefix)
            {
                message.text = "Retry would replace the selected save. Cancelled.";
                return false;
            }
            string receipt = await Save(retryPoint ?? slot.NextAuto(protect: target, preserveContinue: target != null),
                updateContinue: target == null);
            if (this == null) { return false; }
            message.text = receipt;
            return lastWrite == SaveStatus.Success;
        }

        private void Leave(Action leave)
        {
            Run(async () =>
            {
                long owner = game.LocalGeneration;
                if (!game.LocalFaulted && !game.TryPauseForLoad()) { return "Pending input"; }
                try
                {
                    if (await AllowLeave() && this != null && owner == game.LocalGeneration)
                    {
                        leave();
                        requested = false;
                        if (game.IsLocal) { BeginAdventure(); chosen = true; }
                        return service.Current == null ? "Temporary game. Retry save." : "New adventure";
                    }
                    return null;
                }
                finally { if (this != null) { game.EndLoad(owner); } }
            }).Forget(Debug.LogException);
        }

        private void ShowBlocked(SaveStatus status)
        {
            if (busy) { return; }
            message.text = "Exit paused. Retry: " + status;
            cancelExit.gameObject.SetActive(true);
            confirm.gameObject.SetActive(status != SaveStatus.OutcomeUnknown && !pendingId.HasValue);
        }

        private async Task<SaveStatus> SaveBeforeExit()
        {
            while (busy && this != null && choice == null) { await UniTask.Yield(); }
            if (this == null || game == null || !game.IsLocal) { return SaveStatus.Success; }
            if (busy) { return SaveStatus.Busy; }
            busy = true;
            long owner = game.LocalGeneration;
            try
            {
                if (pendingId.HasValue || pendingPosition != null)
                {
                    await Retry();
                    if (pendingId.HasValue) { return SaveStatus.OutcomeUnknown; }
                    if (pendingPosition != null) { return SaveStatus.Busy; }
                }
                if (!game.TryPauseForLoad()) { return SaveStatus.Busy; }
                if (!Dirty && retryPoint == null) { return SaveStatus.Success; }
                if (slot == null) { return SaveStatus.Unavailable; }
                await Save(retryPoint ?? slot.NextAuto());
                return lastWrite;
            }
            finally
            {
                busy = false;
                if (this != null) { game.EndLoad(owner); }
            }
        }
    }
}
