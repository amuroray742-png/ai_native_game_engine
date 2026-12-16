using System;
using AiNative.Input;
using AiNative.Localization;
using AiNative.UnityCore.Input.UI;
using AiNative.Unity.Localization.Input;
using AiNative.Unity.Localization.TMP;
using AiNative.Unity.Localization.Toolkit;
using NUnit.Framework;
using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;
using Object = UnityEngine.Object;

namespace AiNative.Unity.Localization.Tests
{
    public sealed class BindingTests
    {
        private static GameLanguage Language() => new GameLanguage("Bindings", new TranslationTable
        {
            Languages = new[] { "en", "fr" },
            Rows = new[]
            {
                new TranslationRow { Key = "Play", Values = new[] { "Play", "Jouer" } },
                new TranslationRow { Key = "Name", Values = new[] { "<b>Hi</b> {0}", "<b>Salut</b> {0}" } },
                new TranslationRow { Key = "Jump", Values = new[] { "Space", "Espace" } }
            }
        }, new StartupLanguage { Override = "en" });

        [Test]
        public void ThreeLabelTypesStaticDynamicAndReopen()
        {
            using var language = Language();
            var root = new GameObject("Labels", typeof(RectTransform));
            var text = root.AddComponent<Text>();
            var component = root.AddComponent<LocalizedLabel>();
            component.RichText = true;
            component.Key = "Play";
            component.Bind(language);
            var canvas = new GameObject("Canvas", typeof(Canvas));
            var tmpObject = new GameObject("TMP", typeof(RectTransform));
            tmpObject.SetActive(false);
            tmpObject.transform.SetParent(canvas.transform, false);
            var tmp = tmpObject.AddComponent<TextMeshProUGUI>();
            var font = Resources.Load<TMP_FontAsset>("Fonts & Materials/LiberationSans SDF");
            Assert.IsNotNull(font);
            tmp.font = font;
            var tm = tmpObject.AddComponent<LocalizedTmp>();
            tm.RichText = true;
            tm.Key = "Play";
            tm.Bind(language);
            tmpObject.SetActive(true);
            var label = new UnityEngine.UIElements.Label();
            using var retained = new ToolkitLabel(language, label, true);
            retained.Set("Play");
            try
            {
                Assert.AreEqual("Play", tmp.text);
                Assert.AreEqual("Play", text.text);
                Assert.AreEqual("Play", label.text);
                root.SetActive(false);
                language.Select("fr");
                Assert.AreEqual("Play", text.text);
                root.SetActive(true);
                Assert.AreEqual("Jouer", text.text);
                const string player = "<size=90>Eve</size>";
                component.Set("Name", player);
                tm.Set("Name", player);
                retained.Set("Name", player);
                foreach (string value in new[] { tmp.text, text.text, label.text })
                {
                    StringAssert.StartsWith("<b>Salut</b>", value);
                    StringAssert.DoesNotContain("<size=", value);
                }
                tm.Set("Name", @"\u003cb>Player\u003c/b>");
                tmp.ForceMeshUpdate();
                StringAssert.Contains("u003c", tmp.GetParsedText());
                tm.Set("Name", player);
                tm.Unbind();
                component.Unbind();
                component.Set("Name");
                component.Bind(language);
                component.Set("Name", "Sam");
                StringAssert.Contains("Sam", text.text);
                component.Set("Name", player);
                component.Unbind();
                retained.Dispose();
                language.Select("en");
                Assert.AreEqual(label.text, tmp.text);
                Assert.AreEqual(label.text, text.text);
                StringAssert.Contains("Salut", label.text);
            }
            finally
            {
                Object.Destroy(tmpObject);
                Object.Destroy(root);
                Object.Destroy(canvas);
            }
        }

        [Test]
        public void DetachedPanelDefersWritesUntilReattached()
        {
            using var language = Language();
            var root = new GameObject("Document");
            var settings = ScriptableObject.CreateInstance<UnityEngine.UIElements.PanelSettings>();
            var document = root.AddComponent<UnityEngine.UIElements.UIDocument>();
            try
            {
                document.panelSettings = settings;
                var label = new UnityEngine.UIElements.Label();
                document.rootVisualElement.Add(label);
                Assert.IsNotNull(label.panel);
                using var binding = new ToolkitLabel(language, label);
                binding.Set("Play");
                label.RemoveFromHierarchy();
                language.Select("fr");
                binding.Set("Name", "Sam");
                Assert.AreEqual("Play", label.text);
                document.rootVisualElement.Add(label);
                StringAssert.Contains("Sam", label.text);
                StringAssert.Contains("Salut", label.text);
            }
            finally
            {
                Object.Destroy(root);
                Object.Destroy(settings);
            }
        }

        [Test]
        public void ExplicitMirrorRestoresAndRejectedTransferKeepsOldWindow()
        {
            using var language = Language();
            var root = new GameObject("Panel", typeof(RectTransform));
            var rect = (RectTransform)root.transform;
            rect.anchoredPosition = new Vector2(17, 8);
            var layout = root.AddComponent<LocalizedLayout>();
            layout.Overrides = new[] { new LocalizedLayout.Override
            {
                Language = "fr", MirrorPosition = true, ReplaceOffset = true, Offset = new Vector2(12, 1)
            }};
            var image = root.AddComponent<Image>();
            var avatar = Sprite.Create(Texture2D.whiteTexture, new Rect(0, 0, 1, 1), Vector2.zero);
            var size = rect.sizeDelta;
            layout.Bind(language);
            language.Select("fr");
            Assert.AreEqual(size, rect.sizeDelta);
            Assert.AreEqual(-12, rect.anchoredPosition.x);
            image.sprite = avatar;
            language.Select("en");
            Assert.AreSame(avatar, image.sprite);
            Object.Destroy(avatar);
            Assert.AreEqual(17, rect.anchoredPosition.x);
            var original = root;
            Assert.IsFalse(LocalizedLayout.TryReplace(ref root, original, (_, next) => { Assert.IsFalse(next.activeInHierarchy); return false; }));
            Assert.AreSame(original, root);
            Assert.IsTrue(root.activeSelf);
            Object.Destroy(root);
        }

        [Test]
        public void PromptTracksBindingsDevicesLocaleAndDisposal()
        {
            using var language = Language();
            var root = new GameObject("Events", typeof(EventSystem));
            try
            {
                using var game = new GameInput(root.GetComponent<EventSystem>(),
                    new InputActionKey[] { new ButtonAction("jump") }, "BindingTest");
                string prompt = "";
                using var binding = new InputPrompt(game, language, "jump", path =>
                    path == "<Keyboard>/space" ? "Jump" : null, text => prompt = text);
                Assert.AreEqual("Space", prompt);
                language.Select("fr");
                Assert.AreEqual("Espace", prompt);
                binding.UseDevice("Mouse");
                Assert.AreEqual("Espace", prompt);
                binding.UseDevice("Gamepad");
                Assert.IsNotEmpty(prompt);
                Assert.AreNotEqual("Espace", prompt);
                binding.UseDevice("Keyboard");
                var edit = game.Profiles;
                edit.Rebind("jump.key", "J");
                game.ApplyEdit(edit);
                StringAssert.Contains("J", prompt.ToUpperInvariant());
                binding.Dispose();
                string before = prompt;
                binding.UseDevice("Gamepad");
                Assert.AreEqual(before, prompt);
            }
            finally { Object.Destroy(root); }
        }
    }
}
