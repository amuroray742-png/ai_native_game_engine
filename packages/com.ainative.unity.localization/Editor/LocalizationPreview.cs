using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AiNative.Localization;
using UnityEditor;
using UnityEngine;
using UnityEngine.UI;
using Object = UnityEngine.Object;

namespace AiNative.Unity.Localization.Editor
{
    /// <summary>只读取选中层级。离屏纹理只包含文字显示，不复制业务脚本、输入值和事件。</summary>
    public sealed class LocalizationPreview : EditorWindow
    {
        private readonly List<(string name, Texture2D image, string[] notes)> _pages = new();
        private Vector2 _scroll;

        public static void Open(GameObject root, EditorResult data)
        {
            var window = GetWindow<LocalizationPreview>("文案预览");
            window.Clear();
            for (int i = 0; i <= data.languages.Length; i++)
            {
                string name = i == data.languages.Length ? "pseudo" : data.languages[i];
                var image = Render(root, data, i, 960, 540, out string[] notes);
                window._pages.Add((name, image, notes));
            }
            window.Repaint();
        }

        private void OnGUI()
        {
            if (GUILayout.Button("导出预览图和问题记录"))
            {
                string folder = EditorUtility.OpenFolderPanel("选择空目录", "", "");
                if (folder.Length > 0)
                {
                    if (Directory.EnumerateFileSystemEntries(folder).Any()) { ShowNotification(new GUIContent("请使用空目录")); return; }
                    foreach (var page in _pages)
                    {
                        if (page.name.Any(ch => !char.IsLetterOrDigit(ch) && ch != '-')) { throw new InvalidDataException(page.name); }
                        File.WriteAllBytes(Path.Combine(folder, page.name + ".png"), page.image.EncodeToPNG());
                        File.WriteAllLines(Path.Combine(folder, page.name + ".txt"), page.notes);
                    }
                }
            }
            using var view = new EditorGUILayout.ScrollViewScope(_scroll);
            _scroll = view.scrollPosition;
            foreach (var page in _pages)
            {
                EditorGUILayout.LabelField(page.name, EditorStyles.boldLabel);
                GUILayout.Label(page.image, GUILayout.Width(720), GUILayout.Height(405));
                foreach (string note in page.notes) { EditorGUILayout.HelpBox(note, MessageType.Warning); }
            }
        }

        private void Clear()
        {
            foreach (var page in _pages) { DestroyImmediate(page.image); }
            _pages.Clear();
        }

        private void OnDisable() => Clear();

