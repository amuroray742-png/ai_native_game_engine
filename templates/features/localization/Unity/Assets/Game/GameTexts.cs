using AiNative.Unity.Localization;
using UnityEngine;
using UnityEngine.UI;

namespace Game
{
    // Add this component to a Canvas and assign two labels plus a button.
    public sealed class GameTexts : MonoBehaviour
    {
        [SerializeField] private Text greeting;
        [SerializeField] private Text score;
        [SerializeField] private Button language;
        private readonly StaticLabels _labels = new();
        private GameLanguage _texts;
        private int _score;

        private void OnEnable()
        {
            _texts = new GameLanguage("Unity");
            _labels.Bind(_texts, greeting, TextKeys.Hello);
            _texts.Changed += Refresh;
            language.onClick.AddListener(_texts.SelectNext);
            Refresh();
        }

        public void ShowScore(int value)
        {
            _score = value;
            if (_texts != null) { Refresh(); }
        }

        private void Refresh()
        {
            score.text = TextKeys.Score(_texts, _score);
            _texts.ShowNext(language, TextKeys.LanguageName);
        }

        private void OnDisable()
        {
            _labels.Clear();
            if (_texts == null) { return; }
            if (language != null) { language.onClick.RemoveListener(_texts.SelectNext); }
            _texts.Changed -= Refresh;
            _texts.Dispose();
            _texts = null;
        }
    }
}
