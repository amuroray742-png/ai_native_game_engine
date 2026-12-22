// Copy only to the isolated acceptance project. This file must never ship with a game.
#if AINATIVE_SAVE_ACCEPTANCE
using System;
using System.Collections;
using System.IO;
using System.Collections.Generic;
using System.Text.Json;
using UnityEngine.EventSystems;
using UnityEngine;
using UnityEngine.UI;

public sealed class SavePlayerProbe : MonoBehaviour
{
    private FileStream lease;
    private string phase;
    private float deadline;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
    private static void StartProbe()
    {
        string mode = Environment.GetEnvironmentVariable("AINATIVE_SAVE_PHASE");
        var probe = new GameObject("Acceptance probe").AddComponent<SavePlayerProbe>();
        DontDestroyOnLoad(probe.gameObject);
        int timeout = mode == "soak" ? 4200 : mode == "timing" || mode == "maintenance" || mode == "pressure" ? 600 : 45;
        probe.deadline = Time.realtimeSinceStartup + timeout;
        probe.phase = mode;
        var codec = SaveAcceptance.SaveSampleCodec.Create(v => v.Score >= 0 && v.Score <= 999);
        var sample = codec.Encode(new SaveAcceptance.SaveSample { Score = 7 });
        if (codec.Decode(sample).Score != 7 || System.Text.Encoding.UTF8.GetString(sample.CopyBytes()) != "{\"score\":7}")
        {
            Application.Quit(5);
            return;
        }
        Debug.Log("SAVE_CODEC_OK");
        string target = Path.Combine(Application.persistentDataPath, "saves", "acceptance", "profile-player");
        Debug.Log("SAVE_ROOT " + Application.productName + " saves/acceptance");
        if (mode == "locked")
        {
            string path = Path.Combine(target, "lease");
            probe.lease = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            return;
        }
        if (mode != "upgrade") { return; }
        string fixture = Environment.GetEnvironmentVariable("AINATIVE_SAVE_FIXTURE");
        if (Directory.Exists(target)) { throw new IOException("Use a new isolated project name."); }
        Directory.CreateDirectory(target);
        foreach (string file in Directory.GetFiles(fixture))
        {
            File.Copy(file, Path.Combine(target, Path.GetFileName(file)));
        }
        Debug.Log("SAVE_FROZEN_V1 " + Environment.GetEnvironmentVariable("AINATIVE_SAVE_ARCHIVE"));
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

    // Raycast through the actual canvases. A missing raycaster, overlap or disabled control fails the probe.
    private static void Click(string name)
    {
        Canvas.ForceUpdateCanvases();
        Button button = GameObject.Find(name).GetComponent<Button>();
        var rect = (RectTransform)button.transform;
        var pointer = new PointerEventData(EventSystem.current)
        {
            button = PointerEventData.InputButton.Left,
            position = RectTransformUtility.WorldToScreenPoint(null, rect.TransformPoint(rect.rect.center))
        };
        var hits = new List<RaycastResult>();
        EventSystem.current.RaycastAll(pointer, hits);
        if (hits.Count == 0 || !button.IsInteractable() ||
            ExecuteEvents.GetEventHandler<IPointerClickHandler>(hits[0].gameObject) != button.gameObject)
        {
            string top = hits.Count == 0 ? "no hit" : hits[0].gameObject.name;
            throw new InvalidOperationException($"Button not reachable: {name} at {pointer.position}, top={top}, size={Screen.width}x{Screen.height}");
        }
        pointer.pointerCurrentRaycast = hits[0];
        pointer.pointerPressRaycast = hits[0];
        ExecuteEvents.Execute(button.gameObject, pointer, ExecuteEvents.pointerDownHandler);
        ExecuteEvents.Execute(button.gameObject, pointer, ExecuteEvents.pointerUpHandler);
        if (!ExecuteEvents.Execute(button.gameObject, pointer, ExecuteEvents.pointerClickHandler))
        { throw new InvalidOperationException("No click handler: " + name); }
        Debug.Log("SAVE_HIT " + name);
    }

    private IEnumerator Start()
    {
        if (phase == "locked")
        {
            yield return new WaitUntil(() => Status().StartsWith("Temporary game"));
            Click("Add point");
            Application.Quit();
            yield return new WaitUntil(() => Status().StartsWith("Exit paused"));
            // Newly enabled graphics enter the raycaster after the canvas update.
            yield return null;
            Click("Cancel exit");
            if (GameObject.Find("Score").GetComponent<Text>().text != "1") { throw new InvalidOperationException("Lost score"); }
            lease.Dispose();
            Click("Retry");
            yield return new WaitUntil(() => Status().StartsWith("Saved 1 "));
            Debug.Log("SAVE_OK locked");
            Application.Quit();
            yield break;
        }
        if (phase == "maintenance" || phase == "soak" || phase == "pressure")
        {
            yield return SaveTiming.MeasurePoints(64, maintenance: true, soak: phase == "soak", pressure: phase == "pressure");
            Debug.Log("SAVE_OK " + phase);
            Application.Quit(0);
            yield break;
        }
        if (phase == "timing")
        {
            yield return SaveTiming.Measure(false);
            yield return SaveTiming.Measure(true);
            foreach (int points in new[] { 1, 8, 32, 64 })
            { yield return SaveTiming.MeasurePoints(points); }
            Debug.Log("SAVE_OK timing");
            Application.Quit(0);
            yield break;
        }
        using var expectation = JsonDocument.Parse(Environment.GetEnvironmentVariable("AINATIVE_SAVE_EXPECTED"));
        var values = expectation.RootElement;
        int best = values.GetProperty("best").GetInt32();
        int saved = values.GetProperty("after").GetInt32();
        int other = values.GetProperty("other").GetInt32();
        yield return new WaitUntil(() => Status() == "Best " + best);
        yield return null;
        bool upgrade = phase == "upgrade";
        Click(upgrade ? "Load A" : "Continue");
        int expected = upgrade ? values.GetProperty("before").GetInt32() : saved;
        yield return new WaitUntil(() => Status() == "Loaded " + expected + "    Best " + best);
        if (GameObject.Find("Score").GetComponent<Text>().text != expected.ToString()) { Application.Quit(3); yield break; }
        if (upgrade)
        {
            Click("Add point");
            yield return null;
            if (GameObject.Find("Score").GetComponent<Text>().text != saved.ToString()) { Application.Quit(3); yield break; }
            Click("Save A");
            yield return new WaitUntil(() => Status() == "Saved " + saved + "    Best " + best);
        }
        else
        {
            Click("Load B");
            yield return new WaitUntil(() => Status() == "Loaded " + other + "    Best " + best);
            if (GameObject.Find("Score").GetComponent<Text>().text != other.ToString()) { Application.Quit(3); yield break; }
        }
        if (GameObject.Find("Upgrade reward").GetComponent<Text>().text != "Coins 10    Grants 1")
        { throw new InvalidOperationException("Incorrect upgrade credit"); }
        Debug.Log("SAVE_OK " + phase);
        Application.Quit(0);
    }
}
#endif
