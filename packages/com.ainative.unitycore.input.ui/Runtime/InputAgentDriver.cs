#if UNITY_EDITOR || AINATIVE_ACCEPTANCE
#nullable enable
using System;
using System.IO;
using UnityEngine;
using UnityEngine.InputSystem;

namespace AiNative.UnityCore.Input.UI
{
    public sealed partial class GameInput
    {
        public InputAgent? Agent { get; internal set; }
        public InputAgent EnableAgent()
        {
            if (Devices.IsDisposed || History == null) { throw new InvalidOperationException("Input unavailable"); }
            if (Agent != null) { throw new InvalidOperationException("Session already open"); }
            var driver = Events.GetComponent<InputAgentDriver>();
            if (driver == null) { driver = Events.gameObject.AddComponent<InputAgentDriver>(); }
            Agent = new InputAgent(this);
            driver.Open(Agent);
            return Agent;
        }
    }

    // 用户主动指定本地会话目录。只处理固定名称的信箱文件，不监听网络。
    [DefaultExecutionOrder(250)]
    public sealed class InputAgentDriver : MonoBehaviour
    {
        private InputAgent? _agent;
        private string? _directory;
        private string PathOf(string file) => Path.Combine(_directory!, file);

        internal void Open(InputAgent agent)
        {
            _agent = agent;
            _directory = null;
            enabled = true;
        }

        internal void Connect(string directory)
        {
            _directory = Path.GetFullPath(directory);
            Directory.CreateDirectory(_directory);
            using var file = File.Open(PathOf("ready"), FileMode.CreateNew, FileAccess.Write, FileShare.Read);
        }

        private void Update()
        {
            if (_agent == null || _agent.Closed) { enabled = false; return; }
            foreach (InputDevice device in InputSystem.devices)
            {
                if (device is Keyboard keyboard && keyboard.f12Key.wasPressedThisFrame)
                { _agent.Close("Reclaimed"); break; }
            }
            try
            {
                if (_directory != null && !_agent.Closed)
                {
                    if (File.Exists(PathOf("disconnect"))) { _agent.Close("Disconnected"); }
                    else if (_agent.Idle && File.Exists(PathOf("request.json")))
                    {
                        if (new FileInfo(PathOf("request.json")).Length > 65536) { throw new FormatException("RequestTooLarge"); }
                        string request = File.ReadAllText(PathOf("request.json"));
                        File.Delete(PathOf("request.json"));
                        _agent.Send(request);
                    }
                }
                _agent.Advance();
                if (_directory != null && !File.Exists(PathOf("reply.json")) && _agent.Receive(out string reply))
                {
                    File.WriteAllText(PathOf("reply.tmp"), reply);
                    File.Move(PathOf("reply.tmp"), PathOf("reply.json"));
                }
            }
            catch (Exception error)
            {
                _agent.Close("TransportError");
                Debug.LogWarning("Input session closed: " + error.GetType().Name);
            }
        }

        private void OnDisable() => _agent?.Dispose();
    }
}
#endif
