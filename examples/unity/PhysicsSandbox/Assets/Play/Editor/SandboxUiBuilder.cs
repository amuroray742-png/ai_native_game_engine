using System;
using System.Linq;
using AiNative.UnityCore.Assets.Editor;
using AiNative.UnityCore.UI;
using UnityEditor;
using UnityEngine;
using UnityEngine.UI;

namespace AiNative.Examples.PhysicsPlay.Editor
{
    public static class SandboxUiBuilder
    {
        private const string Directory = "Assets/Presentation/";
        private const int MaximumSimulatedDelayMilliseconds = 500;
        private const string MenuScene = "Assets/Scenes/PhysicsSandbox.unity";
        private static readonly Color Surface = new Color(.08f, .15f, .18f, .97f);
        private static readonly Color ActionColor = new Color(.13f, .33f, .35f);
        private static Font Font => Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf");

        [MenuItem("PhysicsSandbox/Rebuild menu and room views")]
        public static void BuildViews()
        {
            EditorBuildSettings.scenes = new[] { new EditorBuildSettingsScene(MenuScene, true) };
            var root = new GameObject("SandboxFrontView", typeof(RectTransform), typeof(CanvasGroup), typeof(SandboxFrontView));
            var rootRect = (RectTransform)root.transform;
            rootRect.anchorMin = Vector2.zero;
            rootRect.anchorMax = Vector2.one;
            rootRect.offsetMin = rootRect.offsetMax = Vector2.zero;
            var view = root.GetComponent<SandboxFrontView>();
            try
            {
                var safe = Stretch("SafeArea", root.transform);
                var visual = Stretch("Visual", safe);
                view.menu = Panel("Menu", visual, 360, 220, true);
                Label(view.menu, "Title", "四人球赛", 28, 22, 300, 48, 32);
                view.single = Button(view.menu, "Single", "单机游戏", 30, 92, 300);
                view.online = Button(view.menu, "Online", "联机游戏", 30, 146, 300);

                view.lobby = Panel("Lobby", visual, 474, 492, true);
                Label(view.lobby, "Title", "联机大厅", 20, 12, 180, 42, 26);
                view.back = Button(view.lobby, "Back", "返回菜单", 342, 15, 110);
                view.status = Label(view.lobby, "Status", "", 20, 65, 435, 32);
                Label(view.lobby, "Server", "服务器", 20, 105, 74, 34);
                view.host = Input(view.lobby, "Host", "127.0.0.1", 100, 105, 162);
                view.port = Input(view.lobby, "Port", "19082", 274, 105, 82);
                view.connect = Button(view.lobby, "Connect", "连接", 365, 105, 86);
                view.create = Button(view.lobby, "Create", "创建房间", 20, 162, 134);
                view.copy = Button(view.lobby, "Copy", "复制房间码", 164, 162, 140);
                view.disconnect = Button(view.lobby, "Disconnect", "断开连接", 315, 162, 137);
                view.room = Label(view.lobby, "RoomCode", "", 20, 210, 432, 40, 13);
                Label(view.lobby, "CodeLabel", "对方的房间码", 20, 255, 200, 26);
                view.code = Input(view.lobby, "Code", "", 20, 287, 295);
                view.join = Button(view.lobby, "Join", "加入房间", 326, 287, 125);
                view.leaveLobby = Button(view.lobby, "LeaveWaiting", "离开房间", 20, 341, 128);
                view.lobbyUplink = Label(view.lobby, "Uplink", "", 165, 341, 285, 36, 16);
                view.lobbyDelayLabel = Label(view.lobby, "DelayLabel", "", 20, 385, 150, 28, 15);
                view.lobbyDelay = DelaySlider(view.lobby, "Delay", 170, 385, 282);
                view.lobbyDownlinkLabel = Label(view.lobby, "DownlinkLabel", "", 20, 417, 150, 28, 15);
                view.lobbyDownlink = DelaySlider(view.lobby, "Downlink", 170, 417, 282);
                view.lobbyJitterLabel = Label(view.lobby, "JitterLabel", "", 20, 449, 150, 28, 15);
                view.lobbyJitter = DelaySlider(view.lobby, "Jitter", 170, 449, 282, maximumMilliseconds: 100);

                view.dialog = Panel("Confirmation", visual, 390, 158, true);
                view.question = Label(view.dialog, "Question", "", 20, 17, 350, 65, 21);
                view.cancel = Button(view.dialog, "Cancel", "取消", 20, 99, 165);
                view.confirm = Button(view.dialog, "Confirm", "确定", 204, 99, 165);
                AddArenaView(view);
                var fields = new SerializedObject(view);
                fields.FindProperty("_canvasGroup").objectReferenceValue = root.GetComponent<CanvasGroup>();
                fields.FindProperty("_safeArea").objectReferenceValue = safe;
                fields.FindProperty("_visual").objectReferenceValue = visual;
                fields.FindProperty("_defaultSelection").objectReferenceValue = view.single;
                fields.ApplyModifiedPropertiesWithoutUndo();
                view.lobby.SetActive(false);
                view.dialog.SetActive(false);
                var prefab = PrefabUtility.SaveAsPrefabAsset(root, Directory + "SandboxFrontView.prefab");
                var groups = AssetDatabase.LoadAssetAtPath<AssetGroups>(Directory + "ResourceGroups.asset");
                var hud = groups.Groups.Single(group => group.Id == "Hud");
                if (!hud.Assets.Any(address => address.Asset == prefab))
                { hud.Assets = hud.Assets.Append(new ResourceAddress { Asset = prefab }).ToArray(); }
                EditorUtility.SetDirty(groups);
            }
            finally { UnityEngine.Object.DestroyImmediate(root); }
            AssetDatabase.SaveAssets();
        }

