#nullable enable
using System;
using System.Collections.Generic;
using AiNative.Core;
using AiNative.GridGame;
using AiNative.GridGame.Multiplayer.Protocol;
using AiNative.Multiplayer.Protocol.Wire;
using AiNative.Unity.Multiplayer;
using AiNative.UnityCore.Network;
using Cysharp.Threading.Tasks;

namespace AiNative.Examples.GridGame.Play
{
    public sealed class GridRemoteSession : RoomClientSession
    {
        private GridRemoteBoard? _board;
        private IReadOnlyList<GameEvent> _events = Array.Empty<GameEvent>();
        public GridRemoteSession(IMessageClient client) : base(client, "grid-game", "1") { }
        protected override string PayloadError => "InvalidGridPayload";
        public GridGameView? View { get; private set; }
        public bool CanSubmit => CanSendCommand && View != null && Seat == (View.ActiveSide == Side.A ? 0 : 1);
        public event Action<bool, IReadOnlyList<GameEvent>>? Frame;

        public UniTask SubmitAsync(GridCommand command)
        {
            if (!CanSubmit) { throw new InvalidOperationException("Waiting for a synchronized turn."); }
            return SendCommandAsync(GridWire.EncodeCommand(command));
        }

        protected override void ResetView() { _board = null; View = null; }
        protected override void ReadSnapshot(RoomSnapshot snapshot)
        {
            var board = new GridRemoteBoard(GridWire.ReadBoard(snapshot.Configuration));
            var view = snapshot.TickNull ? null : board.Read(GridWire.ReadObservation(snapshot.Observation), View);
            _board = board;
            View = view;
        }

        protected override void AfterSnapshot() => Frame?.Invoke(true, Array.Empty<GameEvent>());
        protected override void ReadUpdate(StateUpdate update)
        {
            var view = _board!.Read(GridWire.ReadObservation(update.Observation), View);
            _events = GridWire.ReadEvents(update.Events);
            View = view;
        }

        protected override void AfterUpdate() => Frame?.Invoke(false, _events);
    }
}
