using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using UCCP.Core.Contracts.Context;
using UCCP.Core.Contracts.Descriptors;
using UCCP.Core.Contracts.Execution;
using UCCP.Core.Contracts.Security;
using UCCP.Core.Contracts.Storage;
using UCCP.Runtime;
using UCCP.Runtime.Approval;
using UCCP.Runtime.Context;
using UCCP.Runtime.Registry;
using UCCP.Runtime.Security;
using UCCP.Runtime.Storage;

namespace UCCP.Extensions.DependencyInjection
{
    /// <summary>
    /// Fluent configuration for <see cref="UccpServiceCollectionExtensions.AddUccp"/>. Every component is registered
    /// as a singleton with <c>TryAdd</c> semantics, so services registered before <c>AddUccp</c> (for example a SQL
    /// Server <see cref="IIdempotencyStore"/>, <see cref="IContextHandleStore"/>, <see cref="IApprovalTicketStore"/>
    /// or <see cref="IAuditSink"/>) are picked up automatically and explicit registrations always win.
    /// </summary>
    public sealed class UccpBuilder
    {
        private readonly List<Action<UccpRuntimeOptions>> _runtimeConfigurations = new List<Action<UccpRuntimeOptions>>();
        private readonly List<Action<ContextEngineOptions>> _contextConfigurations = new List<Action<ContextEngineOptions>>();
        private readonly List<Action<AbacPolicyOptions>> _policyConfigurations = new List<Action<AbacPolicyOptions>>();
        private readonly List<Action<InMemoryCapabilityRegistry, IServiceProvider>> _registrations = new List<Action<InMemoryCapabilityRegistry, IServiceProvider>>();
        private readonly List<Func<IServiceProvider, IUccpMiddleware>> _middleware = new List<Func<IServiceProvider, IUccpMiddleware>>();
        private Func<AbacPolicyOptions> _policyFactory = AbacPolicyOptions.CreateStrict;
        private IContextHandleKeyRing _keyRing;
        private bool _approvalEnabled;
        private Action<ApprovalManagerOptions> _approvalConfiguration;

        internal UccpBuilder(IServiceCollection services)
        {
            Services = services ?? throw new ArgumentNullException(nameof(services));
        }

        /// <summary>The service collection being configured.</summary>
        public IServiceCollection Services { get; }

        /// <summary>Adjusts <see cref="UccpRuntimeOptions"/> after DI-provided defaults are applied.</summary>
        public UccpBuilder ConfigureRuntime(Action<UccpRuntimeOptions> configure)
        {
            _runtimeConfigurations.Add(configure ?? throw new ArgumentNullException(nameof(configure)));
            return this;
        }

        /// <summary>Adjusts <see cref="ContextEngineOptions"/> (secret, key ring, store, claim mappings).</summary>
        public UccpBuilder ConfigureContextEngine(Action<ContextEngineOptions> configure)
        {
            _contextConfigurations.Add(configure ?? throw new ArgumentNullException(nameof(configure)));
            return this;
        }

        /// <summary>Uses <paramref name="keyRing"/> to sign and verify context handles (for example a <see cref="RotatingKeyRing"/>).</summary>
        public UccpBuilder UseContextKeyRing(IContextHandleKeyRing keyRing)
        {
            _keyRing = keyRing ?? throw new ArgumentNullException(nameof(keyRing));
            return this;
        }

        /// <summary>Replaces the base policy options. Defaults to <see cref="AbacPolicyOptions.CreateStrict"/>.</summary>
        public UccpBuilder UsePolicyOptions(AbacPolicyOptions options)
        {
            if (options == null) throw new ArgumentNullException(nameof(options));
            _policyFactory = () => options;
            return this;
        }

        /// <summary>Adjusts the policy options after the base options are created.</summary>
        public UccpBuilder ConfigurePolicy(Action<AbacPolicyOptions> configure)
        {
            _policyConfigurations.Add(configure ?? throw new ArgumentNullException(nameof(configure)));
            return this;
        }

        /// <summary>
        /// Enables the human-in-the-loop <see cref="ApprovalManager"/>. Uses the registered <see cref="IApprovalTicketStore"/>,
        /// or an <see cref="InMemoryApprovalTicketStore"/> when none is registered.
        /// </summary>
        public UccpBuilder UseApprovalManager(Action<ApprovalManagerOptions> configure = null)
        {
            _approvalEnabled = true;
            _approvalConfiguration = configure;
            return this;
        }

        /// <summary>Appends middleware resolved from the container (registered as a singleton when absent).</summary>
        public UccpBuilder AddMiddleware<TMiddleware>() where TMiddleware : class, IUccpMiddleware
        {
            Services.TryAddSingleton<TMiddleware>();
            _middleware.Add(sp => sp.GetRequiredService<TMiddleware>());
            return this;
        }

        /// <summary>Appends a middleware instance.</summary>
        public UccpBuilder AddMiddleware(IUccpMiddleware middleware)
        {
            if (middleware == null) throw new ArgumentNullException(nameof(middleware));
            _middleware.Add(_ => middleware);
            return this;
        }

        /// <summary>Registers an explicit descriptor and executor.</summary>
        public UccpBuilder AddCapability(CapabilityDescriptor descriptor, ICapabilityExecutor executor)
        {
            if (descriptor == null) throw new ArgumentNullException(nameof(descriptor));
            if (executor == null) throw new ArgumentNullException(nameof(executor));
            _registrations.Add((registry, _) => registry.Register(descriptor, executor));
            return this;
        }

