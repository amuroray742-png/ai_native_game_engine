// 仅随 verify_unity_input.py 复制到隔离的测试程序集，不随 UPM 包分发。
using System;
using System.Collections;
using System.IO;
using System.Linq;
using AiNative.Input;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.TestTools;

namespace AiNative.UnityCore.Input.UI.Editor
{
    public sealed class InputEditorTests
    {
        [Test]
        public void FailedActivationKeepsPreviousResource()
        {
            string path = Path.GetTempFileName();
            try
            {
                File.WriteAllText(path, "initial");
                Assert.Throws<InvalidOperationException>(() =>
                    BindingCompiler.Install(path, "initial", "replacement", () => throw new InvalidOperationException()));
                Assert.AreEqual("initial", File.ReadAllText(path));
            }
            finally { File.Delete(path); }
        }

        [UnityTest]
        public IEnumerator PreviewTrialConfirmAndReload()
        {
            yield return new EnterPlayMode();
            var events = new GameObject("Input test", typeof(EventSystem));
            var doc = JsonUtility.FromJson<InputDocument>(Resources.Load<TextAsset>("AiNativeInput").text);
            using (var game = new GameInput(events.GetComponent<EventSystem>(), doc.Actions.Select(a => a.Key()).ToArray(), "InputTest"))
            {
                var window = EditorWindow.GetWindow<InputWindow>();
                try
                {
                    string[] args = Environment.GetCommandLineArgs();
                    int index = Array.IndexOf(args, "-inputToolRoot");
                    Assert.Greater(index, 0);
                    window.VerifyWriteback(game, args[index + 1]);
                    yield return null;
                }
                finally { window.Close(); }
            }
            UnityEngine.Object.Destroy(events);
            yield return new ExitPlayMode();
        }
    }

    public sealed partial class InputWindow
    {
        internal void VerifyWriteback(GameInput game, string root)
        {
            _game = game;
            SetupEditor();
            _root = root;
            _input = Path.GetFullPath(Path.Combine(Application.dataPath, "../TestInput"));
            var request = new BindingRequest { changes = new[] { new BindingChange { bindingId = "jump.key", control = "J" } } };
            Capture("jump.key");
            Assert.AreEqual("Rebind", game.Devices.Player.Blocker(game.Keys.Single(k => k.Id == "jump")));
            ReleaseCapture();
            string book = Path.Combine(_input, "Input.xlsx");
            byte[] original = File.ReadAllBytes(book);
            Preview(request);
            Assert.AreEqual("Space", _plan.changes.Single().previous);
            Assert.AreEqual("J", _plan.changes.Single().control);
            CollectionAssert.AreEqual(original, File.ReadAllBytes(book));
            var candidate = game.Profiles;
            candidate.Reload(_plan.Document, true);
            game.ApplyEdit(candidate);
            Assert.True(game.Profiles.InTrial);
            candidate.Revert();
            game.ApplyEdit(candidate);
            string actions = Path.Combine(_input, "actions.json");
            byte[] json = File.ReadAllBytes(actions);
            File.AppendAllText(actions, " ");
            StringAssert.Contains("SourceChanged", Assert.Throws<InvalidOperationException>(() => Apply(request)).Message);
            CollectionAssert.AreEqual(original, File.ReadAllBytes(book));
            File.WriteAllBytes(actions, json);
            Preview(request);
            Apply(request);
            string runtime = File.ReadAllText(Path.Combine(Application.dataPath, "Resources/AiNativeInput.json"));
            Assert.AreEqual(JsonUtility.FromJson<InputDocument>(runtime).Version, game.Profiles.Defaults.Version);
            Assert.AreEqual("J", game.Profiles.Effective.Bindings.Single(b => b.BindingId == "jump.key").Control);
            Assert.False(game.Profiles.InTrial);
        }
    }
}
