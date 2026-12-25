using System.Security.Claims;
using Newtonsoft.Json.Linq;
using UCCP.Core.Contracts.Context;
using UCCP.Core.Contracts.Descriptors;
using UCCP.Core.Contracts.Execution;
using UCCP.Runtime;
using UCCP.Runtime.Context;
using UCCP.Runtime.Registry;
using UCCP.Runtime.Security;

namespace UCCP.Tests
{
    internal static class TestPrincipals
    {
        public static ClaimsPrincipal Create(string actorId, string tenantId = "tenant_a", params string[] roles)
        {
            var claims = new List<Claim>
            {
                new Claim(ClaimTypes.NameIdentifier, actorId),
                new Claim(ClaimTypes.Name, actorId),
                new Claim("tenant_id", tenantId)
            };

            foreach (var role in roles)
            {
                claims.Add(new Claim(ClaimTypes.Role, role));
            }

            return new ClaimsPrincipal(new ClaimsIdentity(claims, "TestAuth"));
        }

        public static ClaimsPrincipal WithClaims(string actorId, string tenantId, IEnumerable<Claim> extraClaims, params string[] roles)
        {
            var principal = Create(actorId, tenantId, roles);
            ((ClaimsIdentity)principal.Identity!).AddClaims(extraClaims);
            return principal;
        }

        public static ClaimsPrincipal Anonymous()
        {
            return new ClaimsPrincipal(new ClaimsIdentity());
        }
    }

    /// <summary>Executor backed by a delegate. Not attributed, so assembly scanning ignores it.</summary>
    internal sealed class DelegateExecutor : ICapabilityExecutor
    {
        private readonly Func<JObject, ExecutionContextData, CancellationToken, Task<ExecutionResult>> _func;

        public DelegateExecutor(Func<JObject, ExecutionContextData, ExecutionResult> func)
        {
            _func = (payload, context, _) => Task.FromResult(func(payload, context));
        }

        public DelegateExecutor(Func<JObject, ExecutionContextData, CancellationToken, Task<ExecutionResult>> func)
        {
            _func = func;
        }

        public int Calls { get; private set; }

        public Task<ExecutionResult> ExecuteAsync(JObject payload, ExecutionContextData context, CancellationToken cancellationToken)
        {
            Calls++;
            return _func(payload, context, cancellationToken);
        }

        public static DelegateExecutor Succeeding(string summary = "ok", JObject? data = null)
        {
            return new DelegateExecutor((p, c) => new ExecutionResult { Success = true, Summary = summary, Data = data ?? new JObject() });
        }
    }

    /// <summary>Builds a runtime over a fresh registry with strict ABAC options unless overridden.</summary>
    internal sealed class RuntimeFixture
    {
        public RuntimeFixture(UccpRuntimeOptions? options = null, AbacPolicyOptions? policyOptions = null)
        {
            Registry = new InMemoryCapabilityRegistry();
            ContextEngine = new InMemoryContextEngine("fixture_secret_value");
            PolicyEngine = new AbacPolicyEngine(policyOptions ?? AbacPolicyOptions.CreateStrict());
            Runtime = new DefaultUccpRuntime(Registry, ContextEngine, PolicyEngine, null, options ?? new UccpRuntimeOptions());
        }

        public InMemoryCapabilityRegistry Registry { get; }
        public InMemoryContextEngine ContextEngine { get; }
        public AbacPolicyEngine PolicyEngine { get; }
        public DefaultUccpRuntime Runtime { get; }

        public DelegateExecutor Register(string capabilityId, DelegateExecutor? executor = null, Action<CapabilityDescriptor>? configure = null)
        {
            var descriptor = new CapabilityDescriptor
            {
                Id = capabilityId,
                Name = capabilityId,
                Domain = capabilityId.Split('.')[0],
                Description = "Test capability " + capabilityId
            };
            configure?.Invoke(descriptor);

            var effective = executor ?? DelegateExecutor.Succeeding();
            Registry.Register(descriptor, effective);
            return effective;
        }
    }
}