        /// <summary>Registers every <c>[UccpCapability]</c> method of <paramref name="service"/>.</summary>
        public UccpBuilder AddCapabilities(object service)
        {
            if (service == null) throw new ArgumentNullException(nameof(service));
            _registrations.Add((registry, _) => registry.RegisterService(service));
            return this;
        }

        /// <summary>Registers every <c>[UccpCapability]</c> method of <typeparamref name="TService"/>, resolved from the container.</summary>
        public UccpBuilder AddCapabilities<TService>() where TService : class
        {
            Services.TryAddSingleton<TService>();
            _registrations.Add((registry, sp) => registry.RegisterService(sp.GetRequiredService<TService>()));
            return this;
        }

        /// <summary>
        /// Registers every attributed <see cref="ICapabilityExecutor"/> in <paramref name="assembly"/>. Executors are
        /// created through the container (<see cref="ActivatorUtilities"/>), so constructor dependencies are injected.
        /// </summary>
        public UccpBuilder AddCapabilitiesFromAssembly(Assembly assembly)
        {
            if (assembly == null) throw new ArgumentNullException(nameof(assembly));
            _registrations.Add((registry, sp) => registry.RegisterFromAssembly(assembly, type => ActivatorUtilities.GetServiceOrCreateInstance(sp, type)));
            return this;
        }

        internal void Register()
        {
            Services.TryAddSingleton(_ => BuildPolicyOptions());
            Services.TryAddSingleton<IPolicyEngine>(sp => new AbacPolicyEngine(sp.GetRequiredService<AbacPolicyOptions>()));

            Services.TryAddSingleton(sp =>
            {
                var registry = new InMemoryCapabilityRegistry
                {
                    // Discovery and execution must agree on the permission claim type.
                    PermissionClaimType = sp.GetRequiredService<AbacPolicyOptions>().PermissionClaimType
                };

                foreach (var registration in _registrations)
                {
                    registration(registry, sp);
                }

                return registry;
            });
            Services.TryAddSingleton<ICapabilityRegistry>(sp => sp.GetRequiredService<InMemoryCapabilityRegistry>());

            Services.TryAddSingleton(sp =>
            {
                var options = new ContextEngineOptions
                {
                    HandleStore = sp.GetService<IContextHandleStore>(),
                    KeyRing = _keyRing ?? sp.GetService<IContextHandleKeyRing>()
                };

                foreach (var configure in _contextConfigurations)
                {
                    configure(options);
                }

                return InMemoryContextEngine.Create(options);
            });
            Services.TryAddSingleton<IPrincipalBoundContextEngine>(sp => sp.GetRequiredService<InMemoryContextEngine>());
            Services.TryAddSingleton<IContextEngine>(sp => sp.GetRequiredService<InMemoryContextEngine>());

            if (_approvalEnabled)
            {
                Services.TryAddSingleton<IApprovalTicketStore, InMemoryApprovalTicketStore>();
                Services.TryAddSingleton(sp =>
                {
                    var options = new ApprovalManagerOptions();
                    _approvalConfiguration?.Invoke(options);
                    return new ApprovalManager(sp.GetRequiredService<IApprovalTicketStore>(), options);
                });
            }

            Services.TryAddSingleton(sp =>
            {
                var options = new UccpRuntimeOptions
                {
                    IdempotencyStore = sp.GetService<IIdempotencyStore>(),
                    ApprovalManager = sp.GetService<ApprovalManager>()
                };

                foreach (var factory in _middleware)
                {
                    options.Middleware.Add(factory(sp));
                }

                foreach (var registered in sp.GetServices<IUccpMiddleware>().Where(m => m != null))
                {
                    if (!options.Middleware.Contains(registered)) options.Middleware.Add(registered);
                }

                foreach (var configure in _runtimeConfigurations)
                {
                    configure(options);
                }

                return new DefaultUccpRuntime(
                    sp.GetRequiredService<InMemoryCapabilityRegistry>(),
                    sp.GetRequiredService<IContextEngine>(),
                    sp.GetRequiredService<IPolicyEngine>(),
                    sp.GetService<IAuditSink>(),
                    options);
            });
            Services.TryAddSingleton<IUccpRuntime>(sp => sp.GetRequiredService<DefaultUccpRuntime>());
        }

        private AbacPolicyOptions BuildPolicyOptions()
        {
            var options = _policyFactory() ?? AbacPolicyOptions.CreateStrict();
            foreach (var configure in _policyConfigurations)
            {
                configure(options);
            }

            return options;
        }
    }

    /// <summary>Registration entry point for UCCP.</summary>
    public static class UccpServiceCollectionExtensions
    {
        /// <summary>
        /// Registers the UCCP runtime, capability registry, ABAC policy engine, context engine, optional approval manager
        /// and middleware as singletons. Call once per container; components registered beforehand take precedence.
        /// </summary>
        public static IServiceCollection AddUccp(this IServiceCollection services, Action<UccpBuilder> configure = null)
        {
            if (services == null) throw new ArgumentNullException(nameof(services));

            var builder = new UccpBuilder(services);
            configure?.Invoke(builder);
            builder.Register();
            return services;
        }
    }
}
