#nullable enable
using AiNative.UnityCore.UI;
using UnityEngine;
using UnityEngine.UI;

namespace AiNative.Examples.PhysicsPlay
{
    public sealed class SandboxFrontView : UIView
    {
        [SerializeField] internal GameObject menu = null!, lobby = null!, play = null!, dialog = null!;
        [SerializeField] internal Button single = null!, online = null!, connect = null!, disconnect = null!, back = null!;
        [SerializeField] internal Button create = null!, join = null!, copy = null!, leaveLobby = null!, leave = null!;
        [SerializeField] internal Button sphere = null!, box = null!, pushX = null!, pushY = null!, remove = null!;
        [SerializeField] internal Button randomPush = null!, autoPush = null!, prediction = null!;
        [SerializeField] internal Button pause = null!, restart = null!, confirm = null!, cancel = null!, drop = null!;
        [SerializeField] internal InputField host = null!, port = null!, code = null!, target = null!;
        [SerializeField] internal Text status = null!, room = null!, counters = null!, feedback = null!, question = null!;
        [SerializeField] internal Text lobbyUplink = null!, playUplink = null!;
        [SerializeField] internal Slider lobbyDelay = null!, playDelay = null!;
        [SerializeField] internal Slider lobbyDownlink = null!, playDownlink = null!;
        [SerializeField] internal Text lobbyDownlinkLabel = null!, playDownlinkLabel = null!;
        [SerializeField] internal Text lobbyDelayLabel = null!, playDelayLabel = null!;
        [SerializeField] internal GameObject arena = null!;
        [SerializeField] internal Button startMatch = null!, arenaLeave = null!, arenaPrediction = null!;
        [SerializeField] internal Button arenaJump = null!, arenaAuto = null!, arenaNetwork = null!;
        [SerializeField] internal GameObject arenaNetworkPanel = null!;
        [SerializeField] internal Slider arenaDelay = null!, arenaDownlink = null!;
        [SerializeField] internal Text arenaDelayLabel = null!, arenaDownlinkLabel = null!;
        [SerializeField] internal Text arenaStatus = null!, arenaFrames = null!;
        [SerializeField] internal Text[] lives = null!;
        [SerializeField] internal SandboxStick stick = null!;
    }
}
