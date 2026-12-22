#nullable enable
using System;
using System.Collections;
using System.Collections.Generic;
using System.Text.Json;
using AiNative.Core;
using AiNative.Hosting;
using AiNative.Unity;
using ClickGame;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;
using UnityEngine.UI;

public sealed class SaveFaultPlayTests
{
    private sealed class FailingRules : IGameSimulation<Click, int, int>
    {
        private int _score;
        public CommandResult Execute(Click command, DeterministicRandom random)
        {
            _score++;
            return CommandResult.Accepted();
        }
        public IReadOnlyList<GameEvent> Advance(StepContext context) =>
            _score < 2 ? Array.Empty<GameEvent>() : throw new InvalidOperationException("Expected rule failure");
        public int GetState() => _score;
        public int ExportState() => _score;
        public void Dispose() { }
    }

    private sealed class FailingSession : HostedGame<Click, int, int>
    {
        internal FailingSession() : base(SimulationRuntime<Click, int, int>.Create(() => new FailingRules(), 0, new SimulationTiming(0))) { }
        protected override Click ReadCommand(JsonElement value) => new Click();
        protected override void WriteObservation(Utf8JsonWriter writer, int value) => writer.WriteNumberValue(value);
        protected override void WriteState(Utf8JsonWriter writer, int value) => writer.WriteNumberValue(value);
        protected override void WriteEvent(Utf8JsonWriter writer, GameEvent value) => throw new ArgumentException("Unexpected event.");
    }

    [UnityTest]
    public IEnumerator FaultedGameDoesNotRetryAutoSaveOrHideExitActions()
    {
        yield return SceneManager.LoadSceneAsync("Main");
        yield return null;
        var view = UnityEngine.Object.FindFirstObjectByType<GameSessionView>();
        float deadline = Time.realtimeSinceStartup + 15;
        Transform? menu = null;
        while ((!view.IsLocal || menu == null || !Status(menu).StartsWith("Best ", StringComparison.Ordinal)) &&
            Time.realtimeSinceStartup < deadline)
        {
            var single = GameObject.Find("Single");
            if (single != null) { single.GetComponent<Button>().onClick.Invoke(); }
            menu = view.transform.Find("Player save menu");
            yield return null;
        }
        Assert.IsTrue(view.IsLocal);
        Assert.IsNotNull(menu);
        StringAssert.StartsWith("Best ", Status(menu!));

        Assert.IsTrue(view.ReplaceLocal(new FailingSession()));
        yield return null;
        var click = GameObject.Find("Add point").GetComponent<Button>().onClick;
        click.Invoke();
        Assert.Throws<InvalidOperationException>(() => click.Invoke());
        Assert.IsTrue(view.LocalFaulted);
        Assert.AreEqual(1, view.LocalRevision);

        string status = Status(menu!);
        GameObject.Find("Player saves").SendMessage("OnApplicationPause", true);
        yield return new WaitForSecondsRealtime(1.5f); // Requests are limited to one per second.
        GameObject cancel = menu!.Find("Cancel exit").gameObject;
        cancel.SetActive(true);
        for (int i = 0; i < 5; i++) { yield return null; }
        Assert.IsTrue(cancel.activeSelf, "Auto-save must not hide the blocked exit actions");
        Assert.AreEqual(status, Status(menu));
    }

    private static string Status(Transform menu) => menu.Find("Save status").GetComponent<Text>().text;
}
