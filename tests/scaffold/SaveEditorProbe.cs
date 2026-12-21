using System;
using System.Collections;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using AiNative.Save;
using AiNative.Save.Storage;
using AiNative.UnityCore.Save;
using AiNative.Save.Tools;
using GameClient;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.TestTools;
using UnityEngine.UI;

public sealed class SaveEditorProbe
{
    [Test]
    public async Task MissingRecoveryDirectoryCannotUnlockExit()
    {
        string root = Path.Combine(Application.persistentDataPath, "saves-test", "probe-" + Guid.NewGuid().ToString("N"));
        var service = new SaveService("probe-" + Guid.NewGuid().ToString("N")) { UseTestStore = true };
        await service.Initialize(null, default);
        try
        {
            bool interrupt = false;
            var files = new FileSaveStore(root, stage =>
            {
                if (interrupt && stage == PublishStage.BothHeadsInstalled) { throw new IOException(); }
            });
            // Swap only the isolated probe's store to simulate a temporarily unavailable volume.
            var field = typeof(SaveService).GetField("_store", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            field.SetValue(service, files);
            var registry = ScoreProgress.Registry;
            var session = (await ProfileSession.CreateProfileAsync(files, registry, "player")).Session;
            var point = new SavePoint("story", "a");
            Assert.IsTrue((await session.CommitAsync(ScoreProgress.Capture(session, point, 7))).Succeeded);
            var saved = session.Image.CommitId;
            Assert.IsTrue((await session.CommitAsync(ScoreProgress.Capture(session, point, 12))).Succeeded);
            interrupt = true;
            var option = files.InspectRecovery("player").Single(o => o.Image.CommitId == saved);
            var result = await service.RestoreConfirmedAsync(option, registry, ScoreProgress.Migration);
            Assert.AreEqual(SaveStatus.OutcomeUnknown, result.Status);
            field.SetValue(service, new FileSaveStore(root + "-missing"));
            Assert.AreEqual(SaveStatus.OutcomeUnknown, await service.OpenAsync("player", registry));
            Assert.AreEqual(SaveStatus.OutcomeUnknown, await service.FlushBeforeExitAsync());
            Assert.IsFalse(Directory.Exists(root + "-missing"));
            field.SetValue(service, files);
            Assert.AreEqual(SaveStatus.Success, await service.OpenAsync("player", registry));
            Assert.AreEqual(7, service.Current.Read(point, ScoreProgress.Score));
            Assert.AreEqual(SaveStatus.Success, await service.FlushBeforeExitAsync());
        }
        finally { service.Shut(null); }
    }

    [Test]
    public async Task FailedOpenStillConsultsExitOwner()
    {
        var service = new SaveService("probe-" + Guid.NewGuid().ToString("N")) { UseTestStore = true };
        await service.Initialize(null, default);
        try
        {
            Assert.AreEqual(SaveStatus.Incompatible, await service.OpenAsync("player", new SaveRegistry(), validate: _ => false));
            Assert.IsNull(service.Current);
            Assert.AreEqual(SaveStatus.Success, await service.FlushBeforeExitAsync());
            int attempts = 0;
            service.SaveBeforeExit += () => { attempts++; return Task.FromResult(SaveStatus.Unavailable); };
            Assert.AreEqual(SaveStatus.Unavailable, await service.FlushBeforeExitAsync());
            Assert.AreEqual(1, attempts);
            var registry = new SaveRegistry();
            Assert.AreEqual(SaveStatus.OutcomeUnknown, await service.OpenAsync("player", registry,
                prepare: _ => Task.FromResult(SaveStatus.OutcomeUnknown)));
            Assert.AreEqual(SaveStatus.OutcomeUnknown, await service.FlushBeforeExitAsync());
            Assert.AreEqual(SaveStatus.OutcomeUnknown, await service.OpenAsync("other", registry));
            Assert.AreEqual(SaveStatus.Success, await service.OpenAsync("player", registry));
            Assert.AreEqual(SaveStatus.Unavailable, await service.FlushBeforeExitAsync());
        }
        finally { service.Shut(null); }
    }

    [UnityTest]
    public IEnumerator PlayWhileLockedAndRecover()
    {
        const string key = "AiNative.Save.Start.game";
        var enabled = EditorSettings.enterPlayModeOptionsEnabled;
        var options = EditorSettings.enterPlayModeOptions;
        try
        {
            EditorSettings.enterPlayModeOptionsEnabled = true;
            EditorSettings.enterPlayModeOptions = EnterPlayModeOptions.DisableDomainReload;
            EditorSceneManager.OpenScene("Assets/Scenes/Main.unity");
            string id = Guid.NewGuid().ToString("N");
            string root = Path.Combine(Application.persistentDataPath, "saves-test", "game");
            var store = new FileSaveStore(root);
            var console = new SaveConsole(store, new ScoreRecipe());
            string request = "{\"op\":\"construct\",\"profile\":\"" + id + "\",\"slot\":\"story\",\"point\":\"a\",\"field\":\"score\",\"value\":23}";
            StringAssert.Contains("\"ok\":true", console.ExecuteAsync(request).GetAwaiter().GetResult());
            SessionState.SetString(key, id + "/story/a");
            using (File.Open(Path.Combine(root, "profile-" + id, "lease"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                yield return new EnterPlayMode();
                yield return WaitForStatus("Temporary game");
                var saves = AiNative.UnityCore.Core.Inst.GetModule<ISaveService>();
                Assert.IsNull(saves.Current);
                Click("Add point");
                Task<SaveStatus> exit = saves.FlushBeforeExitAsync();
                while (!exit.IsCompleted) { yield return null; }
                Assert.AreEqual(SaveStatus.Unavailable, exit.Result);
                Click("New game");
                yield return WaitForStatus("Unsaved progress");
                Click("Cancel");
                yield return WaitForStatus("Kept current game");
                Assert.AreEqual("1", GameObject.Find("Score").GetComponent<Text>().text);
                Click("New game");
                yield return WaitForStatus("Unsaved progress");
                Click("Discard");
                yield return WaitForStatus("Temporary game");
                Assert.AreEqual("0", GameObject.Find("Score").GetComponent<Text>().text);
                Click("Add point");
            }
            Click("Retry");
            yield return WaitForStatus("Saved 1");
            Click("Add point");
            var service = AiNative.UnityCore.Core.Inst.GetModule<ISaveService>();
            var gate = new TaskCompletionSource<SaveStatus>();
            var opening = service.OpenAsync(id, new ScoreRecipe().Registry, prepare: _ => gate.Task);
            Assert.IsFalse(opening.IsCompleted);
            GameObject.Find("Player saves").SendMessage("OnApplicationFocus", false);
            yield return null;
            gate.SetResult(SaveStatus.Success);
            while (!opening.IsCompleted) { yield return null; }
            Assert.AreEqual(SaveStatus.Success, opening.Result);
            yield return WaitForStatus("Saved 2");
            var points = store.ListProfilesAsync().GetAwaiter().GetResult().Single(p => p.Id == id).Points;
            Assert.AreEqual("23", points.Single(p => p.Point.Id == "a").Text);
            Assert.IsTrue(points.Any(p => p.Text == "1"));
            Assert.IsTrue(points.Any(p => p.Text == "2"));
            yield return new ExitPlayMode();
        }
        finally
        {
            SessionState.EraseString(key);
            EditorSettings.enterPlayModeOptions = options;
            EditorSettings.enterPlayModeOptionsEnabled = enabled;
        }
    }

    private static void Click(string name) => GameObject.Find(name).GetComponent<Button>().onClick.Invoke();

    private static IEnumerator WaitForStatus(string expected)
    {
        double deadline = EditorApplication.timeSinceStartup + 15;
        string actual = "";
        while (EditorApplication.timeSinceStartup < deadline)
        {
            var label = GameObject.Find("Save status");
            if (label != null) { actual = label.GetComponent<Text>().text; }
            if (actual.StartsWith(expected)) { yield break; }
            yield return null;
        }
        Assert.Fail("Expected " + expected + ", got " + actual);
    }

    [UnityTest]
    public IEnumerator LaunchWithReload() => Launch(false);

    [UnityTest]
    public IEnumerator LaunchWithoutReload() => Launch(true);

    private static IEnumerator Launch(bool disable)
    {
        const string key = "AiNative.Save.Start.game";
        var enabled = EditorSettings.enterPlayModeOptionsEnabled;
        var options = EditorSettings.enterPlayModeOptions;
        try
        {
            EditorSettings.enterPlayModeOptionsEnabled = true;
            EditorSettings.enterPlayModeOptions = disable ? EnterPlayModeOptions.DisableDomainReload : EnterPlayModeOptions.None;
            EditorSceneManager.OpenScene("Assets/Scenes/Main.unity");
            var store = new FileSaveStore(Path.Combine(Application.persistentDataPath, "saves-test", "game"));
            var commands = new SaveConsole(store, new ScoreRecipe());
            string id = Guid.NewGuid().ToString("N");
            string request = "{\"op\":\"construct\",\"profile\":\"" + id + "\",\"slot\":\"story\",\"point\":\"a\",\"field\":\"score\",\"value\":23}";
            string response = commands.ExecuteAsync(request).GetAwaiter().GetResult();
            StringAssert.Contains("\"ok\":true", response);
            SessionState.SetString(key, id + "/story/a");
            SessionState.SetString(key + ".probe", id);
            yield return new EnterPlayMode();
            double deadline = EditorApplication.timeSinceStartup + 25;
            while (EditorApplication.timeSinceStartup < deadline)
            {
                GameObject score = GameObject.Find("Score");
                if (score != null && score.GetComponent<Text>().text == "23") { break; }
                yield return null;
            }
            Assert.AreEqual("23", GameObject.Find("Score").GetComponent<Text>().text);
            var status = GameObject.Find("Save status").GetComponent<Text>();
            while (!status.text.StartsWith("Loaded ") && EditorApplication.timeSinceStartup < deadline) { yield return null; }
            GameObject.Find("Add point").GetComponent<Button>().onClick.Invoke();
            GameObject.Find("Load A").GetComponent<Button>().onClick.Invoke();
            while (status.text != "Unsaved progress" && EditorApplication.timeSinceStartup < deadline) { yield return null; }
            Assert.AreEqual("Unsaved progress", status.text);
            GameObject.Find("Cancel").GetComponent<Button>().onClick.Invoke();
            while (status.text != "Kept current game" && EditorApplication.timeSinceStartup < deadline) { yield return null; }
            Assert.AreEqual("24", GameObject.Find("Score").GetComponent<Text>().text);
            GameObject.Find("Load A").GetComponent<Button>().onClick.Invoke();
            while (status.text != "Unsaved progress" && EditorApplication.timeSinceStartup < deadline) { yield return null; }
            GameObject.Find("Save changes").GetComponent<Button>().onClick.Invoke();
            while (!status.text.StartsWith("Loaded 23") && EditorApplication.timeSinceStartup < deadline) { yield return null; }
            StringAssert.StartsWith("Loaded 23", status.text);
            VerifyPoints(SessionState.GetString(key + ".probe", ""));
            yield return new ExitPlayMode();
        }
        finally
        {
            SessionState.EraseString(key);
            SessionState.EraseString(key + ".probe");
            EditorSettings.enterPlayModeOptions = options;
            EditorSettings.enterPlayModeOptionsEnabled = enabled;
        }
    }

    // Keep the query closure outside the iterator. EnterPlayMode can replace its managed domain.
    private static void VerifyPoints(string profile)
    {
        Assert.IsNotEmpty(profile);
        var reader = new FileSaveStore(Path.Combine(Application.persistentDataPath, "saves-test", "game"));
        var points = reader.ListProfilesAsync().GetAwaiter().GetResult().Single(p => p.Id == profile).Points;
        Assert.AreEqual(2, points.Count);
        Assert.AreEqual("23", points.Single(p => p.Point.Id == "a").Text);
        Assert.AreEqual("24", points.Single(p => p.Point.Id.StartsWith("auto-")).Text);
    }
}
