#nullable enable
using System.Linq;
using AiNative.Core;
using AiNative.Unity.Localization;
using AiNative.GridGame;
using AiNative.UnityCore.UI;
using UnityEngine;
using UnityEngine.UI;

namespace AiNative.Examples.GridGame.Play
{
    public sealed class GridHud : UIView
    {
        [SerializeField] private Text turn = null!;
        [SerializeField] private Text counters = null!;
        [SerializeField] private Text selection = null!;
        [SerializeField] private Button endTurn = null!;
        [SerializeField] private Button restart = null!;
        [SerializeField] internal Button back = null!;
        internal Button EndTurn => endTurn;
        internal Button Restart => restart;

        internal void Show(GameLanguage language, Observation<GridGameView> frame, int? id, string feedback, bool settled)
        {
            var view = frame.State;
            turn.text = GridText.Turn(language, view);
            counters.text = TextKeys.Counters(language, view.ActionPoints, frame.Tick);
            var unit = view.Units.FirstOrDefault(item => item.Id == id);
            string message = GridText.Feedback(language, feedback);
            selection.text = view.Winner.HasValue ? language[TextKeys.Returning] :
                unit == null ? message : TextKeys.Selected(language, unit.Side, unit.Id, unit.Health, message);
            endTurn.interactable = settled && !view.Winner.HasValue;
        }

        internal void SetConnected(bool connected)
        {
            back.interactable = connected;
            restart.interactable = connected;
            if (!connected) { endTurn.interactable = false; }
        }

        internal void ShowFailure(string message) => selection.text = message;
    }
}
