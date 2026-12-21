#nullable enable
using System;
using System.Threading;
using AiNative.UnityCore.Exceptions;
using AiNative.UnityCore.TimeMachine;
using Cysharp.Threading.Tasks;

namespace AiNative.UnityCore.Interfaces
{
    /// <summary>Unity 应用服务的装配入口。仅支持主线程调用；生命周期与模块完成须由调用方保证回到主线程。</summary>
    public interface ICore
    {
        CoreState State { get; }
        bool IsRunning { get; }
        bool IsDevelopMode { get; }
        Logger.Logger Logger { get; }
        ITimeMachine TimeMachine { get; }

        /// <summary>仅停止时注册。OnRegister 失败会撤销本次提供和依赖的所有声明。</summary>
        ICore RegisterModule(IModule module);
        ICore RegisterInterface<TService, TModule>(TModule module) where TModule : class, IModule, TService;
        /// <summary>仅在 OnRegister 声明必需的服务接口。允许提供者后注册，RunAsync 在初始化前统一校验。</summary>
        ICore RequireModule<TService>() where TService : class;

        /// <summary>应用装配可查询接口。模块仅在 AfterInitialize 绑定已声明的依赖。</summary>
        T GetModule<T>() where T : class;
        ICore OnModulesInitException(Action<string, UniCoreException> callback);
        ICore OnModulesStartException(Action<string, UniCoreException> callback);

        /// <summary>运行时幂等；启动中重复调用失败。参数仅取消启动，成功后由 CloseAsync 控制生命周期。</summary>
        UniTask RunAsync(CancellationToken cancellationToken = default);
        /// <summary>立即停派发并取消启动，等待收尾；保留模块注册，重复关闭等待同一次操作。</summary>
        UniTask CloseAsync();
        /// <summary>关闭成功后重新初始化同一批实例。启动或关闭期间不得重启。</summary>
        UniTask RestartAsync(CancellationToken cancellationToken = default);
    }
}
