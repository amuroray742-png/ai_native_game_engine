using System;
using System.Collections;
using System.IO;
using System.Linq;
using AiNative.Localization;
using AiNative.Unity.Localization;
using AiNative.Unity.Localization.Toolkit;
using NUnit.Framework;
using RTLTMPro;
using TMPro;
using UnityEngine;
using UnityEngine.TestTools;
using UnityEngine.UIElements;
using FontAsset = UnityEngine.TextCore.Text.FontAsset;
using Object = UnityEngine.Object;

namespace LocalizationDemo
{
    public sealed class Languages
    {
        private static readonly TranslationTable Table = new TranslationTable
        {
            Languages = new[] { "zh-CN", "en", "ar" },
            Rows = new[]
            {
                new TranslationRow { Key = "Room", Values = new[] { "欢迎进入房间", "Welcome to the room", "مرحبا بك في الغرفة" } },
                new TranslationRow { Key = "Players", Values = new[] { "房间 {0} · {1} 位玩家", "Room {0} · {1} players", "غرفة {0} · عدد اللاعبين {1}" } },
                new TranslationRow { Key = "Ready", Values = new[] { "正在等待玩家…\n准备就绪！", "Waiting for players…\nReady!", "في انتظار اللاعبين…\nجاهز!" } }
            }
        };

        [UnityTest]
        public IEnumerator CompareRoomScreens()
        {
            yield return Capture(960, 540);
            yield return Capture(1280, 720);
        }

        [Serializable]
        private sealed class Result
        {
            public string key, control, locale, actual;
            public int width, height;
            public bool clipped, overlap, rtl;
        }

        private IEnumerator Capture(int width, int height)
        {
            var target = new RenderTexture(width, height, 24);
            var panel = ScriptableObject.CreateInstance<PanelSettings>();
            panel.scaleMode = PanelScaleMode.ConstantPixelSize;
            panel.scale = 1;
            panel.targetTexture = target;
            var go = new GameObject("LocalizationDemo");
            var doc = go.AddComponent<UIDocument>();
            doc.panelSettings = panel;
            var root = doc.rootVisualElement;
            root.style.width = target.width;
            root.style.height = target.height;
            root.style.flexShrink = 0;
            root.style.backgroundColor = (Color)new Color32(21, 35, 58, 255);
            root.style.paddingLeft = root.style.paddingRight = 56;
            root.style.paddingTop = 48;
            using var language = new GameLanguage("LocalizationDemo", Table);
            Label Line(int size, int height, Color color)
            {
                var line = new Label();
                line.style.fontSize = size;
                line.style.color = color;
                line.style.flexShrink = 0;
                line.style.height = height;
                line.style.whiteSpace = WhiteSpace.Normal;
                root.Add(line);
                return line;
            }
            var title = Line(48, 100, Color.white);
            var room = Line(34, 100, new Color32(147, 235, 211, 255));
            var status = Line(28, 160, Color.white);
            title.name = "Room";
            room.name = "Players";
            status.name = "Ready";
            using var first = new ToolkitLabel(language, title);
            using var second = new ToolkitLabel(language, room);
            using var third = new ToolkitLabel(language, status, true);
            first.Set("Room");
            second.Set("Players", "A-204", 3);
            third.Set("Ready");
            var zh = FontAsset.CreateFontAsset("Heiti SC", "Medium", 72);
            var en = FontAsset.CreateFontAsset("Arial", "Regular", 72);
            var ar = FontAsset.CreateFontAsset("Geeza Pro", "Regular", 72);
            Assert.IsTrue(zh != null && en != null && ar != null, "Missing system font");
            var output = Environment.GetCommandLineArgs();
            string folder = output[Array.IndexOf(output, "-localizationOutput") + 1];
            if (width != 960) { folder = Path.Combine(folder, $"{width}x{height}"); }
            Directory.CreateDirectory(folder);
            byte[] original = null;
            foreach (string locale in new[] { "zh-CN", "en", "ar", "pseudo", "zh-CN" })
            {
                Assert.IsTrue(language.Select(locale == "pseudo" ? "en" : locale));
                var font = locale == "ar" ? ar : locale == "zh-CN" ? zh : en;
                font.fallbackFontAssetTable = font == en ? null : new System.Collections.Generic.List<FontAsset> { en };
                foreach (var line in new[] { title, room, status })
                {
                    if (locale == "pseudo") { line.text = "[" + line.text + new string('~', line.text.Length / 3) + "]"; }
                    TextDirection.Apply(line, font, locale == "ar");
                }
                yield return null;
                yield return null;
                yield return null;
                Assert.AreEqual(locale == "ar" ? LanguageDirection.RTL : LanguageDirection.LTR, room.languageDirection);
                StringAssert.Contains("A-204", room.text);
                foreach (var line in new[] { title, room, status })
                {
                    Assert.AreEqual(TextGeneratorType.Advanced, line.style.unityTextGenerator.value);
                    Debug.Log($"ATG {locale} {line.layout.width}x{line.layout.height} {line.text}");
                    var size = line.MeasureTextSize(line.text, line.layout.width, VisualElement.MeasureMode.AtMost, 0, VisualElement.MeasureMode.Undefined);
                    var result = new Result
                    {
                        key = line.name, control = "Lobby/" + line.name, width = width, height = height,
                        locale = locale, actual = language.ActualLanguage(line.name), rtl = locale == "ar",
                        clipped = size.y > line.layout.height + 1 || line.worldBound.xMin < 0 ||
                            line.worldBound.xMax > width || line.worldBound.yMax > height,
                        overlap = new[] { title, room, status }.Any(other =>
                            other != line && other.worldBound.Overlaps(line.worldBound))
                    };
                    Debug.Log("LOC_UI " + JsonUtility.ToJson(result));
                    Assert.IsFalse(result.clipped, line.text);
                }
                // 首次创建动态字体时，布局可先于 GPU 图集就绪。只记录稳定的可读帧。
                var screen = new Texture2D(target.width, target.height, TextureFormat.RGB24, false);
                byte[] bytes = null;
                int stable = 0;
                for (int frame = 0; frame < 90 && stable < 2; frame++)
                {
                    title.MarkDirtyRepaint();
                    room.MarkDirtyRepaint();
                    status.MarkDirtyRepaint();
                    yield return null;
                    var old = RenderTexture.active;
                    try
                    {
                        RenderTexture.active = target;
                        screen.ReadPixels(new Rect(0, 0, target.width, target.height), 0, 0);
                        screen.Apply();
                    }
                    finally { RenderTexture.active = old; }
                    var pixels = screen.GetPixels32();
                    int white = pixels.Count(p => p.r > 235);
                    int green = pixels.Count(p => p.g > 210 && p.r < 170);
                    if (frame == 0 || frame == 89)
                    {
                        Debug.Log($"Atlas {locale} frame {frame} white {white} green {green}");
                        File.WriteAllBytes(Path.Combine(folder, $"{locale}-{frame}-{(original == null ? 0 : 1)}.png"), screen.EncodeToPNG());
                    }
                    if (white < 400 || green < 100)
                    { stable = 0; continue; }
                    var next = screen.EncodeToPNG();
                    stable = bytes != null && bytes.SequenceEqual(next) ? stable + 1 : 0;
                    bytes = next;
                }
                Assert.AreEqual(2, stable, "Font atlas or render target did not settle");
                string name = locale == "zh-CN" && original != null ? "restored" : locale;
                File.WriteAllBytes(Path.Combine(folder, name + ".png"), bytes);
                if (name == "restored") { Assert.IsTrue(original.SequenceEqual(bytes), "Layout was not restored"); }
                if (name == "zh-CN") { original = bytes; }
                Assert.Greater(screen.GetPixels32().Count(p => p.r > 110), 500, "Empty panel");
                Object.Destroy(screen);
            }
            // HasCharacter(..., tryAddCharacter: true) 会写动态字形图集。检查放在所有渲染之后。
            foreach (string locale in Table.Languages)
            {
                var font = locale == "ar" ? ar : locale == "zh-CN" ? zh : en;
                var required = FontCoverage.Characters(Table, locale, "A-2043");
                var absent = FontCoverage.Missing(required, c => font.HasCharacter((char)c, true, true));
                Debug.Log($"FontCoverage {locale} {required.Length} missing {string.Join(",", absent)}");
                Assert.IsEmpty(absent);
            }
            Object.Destroy(go);
            Object.Destroy(panel);
            target.Release();
            Object.Destroy(target);
        }

