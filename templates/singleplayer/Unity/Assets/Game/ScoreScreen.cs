using System.Globalization;
using System.IO;
using AiNative.Hosting;
using AiNative.Unity;
using UnityEngine;
using UnityEngine.UI;

namespace ClickGame
{
    public sealed class ScoreScreen : PlaySceneHost<Click, int>
    {
        [SerializeField] private Button clickButton;
        [SerializeField] private Text scoreLabel;

        protected override void ConnectScene()
        {
            var module = new ScoreModule();
            string path = Path.Combine(Application.streamingAssetsPath, "game.scenario.json");
            var scenario = new GameRegistry(module).ReadScenario(JsonData.Parse(File.ReadAllBytes(path)));
            Host.Replace(() => module.CreatePlay(scenario.Configuration, 0));
            scoreLabel.text = Host.Sequential.Presented.State.ToString(CultureInfo.InvariantCulture);
            clickButton.onClick.AddListener(ClickButton);
        }

        private void ClickButton()
        {
            Host.Submit(new Click());
            Host.AdvanceManual();
            PresentFrame();
        }

        protected override void PresentFrame()
        {
            var queue = Host.Sequential;
            for (var frame = queue.BeginNext(); frame != null; frame = queue.BeginNext())
            {
                scoreLabel.text = frame.Observation.State.ToString(CultureInfo.InvariantCulture);
                queue.Complete(frame);
            }
        }

        protected override void DisconnectScene() => clickButton.onClick.RemoveListener(ClickButton);
    }
}
