#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using AiNative.Core;
using AiNative.GridGame;
using Cysharp.Threading.Tasks;
using UnityEngine;

namespace AiNative.Examples.GridGame.Play
{
    [RequireComponent(typeof(GridRemotePanel))]
    [DefaultExecutionOrder(100)]
    public sealed class GridRemoteController : MonoBehaviour
    {
        [SerializeField] private Camera boardCamera = null!;
        [SerializeField] private GridBoard board = null!;
        [SerializeField] private GridBoardArt art = null!;
        [SerializeField, Min(0)] private float secondsPerEvent = .18f;

        private readonly Queue<(long Tick, GridGameView View, IReadOnlyList<GameEvent> Events)> _updates = new();
        private GridUiApplication _app = null!;
        private GridRemotePanel _panel = null!;
        private GridGameView? _presented;
        private int? _selected;
        private float _startedAt;
        private bool _animating;
        internal GridUiApplication Application => _app;
        internal event Action? Changed;
        internal GridRemoteSession Session { get; private set; } = null!;
        internal GridBoard? Display { get; private set; }
        internal Camera BoardCamera => boardCamera;
        internal long? DisplayedTick { get; private set; }
        internal string? DisplayError { get; private set; }
        internal bool ShowsWinner => _presented?.Winner != null;
        internal string TurnText => _presented?.Winner != null ? $"{_presented.Winner} 方胜利" :
            _presented == null ? "双人对战" : $"{_presented.ActiveSide} 方行动   /   第 {_presented.TurnIndex} 回合";
        internal string Counters
        {
            get
            {
                if (_presented == null) { return ""; }
                string text = $"行动点 {_presented.ActionPoints}   ·   步数 {DisplayedTick}";
                var unit = _presented.Units.FirstOrDefault(item => item.Id == _selected);
                return unit == null ? text : $"{text}   ·   {unit.Side}{unit.Id} 生命 {unit.Health}";
            }
        }
        internal bool CanAct => Session?.CanSubmit == true && _updates.Count == 0 && _presented != null &&
            DisplayedTick == Session.Tick;

        private void OnEnable()
        {
            art.Validate();
            _panel = GetComponent<GridRemotePanel>();
            _app = FindFirstObjectByType<GridUiApplication>() ?? GridUiApplication.Create();
        }

        private void OnDisable()
        {
            if (Session != null)
            {
                Session.Frame -= ReceiveFrame;
                Session.Changed -= Refresh;
                Session.Dispose();
                Session = null!;
            }
            RemoveBoard();
        }

        private void Update()
        {
            if (Session == null)
            {
                if (!_app.Core.IsRunning) { DisplayError = _app.LastError?.Message; return; }
                Session = new GridRemoteSession(_app.Messages);
                Session.Frame += ReceiveFrame;
                Session.Changed += Refresh;
                Changed?.Invoke();
            }
            if (_app.OwnsBoard(_panel) && _app.TakeBoardClick(CanAct, out Vector2 screen))
            { HandlePointer(screen); }
            Present();
        }

        internal void HandlePointer(Vector2 screen)
        {
            if (!_app.OwnsBoard(_panel) || !_app.UI.TryGet<GridRemoteView>(out _, out _) || _app.BlocksPointer(screen)) { return; }
            Vector3 local = board.transform.InverseTransformPoint(boardCamera.ScreenToWorldPoint(screen));
            ChooseCell(new GridPosition(Mathf.FloorToInt(local.x + .5f), Mathf.FloorToInt(local.y + .5f)));
        }

        private void Refresh()
        {
            if (Session.View == null) { RemoveBoard(); }
            else if (!Session.HasBaseline)
            {
                // 连接切换或重新同步时，使旧的排队回调失效。
                _updates.Clear();
                _animating = false;
                _selected = null;
                if (_presented != null && Display != null) { Display.Draw(_presented, null, null, 1); }
            }
            Changed?.Invoke();
        }

        private void ReceiveFrame(bool baseline, IReadOnlyList<GameEvent> events)
        {
            DisplayError = null;
            var view = Session.View;
            if (view == null || !Session.Tick.HasValue) { RemoveBoard(); return; }
            if (baseline)
            {
                if (_app.OwnsBoard(_panel)) { _app.ResetBoard(); }
                RemoveBoard();
                Display = board.Stage(view, boardCamera, art);
                Display.gameObject.SetActive(true);
                Display.Fit(view, boardCamera);
                _presented = view;
                DisplayedTick = Session.Tick;
                return;
            }
            _updates.Enqueue((Session.Tick.Value, view, events));
        }

        private void Present()
        {
            if (Display == null || _presented == null) { return; }
            Display.Fit(_presented, boardCamera);
            if (_updates.Count == 0) { return; }
            var next = _updates.Peek();
            if (!_animating)
            {
                _animating = true;
                _startedAt = Time.unscaledTime;
            }
            float duration = next.Events.Count * secondsPerEvent;
            float progress = duration > 0 ? Mathf.Clamp01((Time.unscaledTime - _startedAt) / duration) : 1;
            Display.Draw(next.View, _selected, next.Events, progress);
            if (progress < 1) { return; }
            _updates.Dequeue();
            _animating = false;
            _presented = next.View;
            DisplayedTick = next.Tick;
            if (!CanAct) { _selected = null; }
            Changed?.Invoke();
            Display.Draw(_presented, _selected, null, 1);
        }

        private void RemoveBoard()
        {
            _updates.Clear();
            _animating = false;
            _selected = null;
            if (Display != null) { Display.Retire(); }
            Display = null;
            _presented = null;
            DisplayedTick = null;
        }

        internal void ChooseCell(GridPosition cell)
        {
            if (!CanAct) { return; }
            var input = GridBoardInput.Choose(_presented!, cell, _selected);
            if (input.SelectedUnit.HasValue) { _selected = input.SelectedUnit; }
            Display!.Draw(_presented, _selected, null, 1);
            if (input.Command != null) { Send(input.Command); }
            Changed?.Invoke();
        }

        internal void EndTurn()
        {
            if (CanAct) { Send(new EndTurn(_presented!.ActiveSide)); }
        }

        private void Send(GridCommand command)
        {
            var session = Session;
            session.SubmitAsync(command).Forget(error =>
            {
                if (ReferenceEquals(Session, session)) { DisplayError = error.Message; Changed?.Invoke(); }
            });
        }
    }
}
