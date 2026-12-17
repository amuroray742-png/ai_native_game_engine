using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using AiNative.Save;
using AiNative.Save.Storage;
using AiNative.Save.Tools;
using UnityEditor;
using UnityEngine;

namespace AiNative.UnityCore.Save.Editor
{
    public sealed class PlayerSaveWindow : EditorWindow
    {
        private static ISaveRecipe recipe;
        private static string game;
        private SaveConsole commands;
        private FileSaveStore store;
        private string request = "{\"op\":\"construct\",\"profile\":\"player\",\"slot\":\"story\",\"point\":\"a\",\"field\":\"score\",\"value\":7}";
        private string response = "";
        private bool running;
        private Vector2 scroll;

        public static void Register(string gameId, ISaveRecipe rules)
        {
            game = SaveId.Check(gameId);
            recipe = rules;
        }

        [MenuItem("Tools/AI Native/Player Saves")]
        private static void ShowWindow() => GetWindow<PlayerSaveWindow>("Player Saves");

        private void OnGUI()
        {
            if (recipe == null)
            {
                EditorGUILayout.HelpBox("Register a game recipe in an Editor assembly to enable test saves.", MessageType.Info);
                return;
            }
            if (commands == null)
            {
                store = new FileSaveStore(Path.Combine(Application.persistentDataPath, "saves-test", game));
                commands = new SaveConsole(store, recipe);
            }
            EditorGUILayout.HelpBox("Isolated test saves. Only the test directory is writable.", MessageType.Info);
            using (new EditorGUI.DisabledScope(running || EditorApplication.isPlayingOrWillChangePlaymode))
            {
                EditorGUILayout.LabelField("JSON request");
                request = EditorGUILayout.TextArea(request, GUILayout.MinHeight(65));
                using (new EditorGUILayout.HorizontalScope())
                {
                    if (GUILayout.Button("Execute")) { Run(request); }
                    if (GUILayout.Button("Fields")) { Run("{\"op\":\"schema\"}"); }
                    if (GUILayout.Button("List player")) { Run("{\"op\":\"list\",\"profile\":\"player\"}"); }
                }
                if (GUILayout.Button("Play from requested test point")) { Run(request, true); }
                if (GUILayout.Button("Restore latest player backup…")) { Restore(false); }
                if (GUILayout.Button("Copy recoverable player data…")) { Restore(true); }
            }
            scroll = EditorGUILayout.BeginScrollView(scroll);
            EditorGUILayout.TextArea(response, GUILayout.ExpandHeight(true));
            EditorGUILayout.EndScrollView();
        }

        private async void Run(string input, bool play = false)
        {
            if (running) { return; }
            running = true;
            try
            {
                if (!play) { response = await commands.ExecuteAsync(input); return; }
                using var doc = JsonDocument.Parse(input);
                var root = doc.RootElement;
                string profile = SaveId.Check(root.GetProperty("profile").GetString());
                string slot = SaveId.Check(root.GetProperty("slot").GetString());
                string point = SaveId.Check(root.GetProperty("point").GetString());
                response = await commands.ExecuteAsync(JsonSerializer.Serialize(new { op = "validate", profile, slot, point }));
                using var result = JsonDocument.Parse(response);
                if (!result.RootElement.GetProperty("ok").GetBoolean() || EditorApplication.isPlayingOrWillChangePlaymode) { return; }
                SessionState.SetString("AiNative.Save.Start." + game, profile + "/" + slot + "/" + point);
                EditorApplication.EnterPlaymode();
            }
            catch (Exception e) { response = e.GetType().Name; }
            finally { running = false; if (this != null) { Repaint(); } }
        }

        private async void Restore(bool copy)
        {
            if (running) { return; }
            running = true;
            var rules = recipe;
            try
            {
                var last = store.InspectRecovery("player").Where(x => copy ? x.CopyOnly : x.Independent && !x.CopyOnly)
                    .OrderByDescending(x => x.Image.Revision).FirstOrDefault();
                if (last == null) { response = "No backup"; return; }
                var preview = await last.PreviewAsync(rules.Registry, rules.Migration);
                if (this == null || rules != recipe || EditorApplication.isPlayingOrWillChangePlaymode) { return; }
                if (preview != SaveStatus.Success) { response = preview.ToString(); return; }
                if (copy)
                {
                    string destination = FileSaveStore.RescuePrefix(last.Image.ProfileId) + Guid.NewGuid().ToString("N");
                    string detail = "Create " + destination + " from revision " + last.Image.Revision +
                        " without the following recycle bin entries?\n" + string.Join("\n", last.OmittedKeys);
                    if (!EditorUtility.DisplayDialog("Copy test player", detail, "Create copy", "Cancel")) { return; }
                    var result = await store.RescueConfirmedAsync(last, destination, rules.Registry, rules.Migration);
                    response = result.Status + " " + destination;
                }
                else if (EditorUtility.DisplayDialog("Restore test player", "Replace with revision " + last.Image.Revision + " (" + last.Image.CommitId + ")?", "Restore", "Cancel"))
                {
                    response = (await store.RestoreConfirmedAsync(last, rules.Registry, rules.Migration)).Status.ToString();
                }
            }
            catch (IOException) { response = "No accessible backup"; }
            catch (Exception error) { response = error.GetType().Name; }
            finally { running = false; if (this != null) { Repaint(); } }
        }
    }
}
