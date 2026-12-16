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
        internal Button Save { get; private set; } = null!;
        internal Button Load { get; private set; } = null!;
        private Text _status = null!;

        internal void InstallSaveButtons()
        {
            GridMenu.Place(selection, .025f, .38f, .32f, .97f);
            Save = GridMenu.AddButton(endTurn, "GridHud.Save", .33f, .18f, .455f, .82f);
            Load = GridMenu.AddButton(endTurn, "GridHud.Load", .465f, .18f, .59f, .82f);
            _status = new GameObject("Save status", typeof(RectTransform), typeof(Text)).GetComponent<Text>();
            _status.transform.SetParent(endTurn.transform.parent, false);
            _status.alignment = TextAnchor.MiddleLeft;
            _status.fontSize = 16;
            _status.raycastTarget = false;
            GridMenu.Place(_status, .025f, .02f, .32f, .38f);
        }

        internal void ShowSave(GridGameBootstrap board, bool en, bool ready)
        {
            bool available = ready && !board.SaveBusy;
            Save.interactable = available;
            Load.interactable = available && (board.CanDiscard || (!board.PositionPending && !board.SaveFailed));
            if (board.SaveBusy) { back.interactable = restart.interactable = endTurn.interactable = false; }
            Save.GetComponentInChildren<Text>().text = board.PositionPending || board.SaveFailed ?
                (en ? "Retry" : "重试") : (en ? "Save" : "保存");
            Load.GetComponentInChildren<Text>().text = board.CanDiscard ? (en ? "Discard & exit" : "放弃并离开") :
                (en ? "Load" : "读取");
            _status.text = board.SaveBusy ? (en ? "Working…" : "处理中…") :
                board.PositionPending ? (en ? "Loaded · retry continue" : "已读取，请重试续玩位置") :
                board.TurnStatus != AiNative.Save.SaveStatus.Success ? GridText.SaveError(board.TurnStatus, en) :
                board.Unsaved ? (en ? "Unsaved" : "未保存") :
                board.SaveNote == "saved" ? (en ? "Saved" : "已保存") :
                board.SaveNote == "loaded" ? (en ? "Loaded" : "已读取") : "";
        }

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
