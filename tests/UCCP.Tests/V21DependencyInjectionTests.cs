using System.Security.Claims;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json.Linq;
using UCCP.Core.Contracts.Attributes;
using UCCP.Core.Contracts.Context;
using UCCP.Core.Contracts.Envelopes;
using UCCP.Core.Contracts.Execution;
using UCCP.Core.Contracts.Security;
using UCCP.Core.Contracts.Storage;
using UCCP.Extensions.DependencyInjection;
using UCCP.Runtime;
using UCCP.Runtime.Approval;
using UCCP.Runtime.Context;
using UCCP.Runtime.Registry;
using UCCP.Runtime.Security;
using UCCP.Runtime.Storage;

namespace UCCP.Tests
{
    public class GreetingService
    {
        [UccpCapability("greeting.say@v1", Domain = "greeting")]
        public string Say(string name)
        {
            return "hello " + name;
        }
    }

    internal sealed class RecordingMiddleware : IUccpMiddleware
    {
        private readonly string _name;
        private readonly List<string> _log;

        public RecordingMiddleware(string name, List<string> log)
        {
            _name = name;
            _log = log;
        }

        public async Task<UccpResponseEnvelope> InvokeAsync(UccpRequestEnvelope request, ClaimsPrincipal principal, UccpMiddlewareNext next, CancellationToken cancellationToken)
        {
            _log.Add(_name + ":before");
            var response = await next(request, principal, cancellationToken);
            _log.Add(_name + ":after");
            return response;
        }
    }

    internal sealed class SharedLog
    {
        public List<string> Entries { get; } = new List<string>();
    }

    internal sealed class ContainerMiddleware : IUccpMiddleware
    {
        private readonly SharedLog _log;

        public ContainerMiddleware(SharedLog log)
        {
            _log = log;
        }

        public Task<UccpResponseEnvelope> InvokeAsync(UccpRequestEnvelope request, ClaimsPrincipal principal, UccpMiddlewareNext next, CancellationToken cancellationToken)
        {
            _log.Entries.Add("container");
            return next(request, principal, cancellationToken);
        }
    }

    public class V21DependencyInjectionTests
    {
        [Fact]
        public async Task AddUccp_RegistersResolvableRuntimeAndComponents()
        {
            var services = new ServiceCollection();
            services.AddUccp(uccp => uccp.AddCapabilities(new GreetingService()));

            using var provider = services.BuildServiceProvider();

            var runtime = provider.GetRequiredService<IUccpRuntime>();
            Assert.Same(provider.GetRequiredService<DefaultUccpRuntime>(), runtime);
            Assert.Same(provider.GetRequiredService<InMemoryCapabilityRegistry>(), provider.GetRequiredService<ICapabilityRegistry>());
            Assert.Same(provider.GetRequiredService<InMemoryContextEngine>(), provider.GetRequiredService<IContextEngine>());
            Assert.IsType<AbacPolicyEngine>(provider.GetRequiredService<IPolicyEngine>());
            Assert.Null(provider.GetService<ApprovalManager>());

            var response = await runtime.ExecuteAsync(
                new UccpRequestEnvelope { CapabilityId = "greeting.say@v1", Payload = new JObject { ["name"] = "ada" } },
                TestPrincipals.Create("user_1"));

            Assert.Equal(ExecutionStatus.Success, response.Status);
            Assert.Equal("hello ada", (string?)response.Data["result"]);
        }

        [Fact]
        public void AddUccp_PrefersPreRegisteredStores()
        {
            var idempotency = new InMemoryIdempotencyStore();
            var handles = new InMemoryContextHandleStore();
            var tickets = new InMemoryApprovalTicketStore();
            var services = new ServiceCollection();
            services.AddSingleton<IIdempotencyStore>(idempotency);
            services.AddSingleton<IContextHandleStore>(handles);
            services.AddSingleton<IApprovalTicketStore>(tickets);

            services.AddUccp(uccp => uccp.UseApprovalManager(o => o.AllowSelfApproval = true));

            using var provider = services.BuildServiceProvider();
            var runtime = provider.GetRequiredService<DefaultUccpRuntime>();

            Assert.Same(idempotency, runtime.IdempotencyStore);
            Assert.Same(handles, provider.GetRequiredService<InMemoryContextEngine>().HandleStore);
            Assert.NotNull(runtime.ApprovalManager);
            Assert.Same(tickets, runtime.ApprovalManager.Store);
            Assert.True(runtime.ApprovalManager.Options.AllowSelfApproval);
        }

