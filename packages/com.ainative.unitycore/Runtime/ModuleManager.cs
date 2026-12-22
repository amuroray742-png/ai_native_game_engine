#nullable enable
using System;
using System.Collections.Generic;
using System.Text;
using AiNative.UnityCore.Exceptions;
using AiNative.UnityCore.Interfaces;

namespace AiNative.UnityCore
{
    internal sealed class ModuleManager
    {
        private sealed class Registration
        {
            internal readonly IModule Module;
            internal readonly List<Type> Provides = new List<Type>();
            internal readonly List<Type> Requires = new List<Type>();

            private readonly int _number;

            internal Registration(IModule module, int number)
            {
                Module = module;
                _number = number;
            }

            internal string Label => $"#{_number} {Name}";
            internal string Name = string.Empty;
        }

        private readonly Dictionary<Type, Registration> _services = new Dictionary<Type, Registration>();
        private readonly List<Registration> _modules = new List<Registration>();
        private Registration? _registering;
        private bool _collecting;
        private Registration? _binding;
        private Registration[] _order = Array.Empty<Registration>();
        internal IReadOnlyList<string> StartOrder { get; private set; } = Array.Empty<string>();

        internal void Register(ICore core, IModule module)
        {
            if (module == null) { throw new ArgumentNullException(nameof(module)); }
            if (_registering != null) { throw new InvalidOperationException("Nested module registration is not allowed."); }
            if (_modules.Exists(item => ReferenceEquals(item.Module, module)))
            {
                throw new InvalidOperationException("This module instance is already registered.");
            }
            // 声明成功后再一起发布，失败时不留下接口或依赖。
            var candidate = new Registration(module, _modules.Count + 1);
            _registering = candidate;
            try
            {
                // 模块代码只在注册保护范围内执行。校验和排序使用快照，不能回调外部代码。
                candidate.Name = module.GetModuleName();
                _collecting = true;
                module.OnRegister(core);
            }
            finally
            {
                _collecting = false;
                _registering = null;
            }
            foreach (Type service in candidate.Provides)
            {
                _services.Add(service, candidate);
            }
            _modules.Add(candidate);
            _order = Array.Empty<Registration>();
            StartOrder = Array.Empty<string>();
        }

        internal void RegisterInterface<TService, TModule>(TModule module) where TModule : class, IModule, TService
        {
            if (!_collecting || _registering == null || !ReferenceEquals(_registering.Module, module))
            {
                throw new InvalidOperationException("Declare interfaces for this module inside its OnRegister callback.");
            }
            Type service = typeof(TService);
            if (!service.IsInterface) { throw new ArgumentException($"Expected a service interface, received {service}."); }
            if (_services.TryGetValue(service, out var previous) || _registering.Provides.Contains(service))
            {
                throw new UniCoreException($"Service {service} provided by both {(previous ?? _registering).Name} and {_registering.Name}.",
                    ErrorCode.ErrorModuleSameInterfaceExists);
            }
            _registering.Provides.Add(service);
        }

        internal void Require<TService>() where TService : class
        {
            if (!_collecting || _registering == null)
            {
                throw new InvalidOperationException("Declare dependencies inside OnRegister.");
            }
            Type service = typeof(TService);
            if (!service.IsInterface) { throw new ArgumentException($"Expected a service interface, received {service}."); }
            if (!_registering.Requires.Contains(service)) { _registering.Requires.Add(service); }
        }

        internal T Get<T>(CoreState state) where T : class
        {
            if (_binding != null)
            {
                if (!_binding.Requires.Contains(typeof(T)))
                {
                    throw new InvalidOperationException($"{_binding.Name} did not declare required service {typeof(T)}.");
                }
            }
            else if (_registering != null || (state != CoreState.Stopped && state != CoreState.Running))
            {
                throw new InvalidOperationException("Resolve services during application assembly or AfterInitialize.");
            }
            if (_services.TryGetValue(typeof(T), out var service)) { return (T)service.Module; }
            throw new InvalidOperationException($"Required module interface {typeof(T)} is not registered.");
        }

        internal void Bind(ICore core, IModule module)
        {
            _binding = _modules.Find(item => ReferenceEquals(item.Module, module));
            try { module.AfterInitialize(core); }
            finally { _binding = null; }
        }

        internal IModule[] GetStartOrder()
        {
            if (_registering != null) { throw new InvalidOperationException("Cannot start inside OnRegister."); }
            foreach (var module in _modules)
            {
                foreach (Type service in module.Requires)
                {
                    if (!_services.ContainsKey(service))
                    {
                        throw new UniCoreException($"{module.Name} requires missing service {service}.",
                            ErrorCode.ErrorModuleMissingService);
                    }
                }
            }

            // 每次从注册表头重选。刚满足依赖的早期模块可排在原本已就绪的晚期模块之前。
            var ordered = new IModule[_modules.Count];
            var registrations = new Registration[_modules.Count];
            var names = new string[_modules.Count];
            var ready = new HashSet<Registration>();
            for (int i = 0; i < ordered.Length; i++)
            {
                var next = _modules.Find(item => !ready.Contains(item)
                    && item.Requires.TrueForAll(service => ready.Contains(_services[service])));
                if (next == null) { throw DescribeCycle(ready); }
                ready.Add(next);
                registrations[i] = next;
                ordered[i] = next.Module;
                names[i] = next.Name;
            }
            _order = registrations;
            StartOrder = Array.AsReadOnly(names);
            return ordered;
        }

        internal string DescribeOrder()
        {
            if (_order.Length == 0)
            {
                return string.Empty;
            }
            var text = new StringBuilder("Among ready modules, earliest registered wins. # = registration number.");
            for (int i = 0; i < _order.Length; i++)
            {
                Registration node = _order[i];
                text.AppendLine().Append(i + 1).Append(". ").Append(node.Label);
                foreach (Type service in node.Provides)
                {
                    text.AppendLine().Append("   provides ").Append(service);
                }
                foreach (Type service in node.Requires)
                {
                    text.AppendLine().Append("   requires ").Append(service).Append(" -> ").Append(_services[service].Label);
                }
            }
            return text.ToString();
        }

        private UniCoreException DescribeCycle(HashSet<Registration> ready)
        {
            // 无就绪候选时，每个剩余节点都至少依赖一个剩余节点。去掉走入环前的路径。
            var path = new List<Registration>();
            var edges = new List<string>();
            var current = _modules.Find(item => !ready.Contains(item))!;
            while (!path.Contains(current))
            {
                path.Add(current);
                Type service = current.Requires.Find(type => !ready.Contains(_services[type]))!;
                edges.Add($"{current.Name} --{service}--> ");
                current = _services[service];
            }
            int start = path.IndexOf(current);
            string cycle = string.Concat(edges.GetRange(start, edges.Count - start)) + current.Name;
            return new UniCoreException("Service dependency cycle: " + cycle, ErrorCode.ErrorModuleCycle);
        }
    }
}