        public static Texture2D Render(GameObject root, EditorResult data, int column, int width, int height, out string[] notes)
        {
            var table = string.IsNullOrEmpty(data.catalog)
                ? new TranslationTable { Languages = data.languages, Rows = data.rows.Select(row =>
                    new TranslationRow { Key = row.id, Values = row.words }).ToArray() }
                : JsonUtility.FromJson<TranslationTable>(data.catalog);
            var entries = data.rows.ToDictionary(row => row.id);
            foreach (var item in table.Rows)
            {
                if (entries.TryGetValue(item.Key, out var edited)) { item.Values = edited.words; }
            }
            var catalog = new TextCatalog(table);
            var previous = RenderTexture.active;
            var surface = RenderTexture.GetTemporary(width, height, 0, RenderTextureFormat.ARGB32);
            RenderTexture.active = surface;
            GL.PushMatrix();
            var issues = new List<string>();
            var font = Font.CreateDynamicFontFromOSFont(new[] { "PingFang SC", "Microsoft YaHei", "Arial" }, 24);
            try
            {
                GL.Clear(true, true, new Color(0.1f, 0.14f, 0.2f));
                GL.LoadPixelMatrix(-width / 2f, width / 2f, -height / 2f, height / 2f);
                using var generator = new TextGenerator();
                var labels = root.GetComponentsInChildren<MonoBehaviour>(true).Where(item => item != null &&
                    (item is LocalizedLabel || item.GetType().FullName == "AiNative.Unity.Localization.TMP.LocalizedTmp"));
                var origin = root.transform as RectTransform;
                int index = 0;
                foreach (var binding in labels)
                {
                    string key = new SerializedObject(binding).FindProperty("Key").stringValue;
                    string path = AnimationUtility.CalculateTransformPath(binding.transform, root.transform) + " " + key;
                    if (!entries.TryGetValue(key, out var row)) { issues.Add(path + " 缺少键"); continue; }
                    bool pseudo = column == data.languages.Length;
                    string locale = data.languages[pseudo ? 0 : column];
                    if (catalog.ArgumentCount(key) > 0) { issues.Add(path + " 动态参数需在运行时预览"); continue; }
                    string actual = catalog.SourceLanguage(locale, key);
                    if (actual != locale) { issues.Add(path + " 缺译，实际使用 " + actual); }
                    string text = catalog.Get(locale, key);
                    if (pseudo) { text = "［" + text + new string('～', Math.Max(2, text.Length / 3)) + "］"; }
                    var rect = (RectTransform)binding.transform;
                    var source = binding.GetComponent<Text>();
                    var settings = source != null ? source.GetGenerationSettings(rect.rect.size) :
                        new TextGenerationSettings { fontSize = 22, scaleFactor = 1, lineSpacing = 1,
                            generationExtents = rect.rect.size, textAnchor = TextAnchor.MiddleCenter };
                    settings.font = source != null && source.font != null ? source.font : font;
                    settings.color = Color.white;
                    settings.pivot = new Vector2(0.5f, 0.5f);
                    settings.richText = new SerializedObject(binding).FindProperty("RichText").boolValue;
                    settings.verticalOverflow = VerticalWrapMode.Overflow;
                    if (settings.font.dynamic && settings.fontSize < 1) { settings.fontSize = 22; }
                    settings.scaleFactor = 1;
                    Vector3 center = origin == null ? new Vector3(0, height * 0.4f - index++ * 48, 0) :
                        origin.InverseTransformPoint(rect.TransformPoint(rect.rect.center)) - (Vector3)origin.rect.center;
                    generator.Populate(text, settings);
                    if (generator.vertexCount == 0 || !settings.font.material.SetPass(0))
                    { throw new InvalidOperationException("Failed to render " + path); }
                    GL.Begin(GL.QUADS);
                    foreach (var vertex in generator.verts)
                    {
                        GL.Color(vertex.color);
                        GL.TexCoord2(vertex.uv0.x, vertex.uv0.y);
                        GL.Vertex(vertex.position + center);
                    }
                    GL.End();
                    if (source == null)
                    {
                        issues.Add(path + " TMP 仅示意文字，请使用运行时组件核验字体和溢出");
                        continue;
                    }
                    if (generator.GetPreferredHeight(text, settings) > rect.rect.height + 1 ||
                        (source != null && source.horizontalOverflow == HorizontalWrapMode.Overflow && generator.GetPreferredWidth(text, settings) > rect.rect.width + 1))
                    { issues.Add(path + " 可能溢出"); }
                    var inspected = new HashSet<int>();
                    for (int i = 0; i < text.Length; i++)
                    {
                        int value = char.ConvertToUtf32(text, i);
                        if (value > char.MaxValue) { i++; }
                        if (!inspected.Add(value)) { continue; }
                        if (value > char.MaxValue) { issues.Add(path + $" 请用实际字体检查 U+{value:X}"); }
                        else if (!char.IsWhiteSpace((char)value) && !settings.font.HasCharacter((char)value))
                        { issues.Add(path + $" 缺字 U+{value:X4}"); }
                    }
                }
                var result = new Texture2D(width, height, TextureFormat.RGB24, false);
                result.ReadPixels(new Rect(0, 0, width, height), 0, 0);
                result.Apply();
                notes = issues.ToArray();
                return result;
            }
            finally
            {
                GL.PopMatrix();
                RenderTexture.active = previous;
                RenderTexture.ReleaseTemporary(surface);
                Object.DestroyImmediate(font);
            }
        }
    }
}