        [Fact]
        public async Task AddUccp_MiddlewareRunsInRegistrationOrder()
        {
            var log = new List<string>();
            var services = new ServiceCollection();
            services.AddSingleton<SharedLog>();
            services.AddUccp(uccp => uccp
                .AddMiddleware(new RecordingMiddleware("first", log))
                .AddMiddleware<ContainerMiddleware>()
                .AddMiddleware(new RecordingMiddleware("last", log))
                .AddCapabilities(new GreetingService()));

            using var provider = services.BuildServiceProvider();
            var runtime = provider.GetRequiredService<DefaultUccpRuntime>();

            await runtime.ExecuteAsync(
                new UccpRequestEnvelope { CapabilityId = "greeting.say@v1", Payload = new JObject { ["name"] = "x" } },
                TestPrincipals.Create("user_1"));

            Assert.Equal(3, runtime.Middleware.Count);
            Assert.IsType<ContainerMiddleware>(runtime.Middleware[1]);
            Assert.Equal(new[] { "first:before", "last:before", "last:after", "first:after" }, log);
            Assert.Equal(new[] { "container" }, provider.GetRequiredService<SharedLog>().Entries);
        }

        [Fact]
        public async Task AddUccp_SynchronizesPermissionClaimTypeAcrossDiscoveryAndPolicy()
        {
            var services = new ServiceCollection();
            services.AddUccp(uccp => uccp
                .ConfigurePolicy(p => p.PermissionClaimType = "scope")
                .AddCapability(
                    new UCCP.Core.Contracts.Descriptors.CapabilityDescriptor
                    {
                        Id = "ledger.export@v1",
                        Domain = "ledger",
                        Security = new UCCP.Core.Contracts.Descriptors.SecurityMetadata { RequiredPermissions = new List<string> { "ledger.export" } }
                    },
                    DelegateExecutor.Succeeding()));

            using var provider = services.BuildServiceProvider();
            var registry = provider.GetRequiredService<InMemoryCapabilityRegistry>();
            var holder = TestPrincipals.WithClaims("user_1", "tenant_a", new[] { new Claim("scope", "ledger.export") });

            Assert.Equal("scope", registry.PermissionClaimType);
            Assert.Single(await registry.SearchCapabilitiesAsync("*", "ledger", holder));
            var response = await provider.GetRequiredService<IUccpRuntime>().ExecuteAsync(
                new UccpRequestEnvelope { CapabilityId = "ledger.export@v1", Payload = new JObject() }, holder);
            Assert.Equal(ExecutionStatus.Success, response.Status);
        }

        [Fact]
        public async Task AddUccp_KeyRingAndContextOptionsAreApplied()
        {
            var services = new ServiceCollection();
            services.AddUccp(uccp => uccp
                .UseContextKeyRing(new RotatingKeyRing(new ContextHandleKey("k7", "dependency-injection-secret")))
                .ConfigureContextEngine(o => o.TenantClaimType = "org_id"));

            using var provider = services.BuildServiceProvider();
            var engine = provider.GetRequiredService<InMemoryContextEngine>();

            var handle = await engine.StoreContextAsync("tenant_a", "data", TimeSpan.FromMinutes(1));
            var context = await engine.HydrateExecutionContextAsync(
                TestPrincipals.WithClaims("user_1", "tenant_a", new[] { new Claim("org_id", "org_9") }), null!);

            Assert.StartsWith("ctx_hnd:v2:k7:", handle);
            Assert.Equal("org_9", context.TenantId);
        }

        [Fact]
        public void AddUccp_ExplicitRegistrationsWin()
        {
            var customPolicy = new AbacPolicyEngine(AbacPolicyOptions.CreateDefaultEnterprisePreset());
            var services = new ServiceCollection();
            services.AddSingleton<IPolicyEngine>(customPolicy);

            services.AddUccp();

            using var provider = services.BuildServiceProvider();
            Assert.Same(customPolicy, provider.GetRequiredService<IPolicyEngine>());
        }

        [Fact]
        public void AddUccp_NullServices_Throws()
        {
            Assert.Throws<ArgumentNullException>(() => UccpServiceCollectionExtensions.AddUccp(null!));
        }
    }
}
