using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;
using UnityEngine.UI;
using Object = UnityEngine.Object;

namespace AiNative.Unity.Localization.Editor
{
    public sealed class BindingCandidate
    {
        public Component Label;
        public string Original, Key;
        public string[] Options;
        public string Location => Label == null ? "(已移除)" : AnimationUtility.CalculateTransformPath(Label.transform, null);
    }

    public static class BindingMigration
    {
        public static IEnumerable<BindingCandidate> Scan(GameObject root, EditorRow[] rows)
        {
            var index = rows.Where(row => (row.parameters == null || row.parameters.Length == 0) &&
                row.words.All(word => word == null || !word.Contains("{"))).SelectMany(row =>
                row.words.Where(value => !string.IsNullOrWhiteSpace(value)).Select(value => (value, row.id)))
                .ToLookup(pair => pair.value, pair => pair.id);
            foreach (Component label in root.GetComponentsInChildren<Component>(true))
            {
                if (label == null || label.GetComponentInParent<InputField>(true) != null ||
                    label.GetComponentsInParent<Component>(true).Any(c => c != null && c.GetType().Name == "TMP_InputField") ||
                    label.GetComponent<LocalizedLabel>() != null || label.GetComponent("LocalizedTmp") != null) { continue; }
                string text = Value(label);
                if (string.IsNullOrWhiteSpace(text)) { continue; }
                var options = index[text].Distinct().OrderBy(key => key).ToArray();
                yield return new BindingCandidate { Label = label, Original = text, Options = options,
                    Key = options.Length == 1 ? options[0] : "" };
            }
        }

        private static string Value(Component component)
        {
            if (component is Text text) { return text.text; }
            if (component.GetType().FullName is "TMPro.TextMeshProUGUI" or "TMPro.TextMeshPro")
            { return component.GetType().GetProperty("text")?.GetValue(component) as string; }
            return null;
        }

        public static int Apply(IEnumerable<BindingCandidate> choices)
        {
            if (EditorApplication.isPlaying) { throw new InvalidOperationException("请在编辑模式执行迁移"); }
            Undo.IncrementCurrentGroup();
            int group = Undo.GetCurrentGroup();
            Undo.SetCurrentGroupName("批量绑定文案");
            int count = 0;
            try
            {
                foreach (var choice in choices.Where(c => !string.IsNullOrEmpty(c.Key)))
                {
                    var label = choice.Label;
                    if (label == null || EditorUtility.IsPersistent(label) || Value(label) != choice.Original)
                    { throw new InvalidOperationException("请在场景或预制体编辑模式重新扫描"); }
                    var go = label.gameObject;
                    var type = label is Text ? typeof(LocalizedLabel) :
                        Type.GetType("AiNative.Unity.Localization.TMP.LocalizedTmp, AiNative.Unity.Localization.TMP", true);
                    if (go.GetComponent(type) != null) { continue; }
                    var binding = Undo.AddComponent(go, type);
                    var serialized = new SerializedObject(binding);
                    serialized.FindProperty("Key").stringValue = choice.Key;
                    serialized.ApplyModifiedProperties();
                    PrefabUtility.RecordPrefabInstancePropertyModifications(binding);
                    count++;
                }
                Undo.CollapseUndoOperations(group);
                return count;
            }
            catch
            {
                Undo.RevertAllDownToGroup(group);
                throw;
            }
        }
    }
}
