#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using AiNative.Config;
using AiNative.UnityCore.Assets;
using AiNative.UnityCore.Exceptions;
using AiNative.UnityCore.Interfaces;
using Cysharp.Threading.Tasks;
using UnityEngine;

namespace AiNative.UnityCore.Config
{
    public interface IConfigPreview
    {
        string MatchVersion { get; }
        string NextVersion { get; }
        void ReloadGameConfig();
    }

    public interface IConfig
    {
        ConfigSet Current { get; }
    }

    /// <summary>主线程装配。仅当分组、摘要和游戏校验全部成功时发布下一个版本。</summary>
    public sealed class ConfigModule : IModule, IConfig
    {
        private readonly int _schema;
        private readonly Action<ConfigSet> _validate;
        private readonly string[] _groups;
        private IAssets? _assets;
        private ConfigSet? _current;
        private int _generation;

        public ConfigModule(int schema, Action<ConfigSet> validate, params string[] groups)
        {
            _schema = schema;
            _validate = validate ?? throw new ArgumentNullException(nameof(validate));
            _groups = (string[])groups.Clone();
        }

        public ConfigSet Current => _current ?? throw new InvalidOperationException("No configuration loaded");
        public string GetModuleName() => "AiNative.UnityCore.Config";
        public void OnRegister(ICore core)
        {
            core.RegisterInterface<IConfig, ConfigModule>(this);
            core.RequireModule<IAssets>();
        }
        public UniTask<UniCoreException?> Initialize(ICore core, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            return UniTask.FromResult<UniCoreException?>(null);
        }

        public void AfterInitialize(ICore core) => _assets = core.GetModule<IAssets>();
        public UniTask<UniCoreException?> Start(ICore core, CancellationToken token) => Initialize(core, token);
        public void AfterStart(ICore core) { }

        /// <summary>桌面本机加载。调用方保留每局已经选定的版本。</summary>
        public ConfigSet Reload(string folder)
        {
            if (_assets == null) { throw new InvalidOperationException("Configuration module is not bound."); }
            int request = ++_generation;
            var plan = new ConfigPlan(File.ReadAllBytes(Path.Combine(folder, "manifest.json")), "client", _schema, _groups);
            var files = new Dictionary<string, byte[]>();
            foreach (string group in plan.Groups) { files.Add(group, File.ReadAllBytes(Path.Combine(folder, group + ".json"))); }
            return Publish(plan.Bind(files), request);
        }

        /// <summary>打包资源按目录地址加载，复制数据后立即归还租约。新的加载或关闭使旧请求失效。</summary>
        public async UniTask<ConfigSet> ReloadAssetsAsync(string prefix, CancellationToken token)
        {
            IAssets assets = _assets ?? throw new InvalidOperationException("Configuration module is not bound.");
            int request = ++_generation;
            async UniTask<byte[]> Read(string name)
            {
                using var lease = await assets.LoadAsync<TextAsset>(prefix + "/" + name, cancellationToken: token);
                token.ThrowIfCancellationRequested();
                if (request != _generation) { throw new OperationCanceledException(); }
                return lease.Value.bytes;
            }
            var plan = new ConfigPlan(await Read("manifest"), "client", _schema, _groups);
            var files = new Dictionary<string, byte[]>();
            foreach (string group in plan.Groups) { files.Add(group, await Read(group)); }
            return Publish(plan.Bind(files), request);
        }

        private ConfigSet Publish(ConfigSet next, int request)
        {
            _validate(next);
            if (request != _generation) { throw new OperationCanceledException(); }
            _current = next;
            return next;
        }

        public void Shut(ICore core)
        {
            _generation++;
            _assets = null;
            _current = null;
        }
    }
}
