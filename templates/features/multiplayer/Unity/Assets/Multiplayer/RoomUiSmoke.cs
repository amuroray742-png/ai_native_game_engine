#if ROOM_UI_SMOKE && UNITY_STANDALONE_OSX
using System;
using System.Globalization;
using System.IO;
using Cysharp.Threading.Tasks;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace GameRooms
{
    // Only compiled into players explicitly built for the two-process acceptance check.
    internal static class RoomUiSmoke
    {
        private static string directory, role;
        private static int initial, step;
        private static bool Host => role == "host";

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        private static void Launch()
        {
            string[] args = Environment.GetCommandLineArgs();
            string Option(string flag)
            {
                int index = Array.IndexOf(args, flag);
                return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
            }
            role = Option("-roomSmokeRole");
            if (role == null) { return; }
            directory = Option("-roomSmokeDirectory");
            initial = int.Parse(Option("-roomInitialScore"), CultureInfo.InvariantCulture);
            step = int.Parse(Option("-roomScoreStep"), CultureInfo.InvariantCulture);
            Run(Option("-roomPort")).Forget();
        }

        private static async UniTask Run(string port)
        {
            try
            {
                await Press("Single");
                await Score(initial);
                await Press("Add point");
                await Score(initial + step);
                await Press("ExitGame");
                await Press("Online");
                await Wait(() => Field<InputField>("Port") != null, "server field");
                Field<InputField>("Port").text = port;
                await Press("Connect");
                string previous = null;
                for (int round = 1; round <= 2; round++)
                {
                    string key = round.ToString(CultureInfo.InvariantCulture);
                    string code;
                    bool creator = Host == (round == 1);
                    if (creator)
                    {
                        await Press("Create");
                        await Wait(() => !string.IsNullOrEmpty(Field<Text>("RoomCode")?.text), "room code");
                        await Press("Copy");
                        code = GUIUtility.systemCopyBuffer;
                        Publish(key + "-room", code);
                        // Host-start rooms enable this button once the minimum player count is reached.
                        await Wait(() => Field<Button>("Add point") != null || Ready("StartRoom"), "start condition");
                        if (Ready("StartRoom")) { await Press("StartRoom"); }
                    }
                    else
                    {
                        await Wait(() => File.Exists(PathFor(key + "-room")), "host room code");
                        code = File.ReadAllText(PathFor(key + "-room"));
                        await Wait(() => Ready("Join"), "join button");
                        Field<InputField>("Code").text = code;
                        await Press("Join");
                    }
                    if (code == previous) { throw new InvalidOperationException("The second room reused the first room code."); }
                    previous = code;
                    await Score(initial);
                    await Barrier(key + "-ready");
                    if (Host) { await Press("Add point"); }
                    await Score(initial + step);
                    await Barrier(key + "-first-input");
                    if (!Host) { await Press("Add point"); }
                    await Score(initial + 2 * step);
                    await Barrier(key + "-second-input");
                    if (creator) { await Press("ExitGame"); }
                    await Wait(() => Ready("Create") && !Ready("Copy"), "return to lobby");
                    await Barrier(key + "-lobby");
                    Debug.Log($"Room UI smoke {role} round {round} ({(creator ? "created" : "joined")}): {initial} -> {initial + step} -> {initial + 2 * step}");
                }
                Publish(role + "-passed", "ok");
                Application.Quit(0);
            }
            catch (Exception error)
            {
                Debug.LogException(error);
                Publish(role + "-failed", error.ToString());
                Application.Quit(1);
            }
        }

        private static T Field<T>(string name) where T : Component => GameObject.Find(name)?.GetComponent<T>();
        private static bool Ready(string name)
        {
            var button = Field<Button>(name);
            return button != null && button.IsInteractable();
        }

        private static async UniTask Press(string name)
        {
            await Wait(() => Ready(name) && EventSystem.current != null, name);
            var button = Field<Button>(name);
            var pointer = new PointerEventData(EventSystem.current) { button = PointerEventData.InputButton.Left };
            var hits = new System.Collections.Generic.List<RaycastResult>();
            await Wait(() =>
            {
                pointer.position = RectTransformUtility.WorldToScreenPoint(null, button.transform.TransformPoint(
                    ((RectTransform)button.transform).rect.center));
                EventSystem.current.RaycastAll(pointer, hits);
                return hits.Count > 0 && ExecuteEvents.GetEventHandler<IPointerClickHandler>(hits[0].gameObject) == button.gameObject;
            }, "pointer access to " + name);
            ExecuteEvents.Execute(button.gameObject, pointer, ExecuteEvents.pointerClickHandler);
            await UniTask.Yield();
        }

        private static UniTask Score(int expected) =>
            Wait(() => Field<Text>("Score")?.text == expected.ToString(CultureInfo.InvariantCulture), "score " + expected);
        private static string PathFor(string name) => Path.Combine(directory, name);
        private static void Publish(string key, string value)
        {
            File.WriteAllText(PathFor(key + ".tmp"), value);
            File.Move(PathFor(key + ".tmp"), PathFor(key));
        }
        private static async UniTask Barrier(string key)
        {
            Publish(key + "-" + role, "ready");
            await Wait(() => File.Exists(PathFor(key + "-" + (Host ? "guest" : "host"))), key);
        }
        private static async UniTask Wait(Func<bool> condition, string waitingFor)
        {
            float deadline = Time.realtimeSinceStartup + 40;
            while (!condition())
            {
                if (Time.realtimeSinceStartup > deadline)
                { throw new TimeoutException("Waiting for " + waitingFor + ". Room status: " + Field<Text>("Status")?.text); }
                await UniTask.Yield();
            }
            Canvas.ForceUpdateCanvases();
        }
    }
}
#endif
