using System.Globalization;
using System.Text.Json;
using AiNative.Hosting;
using AiNative.Unity;
using UnityEngine;
using UnityEngine.UI;

namespace ClickGame
{
    public sealed class ScoreScreen : GameSessionView
    {
        protected override void Start()
        {
            SetPlaying(false);
            GameClient.GameApplication.Open(this);
        }

        [SerializeField] private Button clickButton;
        [SerializeField] private Text scoreLabel;
        private readonly ScoreModule module = new ScoreModule();
        public override IGameModule Module => module;

        private void OnEnable() => clickButton.onClick.AddListener(AddPoint);
        private void OnDisable() => clickButton.onClick.RemoveListener(AddPoint);
        private void AddPoint() => Submit(JsonData.Write(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("type", "Click");
            writer.WriteEndObject();
        }));

        protected override void Present(JsonElement observation, JsonElement events) =>
            scoreLabel.text = observation.GetInt32().ToString(CultureInfo.InvariantCulture);

        protected override void SetPlaying(bool playing)
        {
            scoreLabel.gameObject.SetActive(playing);
            clickButton.gameObject.SetActive(playing);
        }

        protected override void SetInputEnabled(bool enabled) => clickButton.interactable = enabled;
    }
}
