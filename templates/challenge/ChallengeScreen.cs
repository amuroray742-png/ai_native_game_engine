using System.Text.Json;
using AiNative.Hosting;
using AiNative.Unity;
using UnityEngine;
using UnityEngine.UI;

namespace Challenge
{
    public sealed class ChallengeScreen : GameSessionView
    {
        protected override void Start()
        {
            SetPlaying(false);
            GameClient.GameApplication.Open(this);
        }

        [SerializeField] private Button clickButton;
        [SerializeField] private Text scoreLabel;
        private Button _right;
        private RectTransform _marker;
        private int _turn;
        private readonly ChallengeModule _module = new ChallengeModule();
        public override IGameModule Module => _module;

        private void Awake()
        {
            _right = Instantiate(clickButton, clickButton.transform.parent);
            ConfigureButton(clickButton, Round.Left, -116);
            ConfigureButton(_right, Round.Right, 116);
            clickButton.onClick.AddListener(() => Play(false));
            _right.onClick.AddListener(() => Play(true));
            scoreLabel.fontSize = 23;
            scoreLabel.rectTransform.sizeDelta = new Vector2(580, 122);
            scoreLabel.rectTransform.anchoredPosition = new Vector2(0, 90);
            var track = new GameObject("Track", typeof(RectTransform), typeof(Image)).GetComponent<Image>();
            track.transform.SetParent(scoreLabel.transform, false);
            track.color = new Color(.14f, .27f, .38f);
            track.rectTransform.sizeDelta = new Vector2(418, 8);
            track.rectTransform.anchoredPosition = new Vector2(0, -78);
            var token = new GameObject("Token", typeof(RectTransform), typeof(Image)).GetComponent<Image>();
            token.transform.SetParent(track.transform, false);
            token.color = new Color(.15f, .95f, .75f);
            _marker = token.rectTransform;
            _marker.sizeDelta = new Vector2(18, 18);
            SetPlaying(false);
        }

        private static void ConfigureButton(Button button, string title, float x)
        {
            button.name = title;
            button.GetComponentInChildren<Text>().text = title;
            ((RectTransform)button.transform).anchoredPosition = new Vector2(x, -57);
        }

        protected override void ConfigureLocal(IHostedGame game) => ((ChallengeSession)game).LocalHotSeat = true;

        private void Play(bool right)
        {
            if (LocalFinished) { StartLocal(); return; }
            Submit(ChallengeModule.Encode(new Choice(_turn, right)));
        }

        protected override void Present(JsonElement observation, JsonElement events)
        {
            _turn = observation.GetProperty("turn").GetInt32();
            int position = observation.GetProperty("position").GetInt32();
            int goal = observation.GetProperty("goal").GetInt32();
            int remaining = observation.GetProperty("remaining").GetInt32();
            string result = observation.GetProperty("result").GetString();
            string info = $"Player {_turn + 1}   /   {remaining} left";
            if (Module.Timing.TicksPerSecond > 0)
            {
                info = $"{position} / {goal}    {remaining / (float)Module.Timing.TicksPerSecond:0.0}s";
                if (Module.Id == "relay-run") { info += _turn == 0 ? "    RIGHT" : "    LEFT"; }
            }
            scoreLabel.text = Round.Objective + "\n" + (result.Length > 0 ? result : info);
            _marker.anchoredPosition = new Vector2(Mathf.Lerp(-200, 200, position / (float)goal), 0);
        }

        protected override void SetPlaying(bool playing)
        {
            scoreLabel.gameObject.SetActive(playing);
            clickButton.gameObject.SetActive(playing);
            _right.gameObject.SetActive(playing);
        }

        protected override void SetInputEnabled(bool enabled)
        {
            clickButton.interactable = _right.interactable = enabled || LocalFinished;
            clickButton.GetComponentInChildren<Text>().text = LocalFinished ? "Restart" : Round.Left;
            _right.GetComponentInChildren<Text>().text = LocalFinished ? "Restart" : Round.Right;
        }
    }
}