        [Test]
        public void CompareOptionalShaping()
        {
            const string source = "مرحبا <b>A-204</b> 123!";
            var canvas = new GameObject("RTL", typeof(Canvas));
            var view = new GameObject("Line", typeof(RectTransform));
            view.SetActive(false);
            view.transform.SetParent(canvas.transform, false);
            var label = view.AddComponent<RTLTextMeshPro>();
            var font = TMP_FontAsset.CreateFontAsset("Arial", "Regular", 64);
            Assert.IsNotNull(font);
            label.font = font;
            label.rectTransform.sizeDelta = new Vector2(1200, 125);
            label.Farsi = false;
            label.PreserveNumbers = true;
            label.FixTags = true;
            label.ForceFix = true;
            view.SetActive(true);
            label.text = source;
            label.ForceMeshUpdate(true, true);
            var info = label.textInfo;
            var visible = info.characterInfo.Take(info.characterCount).Where(c => c.isVisible).OrderBy(c => c.origin);
            string visual = new string(visible.Select(c => c.character).ToArray());
            Debug.Log("RTLTMPro left-to-right glyph positions " + visual);
            Assert.IsTrue(visual.Any(c => c >= 0xFE70 && c <= 0xFEFC));
            StringAssert.Contains("A-204", visual);
            StringAssert.Contains("123", visual);
            Object.Destroy(canvas);
            Object.Destroy(font);
        }

        [Test]
        public void CoverageIncludesSupplementaryAndFallbackGlyphs()
        {
            var required = FontCoverage.Characters(Table, "ar", "🚀");
            Assert.Contains(0x1F680u, required);
            Assert.Contains(0x20u, required);
            var nested = new TranslationTable
            {
                Languages = new[] { "zh-CN", "en" },
                Rows = new[]
                {
                    new TranslationRow { Key = "Parent", Extended = true, Values = new[] { "{@Child}", "" } },
                    new TranslationRow { Key = "Child", Values = new[] { "<新手>猫", "Cat" } }
                }
            };
            var fallback = FontCoverage.Characters(nested, "en", "");
            Assert.Contains((uint)'猫', fallback);
            Assert.Contains((uint)'新', fallback);
            Assert.Contains((uint)'C', fallback);
            Assert.IsNotEmpty(FontCoverage.Missing(required, n => n < 128));
        }
    }
}
