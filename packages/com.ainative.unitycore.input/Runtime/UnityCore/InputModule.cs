#nullable enable
using System;
using System.Threading;
using AiNative.Unity.Input;
using AiNative.UnityCore.Exceptions;
using AiNative.UnityCore.Interfaces;
using Cysharp.Threading.Tasks;

namespace AiNative.UnityCore.Input
{
    public interface IPlayerInput
    {
        DeviceInput Current { get; }
    }

    /// <summary>仅托管设备实例的生命周期，采样和模拟推进由游戏显式执行。</summary>
    public sealed class InputModule : IModule, IPlayerInput
    {
        private readonly Func<DeviceInput> _create;
        private DeviceInput? _current;
        public InputModule(Func<DeviceInput> create) => _create = create;
        public DeviceInput Current => _current ?? throw new InvalidOperationException("Input is not initialized.");
        public string GetModuleName() => "AiNative.UnityCore.Input";
        public void OnRegister(ICore core) => core.RegisterInterface<IPlayerInput, InputModule>(this);

        public UniTask<UniCoreException?> Initialize(ICore core, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _current = _create();
            return UniTask.FromResult<UniCoreException?>(null);
        }

        public void AfterInitialize(ICore core) { }
        public UniTask<UniCoreException?> Start(ICore core, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return UniTask.FromResult<UniCoreException?>(null);
        }

        public void AfterStart(ICore core) { }
        public void Shut(ICore core)
        {
            _current?.Dispose();
            _current = null;
        }
    }
}