        private static void AddArenaView(SandboxFrontView view)
        {
            view.startMatch = Button(view.lobby, "StartMatch", "开始球赛", 326, 287, 125);
            view.startMatch.gameObject.SetActive(false);
            var root = Stretch("Arena", view.menu.transform.parent);
            view.arena = root.gameObject;
            var header = Stretch("Scoreboard", root);
            header.anchorMin = new Vector2(0, 1);
            header.pivot = new Vector2(.5f, 1);
            header.gameObject.AddComponent<Image>().color = Surface;
            view.arenaStatus = Label(header.gameObject, "MatchStatus", "", 15, 2, 375, 32, 20);
            view.lives = new Text[4];
            for (int i = 0; i < view.lives.Length; i++)
            {
                var label = Label(header.gameObject, "Player" + (i + 1), "", 0, 0, 0, 30, 16);
                var rect = label.rectTransform;
                rect.anchorMin = new Vector2(i / 4f, 0);
                rect.anchorMax = new Vector2((i + 1) / 4f, 0);
                rect.pivot = new Vector2(.5f, 0);
                rect.anchoredPosition = new Vector2(0, 3);
                label.alignment = TextAnchor.MiddleCenter;
                view.lives[i] = label;
            }
            var controls = Rect("Controls", root);
            controls.anchorMin = controls.anchorMax = controls.pivot = new Vector2(1, 0);
            controls.anchoredPosition = new Vector2(-14, 14);
            controls.sizeDelta = new Vector2(116, 88);
            view.arenaPrediction = Button(controls.gameObject, "Prediction", "本地预测：开", 0, 0, 116);
            view.arenaLeave = Button(controls.gameObject, "Leave", "离开球赛", 0, 49, 116);

            var pad = Rect("Stick", root);
            pad.anchorMin = pad.anchorMax = pad.pivot = Vector2.zero;
            pad.anchoredPosition = new Vector2(20, 16);
            pad.sizeDelta = new Vector2(122, 122);
            var circle = AssetDatabase.GetBuiltinExtraResource<Sprite>("UI/Skin/Knob.psd");
            var ring = pad.gameObject.AddComponent<Image>();
            ring.sprite = circle;
            ring.color = new Color(.10f, .21f, .26f, .72f);
            view.stick = pad.gameObject.AddComponent<SandboxStick>();
            var thumb = Rect("Handle", pad);
            thumb.sizeDelta = new Vector2(48, 48);
            var knob = thumb.gameObject.AddComponent<Image>();
            knob.sprite = circle;
            knob.color = new Color(.54f, .93f, .93f, .96f);
            knob.raycastTarget = false;
            view.stick.knob = thumb;
            AddMatchActions(view);
            ConfigureMatchFrames(view);
            view.arena.SetActive(false);
        }

        private static void ConfigureMatchFrames(SandboxFrontView view)
        {
            var header = (RectTransform)view.arenaStatus.transform.parent;
            header.sizeDelta = new Vector2(0, 118);
            if (view.arenaFrames == null)
            { view.arenaFrames = Label(header.gameObject, "MatchFrames", "", 15, 38, 0, 47, 16); }
            view.arenaFrames.rectTransform.anchorMax = Vector2.one;
            view.arenaFrames.rectTransform.sizeDelta = new Vector2(-30, 47);
            ((RectTransform)view.arenaNetworkPanel.transform).anchoredPosition = new Vector2(-8, -120);
        }

