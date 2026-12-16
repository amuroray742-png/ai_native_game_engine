#nullable enable
using AiNative.UnityCore.UI;
using AiNative.UnityCore.Input.UI;
using AiNative.Unity.Localization;
using UnityEngine;
using UnityEngine.UI;

namespace AiNative.Examples.PhysicsPlay
{
    public sealed class SandboxFrontView : UIView
    {
        [SerializeField] internal GameObject menu = null!, lobby = null!, dialog = null!;
        [SerializeField] internal Button single = null!, online = null!, connect = null!, disconnect = null!, back = null!;
        [SerializeField] internal Button create = null!, join = null!, copy = null!, leaveLobby = null!;
        [SerializeField] internal Button confirm = null!, cancel = null!;
        [SerializeField] internal InputField host = null!, port = null!, code = null!;
        [SerializeField] internal Text status = null!, room = null!, question = null!;
        [SerializeField] internal Text lobbyUplink = null!;
        [SerializeField] internal Slider lobbyDelay = null!;
        [SerializeField] internal Slider lobbyDownlink = null!;
        [SerializeField] internal Text lobbyDownlinkLabel = null!;
        [SerializeField] internal Text lobbyDelayLabel = null!;
        [SerializeField] internal Slider lobbyJitter = null!;
        [SerializeField] internal Text lobbyJitterLabel = null!;
        [SerializeField] internal GameObject arena = null!;
        [SerializeField] internal Button startMatch = null!, arenaLeave = null!, arenaPrediction = null!;
        [SerializeField] internal Button arenaJump = null!, arenaAuto = null!, arenaNetwork = null!;
        [SerializeField] internal GameObject arenaNetworkPanel = null!;
        [SerializeField] internal Slider arenaDelay = null!, arenaDownlink = null!;
        [SerializeField] internal Text arenaDelayLabel = null!, arenaDownlinkLabel = null!;
        [SerializeField] internal Slider arenaJitter = null!;
        [SerializeField] internal Text arenaJitterLabel = null!;
        [SerializeField] internal Text arenaStatus = null!, arenaFrames = null!;
        [SerializeField] internal Text[] lives = null!;
        [SerializeField] internal SandboxStick stick = null!;
        internal Button Save { get; private set; } = null!;
        internal Button Resume { get; private set; } = null!;
        internal Button RetryOpen { get; private set; } = null!;
        internal Button Manual { get; private set; } = null!;
        internal Button Kickoff { get; private set; } = null!;
        internal Button Discard { get; private set; } = null!;
        internal Text MenuStatus { get; private set; } = null!;
        internal Text SaveStatus { get; private set; } = null!;

        internal void AddSaveControls()
        {
            ((RectTransform)menu.transform).sizeDelta = new Vector2(360, 338);
            Resume = AddButton(online, "MainMenu.Continue", 30, 200, 145);
            RetryOpen = AddButton(online, "MainMenu.RetryOpen", 30, 200, 145);
            Manual = AddButton(online, "MainMenu.LoadSave", 185, 200, 145);
            Kickoff = AddButton(online, "MainMenu.RestartSeed", 30, 252, 300);
            MenuStatus = StatusLabel(menu.transform, 30, 294, 300);
            Save = AddButton(arenaAuto, "Battle.Save", 117, 0, 108);
            SaveStatus = StatusLabel(arenaStatus.transform.parent, 15, 41, 345);
            SaveStatus.alignment = TextAnchor.MiddleLeft;
            Discard = AddButton(cancel, "ExitConfirm.Discard", 20, 150, 349);
        }

        private static Button AddButton(Button style, string id, int x, int y, int width)
        {
            Button button = LanguageButton.Create(style);
            button.name = id;
            ControlId.Assign(button, id);
            Place((RectTransform)button.transform, x, y, width);
            return button;
        }

        private static Text StatusLabel(Transform parent, int x, int y, int width)
        {
            var text = new GameObject("Save message", typeof(RectTransform), typeof(Text)).GetComponent<Text>();
            text.transform.SetParent(parent, false);
            text.alignment = TextAnchor.MiddleCenter;
            text.raycastTarget = false;
            text.fontSize = 16;
            Place(text.rectTransform, x, y, width);
            return text;
        }

        private static void Place(RectTransform rect, int x, int y, int width)
        {
            rect.anchorMin = rect.anchorMax = rect.pivot = new Vector2(0, 1);
            rect.anchoredPosition = new Vector2(x, -y);
            rect.sizeDelta = new Vector2(width, 38);
        }
    }
}
