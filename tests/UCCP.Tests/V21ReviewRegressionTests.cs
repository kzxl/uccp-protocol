using System.Collections.Generic;
using System.Diagnostics.Metrics;
using System.Security.Claims;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using UCCP.Core.Contracts.Context;
using UCCP.Core.Contracts.Descriptors;
using UCCP.Core.Contracts.Envelopes;
using UCCP.Core.Contracts.Execution;
using UCCP.Runtime;
using UCCP.Runtime.Approval;
using UCCP.Runtime.Context;
using UCCP.Runtime.Diagnostics;
using UCCP.Runtime.Registry;
using UCCP.Runtime.Security;
using UCCP.Runtime.Storage;
using Xunit;

namespace UCCP.Tests
{
    public class V21ReviewRegressionTests
    {
        [Fact]
        public void GetActorId_ReadsSubClaimAndIgnoresWhitespaceNameIdentifier()
        {
            var identity = new ClaimsIdentity(new[]
            {
                new Claim(ClaimTypes.NameIdentifier, "   "),
                new Claim("sub", "user-sub-123")
            }, "Bearer");
            var principal = new ClaimsPrincipal(identity);

            Assert.Equal("user-sub-123", ApprovalManager.GetActorId(principal));
        }

        [Fact]
        public void CapabilityVisibility_DeniesUnauthenticatedPrincipalEvenWithRoleClaims()
        {
            var descriptor = new CapabilityDescriptor
            {
                Id = "orders.read@v1",
                Domain = "orders",
                Security = new SecurityMetadata { RequiredRoles = new List<string> { "Admin" } }
            };
            var unauthenticated = new ClaimsPrincipal(new ClaimsIdentity(new[]
            {
                new Claim(ClaimTypes.Role, "Admin")
            })); // authenticationType omitted -> IsAuthenticated == false

            Assert.False(CapabilityVisibility.IsVisibleTo(descriptor, unauthenticated));
        }

        [Fact]
        public async Task Diagnostics_CanonicalizesMixedCaseCapabilityIdTag()
        {
            var registry = new InMemoryCapabilityRegistry();
            registry.Register(new CapabilityDescriptor
            {
                Id = "docs.search@v1",
                Domain = "docs"
            }, new SimpleExecutor());

            var runtime = new DefaultUccpRuntime(registry, new InMemoryContextEngine(), new AbacPolicyEngine());
            var observedTags = new List<string>();

            using var listener = new MeterListener();
            listener.InstrumentPublished = (instrument, l) =>
            {
                if (instrument.Meter.Name == UccpDiagnostics.MeterName && instrument.Name == "uccp.executions")
                {
                    l.EnableMeasurementEvents(instrument);
                }
            };
            listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
            {
                foreach (var kv in tags)
                {
                    if (kv.Key == "uccp.capability" && kv.Value is string s) observedTags.Add(s);
                }
            });
            listener.Start();

            await runtime.ExecuteAsync(new UccpRequestEnvelope { CapabilityId = "DOCS.SEARCH@V1" },
                new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim("sub", "alice") }, "Bearer")));

            Assert.Contains("docs.search@v1", observedTags);
            Assert.DoesNotContain("DOCS.SEARCH@V1", observedTags);
        }

        private sealed class SimpleExecutor : ICapabilityExecutor
        {
            public Task<ExecutionResult> ExecuteAsync(JObject payload, ExecutionContextData context, System.Threading.CancellationToken cancellationToken)
                => Task.FromResult(new ExecutionResult { Success = true });
        }
    }
}
