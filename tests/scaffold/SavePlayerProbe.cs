// Copy only to the isolated acceptance project. This file must never ship with a game.
#if AINATIVE_SAVE_ACCEPTANCE
using System;
using System.Collections;
using System.IO;
using AiNative.Save;
using AiNative.Save.Storage;
using GameClient;
using UnityEngine;
using UnityEngine.UI;

public sealed class SavePlayerProbe : MonoBehaviour
{
    private string phase;
    private float deadline;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
    private static void StartProbe()
    {
        string mode = Environment.GetEnvironmentVariable("AINATIVE_SAVE_PHASE");
        var probe = new GameObject("Acceptance probe").AddComponent<SavePlayerProbe>();
        DontDestroyOnLoad(probe.gameObject);
        probe.deadline = Time.realtimeSinceStartup + (mode == "timing" ? 600 : 45);
        probe.phase = mode;
        var codec = SaveAcceptance.SaveSampleCodec.Create(v => v.Score >= 0 && v.Score <= 999);
        var sample = codec.Encode(new SaveAcceptance.SaveSample { Score = 7 });
        if (codec.Decode(sample).Score != 7 || System.Text.Encoding.UTF8.GetString(sample.CopyBytes()) != "{\"score\":7}")
        {
            Application.Quit(5);
            return;
        }
        Debug.Log("SAVE_CODEC_OK");
        if (mode != "upgrade") { return; }
        var store = new FileSaveStore(Path.Combine(Application.persistentDataPath, "saves", "game"));
        var legacy = new SaveRegistry(ScoreProgress.Legacy, ScoreProgress.Best);
        ProfileSession session = ProfileSession.CreateProfileAsync(store, legacy, "player").GetAwaiter().GetResult().Session;
        if (session == null) { throw new InvalidOperationException("Use a new isolated project name."); }
        foreach (string id in new[] { "a", "b" })
        {
            var change = session.Begin(new SavePoint("story", id))
                .Set(ScoreProgress.Legacy, id == "a" ? 7 : 12).Set(ScoreProgress.Best, 12);
            if (!session.CommitAsync(change).GetAwaiter().GetResult().Succeeded) { throw new IOException(); }
        }
    }

    private void Update()
    {
        if (Time.realtimeSinceStartup > deadline) { Debug.LogError("SAVE_TIMEOUT"); Application.Quit(2); }
    }

    private static string Status()
    {
        GameObject label = GameObject.Find("Save status");
        return label == null ? "" : label.GetComponent<Text>().text;
    }

    private static void Click(string name) => GameObject.Find(name).GetComponent<Button>().onClick.Invoke();

    private IEnumerator Start()
    {
        if (phase == "timing")
        {
            yield return SaveTiming.Measure(false);
            yield return SaveTiming.Measure(true);
            Debug.Log("SAVE_OK timing");
            Application.Quit(0);
            yield break;
        }
        yield return new WaitUntil(() => Status() == "Best 12");
        bool upgrade = phase == "upgrade";
        Click(upgrade ? "Load A" : "Continue");
        int expected = upgrade ? 7 : 8;
        yield return new WaitUntil(() => Status() == "Loaded " + expected + "    Best 12");
        if (GameObject.Find("Score").GetComponent<Text>().text != expected.ToString()) { Application.Quit(3); yield break; }
        if (upgrade)
        {
            Click("Add point");
            Click("Save A");
            yield return new WaitUntil(() => Status() == "Saved 8    Best 12");
        }
        else
        {
            Click("Load B");
            yield return new WaitUntil(() => Status() == "Loaded 12    Best 12");
        }
        Debug.Log("SAVE_OK " + phase);
        Application.Quit(0);
    }
}
#endif
