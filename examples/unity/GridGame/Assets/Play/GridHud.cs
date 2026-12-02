#nullable enable
using System.Linq;
using AiNative.Core;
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

        internal void Show(Observation<GridGameView> frame, int? id, string feedback, bool settled)
        {
            var view = frame.State;
            turn.text = view.Winner.HasValue ? $"{view.Winner} 方胜利" : $"{view.ActiveSide} 方行动   /   第 {view.TurnIndex} 回合";
            counters.text = $"行动点 {view.ActionPoints}   ·   步数 {frame.Tick}";
            var unit = view.Units.FirstOrDefault(item => item.Id == id);
            selection.text = view.Winner.HasValue ? "即将返回主菜单" :
                unit == null ? feedback : $"{unit.Side}{unit.Id}    生命 {unit.Health}     {feedback}";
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
