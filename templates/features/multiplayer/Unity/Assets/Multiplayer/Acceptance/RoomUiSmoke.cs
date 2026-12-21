#if ROOM_UI_SMOKE && UNITY_STANDALONE_OSX
using System;
using System.Globalization;
using AiNative.Unity.Multiplayer.Acceptance;
using Cysharp.Threading.Tasks;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace GameRooms
{
    // 仅在显式为双进程验收构建的 Player 中编译。
    internal static class RoomUiSmoke
    {
        private static string role;
        private static TwoClientRun clients;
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
            clients = new TwoClientRun(Option("-roomSmokeDirectory"), role, Host ? "guest" : "host", Wait);
            initial = int.Parse(Option("-roomInitialScore"), CultureInfo.InvariantCulture);
            step = int.Parse(Option("-roomScoreStep"), CultureInfo.InvariantCulture);
            Run(Option("-roomPort")).Forget();
        }

        private static async UniTask Run(string port)
        {
            try
            {
                await Press("Single");
                await Wait(() => Ready("Add point") || ChallengeReady(), "game controls");
                bool challenge = ChallengeReady();
                if (challenge)
                {
                    await Press(Primary());
                    await Wait(() => Progress() > -200f, "local movement");
                }
                else
                {
                    await Score(initial);
                    await Press("Add point");
                    await Score(initial + step);
                }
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
                        clients.Publish(key + "-room", code);
                        // 人数达到下限后，由房主手动开局的房间会启用此按钮。
                        await Wait(() => Field<Button>("Add point") != null || ChallengeReady() || Ready("StartRoom"), "start condition");
                        if (Ready("StartRoom")) { await Press("StartRoom"); }
                    }
                    else
                    {
                        code = await clients.ReadAsync(key + "-room");
                        await Wait(() => Ready("Join"), "join button");
                        Field<InputField>("Code").text = code;
                        await Press("Join");
                    }
                    if (code == previous) { throw new InvalidOperationException("The second room reused the first room code."); }
                    previous = code;
                    if (challenge)
                    {
                        await Wait(ChallengeReady, "remote controls");
                        await clients.BarrierAsync(key + "-ready");
                        if (creator) { await Accepted(Primary()); }
                        await Wait(() => Progress() > -200f, "host movement");
                        float first = Progress();
                        await clients.BarrierAsync(key + "-first-input");
                        if (!creator) { await Accepted(Ready("Left") ? "Left" : Primary()); }
                        await Wait(() => Progress() > first, "guest movement");
                        await clients.BarrierAsync(key + "-second-input");
                    }
                    else
                    {
                        await Score(initial);
                        await clients.BarrierAsync(key + "-ready");
                        if (Host) { await Press("Add point"); }
                        await Score(initial + step);
                        await clients.BarrierAsync(key + "-first-input");
                        if (!Host) { await Press("Add point"); }
                        await Score(initial + 2 * step);
                        await clients.BarrierAsync(key + "-second-input");
                    }
                    if (creator) { await Press("ExitGame"); }
                    await Wait(() => Ready("Create") && !Ready("Copy"), "return to lobby");
                    await clients.BarrierAsync(key + "-lobby");
                    Debug.Log($"Room UI smoke {role} round {round} passed.");
                }
                clients.Publish(role + "-passed", "ok");
                Application.Quit(0);
            }
            catch (Exception error)
            {
                Debug.LogException(error);
                clients.Publish(role + "-failed", error.ToString());
                Application.Quit(1);
            }
        }

        private static async UniTask Accepted(string action)
        {
            var session = UnityEngine.Object.FindFirstObjectByType<RoomApplication>().SmokeSession;
            bool? accepted = null;
            void Answer(long sequence, bool ok, long? tick) => accepted = ok;
            session.InputResult += Answer;
            try
            {
                await Press(action);
                await Wait(() => accepted.HasValue, "server receipt");
                if (accepted != true) { throw new InvalidOperationException("Server rejected " + action); }
            }
            finally { session.InputResult -= Answer; }
        }

        private static bool ChallengeReady() => Field<RectTransform>("Token") != null &&
            (Ready("Take 2") || Ready("Right") || Ready("Push"));
        private static string Primary() => Ready("Take 2") ? "Take 2" : Ready("Right") ? "Right" : "Push";
        private static float Progress() => Field<RectTransform>("Token").anchoredPosition.x;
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
        private static async UniTask Wait(Func<bool> condition, string waitingFor)
        {
            await TwoClientRun.WaitUntilAsync(condition, waitingFor, 40, () => "Room status: " + Field<Text>("Status")?.text);
            Canvas.ForceUpdateCanvases();
        }
    }
}
#endif
