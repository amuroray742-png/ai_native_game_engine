#nullable enable
using AiNative.UnityCore.UI;
using UnityEngine;
using UnityEngine.UI;

namespace AiNative.Examples.PhysicsPlay
{
    public sealed class SandboxFrontView : UIView
    {
        [SerializeField] internal GameObject menu = null!, lobby = null!, dialog = null!;
        [SerializeField] internal Button single = null!, online = null!, connect = null!, disconnect = null!, back = null!;
        [SerializeField] internal Button create = null!, join = null!, copy = null!, leaveLobby = null!;
        [SerializeField] internal Button confirm = null!, cancel = null!;
        [SerializeField] internal InputField host = null!, port = null!, code = null!;
        [SerializeField] internal Text status = null!, room = null!, question = null!;
        [SerializeField] internal Text lobbyUplink = null!;
        [SerializeField] internal Slider lobbyDelay = null!;
        [SerializeField] internal Slider lobbyDownlink = null!;
        [SerializeField] internal Text lobbyDownlinkLabel = null!;
        [SerializeField] internal Text lobbyDelayLabel = null!;
        [SerializeField] internal Slider lobbyJitter = null!;
        [SerializeField] internal Text lobbyJitterLabel = null!;
        [SerializeField] internal GameObject arena = null!;
        [SerializeField] internal Button startMatch = null!, arenaLeave = null!, arenaPrediction = null!;
        [SerializeField] internal Button arenaJump = null!, arenaAuto = null!, arenaNetwork = null!;
        [SerializeField] internal GameObject arenaNetworkPanel = null!;
        [SerializeField] internal Slider arenaDelay = null!, arenaDownlink = null!;
        [SerializeField] internal Text arenaDelayLabel = null!, arenaDownlinkLabel = null!;
        [SerializeField] internal Slider arenaJitter = null!;
        [SerializeField] internal Text arenaJitterLabel = null!;
        [SerializeField] internal Text arenaStatus = null!, arenaFrames = null!;
        [SerializeField] internal Text[] lives = null!;
        [SerializeField] internal SandboxStick stick = null!;
    }
}