        private static void AddMatchActions(SandboxFrontView view)
        {
            var controls = (RectTransform)view.arenaLeave.transform.parent;
            controls.sizeDelta = new Vector2(116, 139);
            view.arenaJump = Button(controls.gameObject, "Jump", "跳跃", 0, 99, 116);

            var tools = Rect("MatchTools", view.arena.transform);
            tools.anchorMin = tools.anchorMax = tools.pivot = Vector2.one;
            tools.anchoredPosition = new Vector2(-8, -2);
            tools.sizeDelta = new Vector2(225, 38);
            view.arenaAuto = Button(tools.gameObject, "Auto", "随机操作", 0, 0, 108);
            view.arenaNetwork = Button(tools.gameObject, "Network", "网络延迟", 117, 0, 108);

            var panel = Rect("DelaySettings", view.arena.transform);
            panel.anchorMin = panel.anchorMax = panel.pivot = Vector2.one;
            panel.sizeDelta = new Vector2(240, 175);
            view.arenaNetworkPanel = panel.gameObject;
            panel.gameObject.AddComponent<Image>().color = Surface;
            view.arenaDelayLabel = Label(panel.gameObject, "UplinkLabel", "", 12, 2, 215, 26, 15);
            view.arenaDelay = DelaySlider(panel.gameObject, "Uplink", 12, 27, 216);
            view.arenaDownlinkLabel = Label(panel.gameObject, "DownlinkLabel", "", 12, 59, 215, 26, 15);
            view.arenaDownlink = DelaySlider(panel.gameObject, "Downlink", 12, 84, 216);
            view.arenaJitterLabel = Label(panel.gameObject, "JitterLabel", "", 12, 116, 215, 26, 15);
            view.arenaJitter = DelaySlider(panel.gameObject, "Jitter", 12, 141, 216, maximumMilliseconds: 100);
            panel.gameObject.SetActive(false);
        }

        private static RectTransform Rect(string name, Transform parent)
        {
            var rect = new GameObject(parent.name + " " + name, typeof(RectTransform)).GetComponent<RectTransform>();
            rect.SetParent(parent, false);
            return rect;
        }

        private static RectTransform Stretch(string name, Transform parent)
        {
            var rect = Rect(name, parent);
            rect.anchorMin = Vector2.zero; rect.anchorMax = Vector2.one;
            rect.offsetMin = rect.offsetMax = Vector2.zero;
            return rect;
        }

        private static RectTransform Place(string name, Transform parent, float x, float y, float w, float h)
        {
            var rect = Rect(name, parent);
            rect.anchorMin = rect.anchorMax = rect.pivot = new Vector2(0, 1);
            rect.anchoredPosition = new Vector2(x, -y);
            rect.sizeDelta = new Vector2(w, h);
            return rect;
        }

        private static GameObject Panel(string name, Transform parent, int w, int h, bool center)
        {
            var rect = Place(name, parent, 16, 16, w, h);
            if (center) { rect.anchorMin = rect.anchorMax = rect.pivot = new Vector2(.5f, .5f); rect.anchoredPosition = Vector2.zero; }
            rect.gameObject.AddComponent<Image>().color = Surface;
            return rect.gameObject;
        }

        private static Text Label(GameObject parent, string name, string value, int x, int y, int w, int h, int size = 17)
        {
            var text = Place(name, parent.transform, x, y, w, h).gameObject.AddComponent<Text>();
            text.font = Font; text.fontSize = size; text.text = value;
            text.alignment = TextAnchor.MiddleLeft;
            text.raycastTarget = false;
            return text;
        }

        private static Button Button(GameObject parent, string name, string caption, int x, int y, int w)
        {
            var rect = Place(name, parent.transform, x, y, w, 38);
            var image = rect.gameObject.AddComponent<Image>();
            image.color = ActionColor;
            var button = rect.gameObject.AddComponent<Button>();
            button.targetGraphic = image;
            Label(rect.gameObject, "Label", caption, 0, 0, w, 38).alignment = TextAnchor.MiddleCenter;
            return button;
        }

        private static Slider DelaySlider(GameObject parent, string name, int x, int y, int width,
            int maximumMilliseconds = MaximumSimulatedDelayMilliseconds)
        {
            var root = Place(name, parent.transform, x, y, width, 28);
            root.gameObject.AddComponent<Image>().color = Color.clear;
            var track = Place("Track", root, 8, 11, width - 16, 6);
            track.gameObject.AddComponent<Image>().color = ActionColor;
            var fill = Stretch("Fill", track);
            fill.gameObject.AddComponent<Image>().color = new Color(.23f, .82f, .74f);
            var handle = Rect("Handle", track);
            handle.sizeDelta = new Vector2(16, 14);
            var thumb = handle.gameObject.AddComponent<Image>();
            var slider = root.gameObject.AddComponent<Slider>();
            slider.fillRect = fill;
            slider.handleRect = handle;
            slider.targetGraphic = thumb;
            slider.maxValue = maximumMilliseconds / 10;
            slider.wholeNumbers = true;
            return slider;
        }

        private static InputField Input(GameObject parent, string name, string value, int x, int y, int w)
        {
            var rect = Place(name, parent.transform, x, y, w, 38);
            var image = rect.gameObject.AddComponent<Image>();
            image.color = new Color(.15f, .21f, .24f);
            var input = rect.gameObject.AddComponent<InputField>();
            input.targetGraphic = image;
            input.textComponent = Label(rect.gameObject, "Value", value, 6, 0, w-12, 38, 16);
            input.text = value;
            return input;
        }
    }
}
