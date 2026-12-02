using AiNative.UnityCore.UI;
using UnityEngine;
using UnityEngine.UI;

namespace AiNative.Examples.GridGame.Play
{
    public sealed class GridRemoteView : UIView
    {
        [SerializeField] internal Text turn, counters, status, room, question;
        [SerializeField] internal InputField host, port, code;
        [SerializeField] internal GameObject form, confirmation;
        [SerializeField] internal Button details, endTurn, back, connect, disconnect, create, join, copy, leave, confirm, cancel;
    }
}
