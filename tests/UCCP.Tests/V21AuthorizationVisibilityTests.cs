using System.Security.Claims;
using Newtonsoft.Json.Linq;
using UCCP.Adapters.Mcp;
using UCCP.Core.Contracts.Descriptors;
using UCCP.Core.Contracts.Envelopes;
using UCCP.Core.Contracts.Storage;
using UCCP.Runtime;
using UCCP.Runtime.Security;
using UCCP.Runtime.Storage;

namespace UCCP.Tests
{
    public class V21AuthorizationVisibilityTests
    {
        private static CapabilityDescriptor Descriptor(IEnumerable<string>? roles = null, IEnumerable<string>? permissions = null)
        {
            return new CapabilityDescriptor
            {
                Id = "reports.summary.read@v1",
                Domain = "reports",
                Security = new SecurityMetadata
                {
                    RequiredRoles = roles?.ToList() ?? new List<string>(),
                    RequiredPermissions = permissions?.ToList() ?? new List<string>()
                }
            };
        }

        private static ClaimsPrincipal WithPermissions(string claimType, params string[] permissions)
        {
            return TestPrincipals.WithClaims("user_1", "tenant_a", permissions.Select(p => new Claim(claimType, p)));
        }

        [Fact]
        public void Unprotected_IsVisibleToEveryone_IncludingAnonymous()
        {
            Assert.True(CapabilityVisibility.IsVisibleTo(Descriptor(), null));
            Assert.True(CapabilityVisibility.IsVisibleTo(Descriptor(), TestPrincipals.Anonymous()));
        }

        [Fact]
        public void PermissionOnly_RequiresAllPermissions()
        {
            var descriptor = Descriptor(permissions: new[] { "reports.read", "reports.export" });

            Assert.False(CapabilityVisibility.IsVisibleTo(descriptor, null));
            Assert.False(CapabilityVisibility.IsVisibleTo(descriptor, TestPrincipals.Create("user_1")));
            Assert.False(CapabilityVisibility.IsVisibleTo(descriptor, WithPermissions("permission", "reports.read")));
            Assert.True(CapabilityVisibility.IsVisibleTo(descriptor, WithPermissions("permission", "reports.read", "reports.export")));
        }

        [Fact]
        public void RolesAndPermissions_UseAndSemantics()
        {
            var descriptor = Descriptor(roles: new[] { "Analyst", "Auditor" }, permissions: new[] { "reports.read" });

            var roleOnly = TestPrincipals.Create("user_1", "tenant_a", "Analyst");
            var permissionOnly = WithPermissions("permission", "reports.read");
            var both = TestPrincipals.WithClaims("user_1", "tenant_a", new[] { new Claim("permission", "reports.read") }, "Auditor");

            Assert.False(CapabilityVisibility.IsVisibleTo(descriptor, roleOnly));
            Assert.False(CapabilityVisibility.IsVisibleTo(descriptor, permissionOnly));
            Assert.True(CapabilityVisibility.IsVisibleTo(descriptor, both));
        }

        [Fact]
        public void PermissionMatching_UsesConfiguredClaimType_AndOrdinalValues()
        {
            var descriptor = Descriptor(permissions: new[] { "reports.read" });

            Assert.False(CapabilityVisibility.IsVisibleTo(descriptor, WithPermissions("scope", "reports.read")));
            Assert.True(CapabilityVisibility.IsVisibleTo(descriptor, WithPermissions("scope", "reports.read"), "scope"));
            Assert.True(CapabilityVisibility.IsVisibleTo(descriptor, WithPermissions("SCOPE", "reports.read"), "scope"));
            Assert.False(CapabilityVisibility.IsVisibleTo(descriptor, WithPermissions("permission", "REPORTS.READ")));
        }

        [Fact]
        public void BlankRequirementEntries_FailClosed()
        {
            Assert.False(CapabilityVisibility.IsVisibleTo(Descriptor(permissions: new[] { " " }), WithPermissions("permission", "x")));
            Assert.False(CapabilityVisibility.IsVisibleTo(Descriptor(roles: new[] { "" }), TestPrincipals.Create("user_1", "tenant_a", "Any")));
            Assert.False(CapabilityVisibility.IsVisibleTo(null!, TestPrincipals.Create("user_1")));
        }

        [Fact]
        public async Task VisibilityMatchesPolicyEngineDecision()
        {
            var engine = new AbacPolicyEngine(AbacPolicyOptions.CreateStrict());
            var descriptor = Descriptor(roles: new[] { "Analyst" }, permissions: new[] { "reports.read" });
            var principals = new[]
            {
                TestPrincipals.Create("u1"),
                TestPrincipals.Create("u2", "tenant_a", "Analyst"),
                WithPermissions("permission", "reports.read"),
                TestPrincipals.WithClaims("u4", "tenant_a", new[] { new Claim("permission", "reports.read") }, "Analyst")
            };

            foreach (var principal in principals)
            {
                var decision = await engine.EvaluateAsync(principal, descriptor, new UccpRequestEnvelope { CapabilityId = descriptor.Id });
                Assert.Equal(decision.IsAllowed, CapabilityVisibility.IsVisibleTo(descriptor, principal));
            }
        }

        [Fact]
        public async Task Discovery_AllThreeStages_HidePermissionProtectedCapabilities()
        {
            var fixture = new RuntimeFixture();
            fixture.Register("finance.ledger.export@v1", configure: d => d.Security.RequiredPermissions = new List<string> { "ledger.export" });
            var dispatcher = new McpServerDispatcher(fixture.Runtime, fixture.Registry);

            var caller = TestPrincipals.Create("user_1");
            var holder = WithPermissions("permission", "ledger.export");

            Assert.DoesNotContain(await fixture.Registry.GetDomainsAsync(caller), d => d.Domain == "finance");
            Assert.Empty(await fixture.Registry.SearchCapabilitiesAsync("*", "ledger", caller));
            Assert.Contains(await fixture.Registry.GetDomainsAsync(holder), d => d.Domain == "finance");
            Assert.Single(await fixture.Registry.SearchCapabilitiesAsync("*", "ledger", holder));

            var hidden = await dispatcher.DispatchAsync(SchemaRequest("finance.ledger.export@v1"), caller);
            var visible = await dispatcher.DispatchAsync(SchemaRequest("finance.ledger.export@v1"), holder);

            Assert.True(Assert.IsType<CallToolResult>(hidden.Result).IsError);
            Assert.False(Assert.IsType<CallToolResult>(visible.Result).IsError);
        }

        [Fact]
        public async Task Registry_PermissionClaimType_IsConfigurable()
        {
            var fixture = new RuntimeFixture();
            fixture.Registry.PermissionClaimType = "scope";
            fixture.Register("finance.ledger.export@v1", configure: d => d.Security.RequiredPermissions = new List<string> { "ledger.export" });

            Assert.Empty(await fixture.Registry.SearchCapabilitiesAsync("*", null!, WithPermissions("permission", "ledger.export")));
            Assert.Single(await fixture.Registry.SearchCapabilitiesAsync("*", null!, WithPermissions("scope", "ledger.export")));
        }

        private static McpRequest SchemaRequest(string capabilityId)
        {
            return new McpRequest
            {
                Id = 1,
                Method = "tools/call",
                Params = new JObject
                {
                    ["name"] = "uccp_get_capability_schema",
                    ["arguments"] = new JObject { ["capabilityId"] = capabilityId }
                }
            };
        }
    }

    public class V21IdempotencyKeyTests
    {
        [Fact]
        public void ShortScopedKey_IsReturnedUnchanged()
        {
            var key = DefaultUccpRuntime.BuildScopedIdempotencyKey("tenant_a", "cap@v1", TestPrincipals.Create("user_1"), "abc");

            Assert.Equal("tenant_a:cap@v1:user_1:abc", key);
        }

        [Fact]
        public void BoundaryKey_Of200Chars_IsReadable_And201IsHashed()
        {
            var prefix = "tenant_a:cap@v1:user_1:";
            var exact = new string('k', 200 - prefix.Length);
            var over = exact + "k";

            var readable = DefaultUccpRuntime.BuildScopedIdempotencyKey("tenant_a", "cap@v1", TestPrincipals.Create("user_1"), exact);
            var hashed = DefaultUccpRuntime.BuildScopedIdempotencyKey("tenant_a", "cap@v1", TestPrincipals.Create("user_1"), over);

            Assert.Equal(200, readable.Length);
            Assert.Equal(prefix + exact, readable);
            Assert.StartsWith("sha256:", hashed);
            Assert.Equal(71, hashed.Length);
            Assert.Matches("^sha256:[0-9a-f]{64}$", hashed);
        }

        [Fact]
        public void HashedKey_IsDeterministic_DomainSeparated_AndScoped()
        {
            var raw = new string('x', 300);
            var principal = TestPrincipals.Create("user_1");

            var first = DefaultUccpRuntime.BuildScopedIdempotencyKey("tenant_a", "cap@v1", principal, raw);
            var second = DefaultUccpRuntime.BuildScopedIdempotencyKey("tenant_a", "cap@v1", principal, raw);
            var otherTenant = DefaultUccpRuntime.BuildScopedIdempotencyKey("tenant_b", "cap@v1", principal, raw);
            var otherActor = DefaultUccpRuntime.BuildScopedIdempotencyKey("tenant_a", "cap@v1", TestPrincipals.Create("user_2"), raw);

            var expected = "sha256:" + CryptoUtilities.Sha256Hex("uccp:v2.1:idem:tenant_a:cap@v1:user_1:" + raw);

            Assert.Equal(first, second);
            Assert.Equal(expected, first);
            Assert.NotEqual(first, otherTenant);
            Assert.NotEqual(first, otherActor);
        }

        [Fact]
        public async Task Runtime_LongIdempotencyKey_ReplaysAndNeverExceedsColumnWidth()
        {
            var store = new RecordingIdempotencyStore();
            var fixture = new RuntimeFixture(new UccpRuntimeOptions { IdempotencyStore = store });
            var executor = fixture.Register("documents.record.search@v1");
            var longKey = new string('z', 500);

            var first = await fixture.Runtime.ExecuteAsync(
                new UccpRequestEnvelope { CapabilityId = "documents.record.search@v1", IdempotencyKey = longKey, Payload = new JObject() },
                TestPrincipals.Create("user_1"));
            var replay = await fixture.Runtime.ExecuteAsync(
                new UccpRequestEnvelope { CapabilityId = "documents.record.search@v1", IdempotencyKey = longKey, Payload = new JObject() },
                TestPrincipals.Create("user_1"));

            Assert.Equal(ExecutionStatus.Success, first.Status);
            Assert.Equal(ExecutionStatus.Success, replay.Status);
            Assert.Equal(1, executor.Calls);
            Assert.NotEmpty(store.Keys);
            Assert.All(store.Keys, k => Assert.True(k.Length <= 200));
            Assert.All(store.Keys, k => Assert.StartsWith("sha256:", k));
        }

        private sealed class RecordingIdempotencyStore : IIdempotencyStore
        {
            private readonly InMemoryIdempotencyStore _inner = new InMemoryIdempotencyStore();

            public List<string> Keys { get; } = new List<string>();

            public Task<IdempotencyRecord> TryGetAsync(string key, CancellationToken cancellationToken = default)
            {
                Keys.Add(key);
                return _inner.TryGetAsync(key, cancellationToken);
            }

            public Task<bool> TryReserveAsync(string key, TimeSpan ttl, CancellationToken cancellationToken = default)
            {
                Keys.Add(key);
                return _inner.TryReserveAsync(key, ttl, cancellationToken);
            }

            public Task SaveAsync(IdempotencyRecord record, TimeSpan ttl, CancellationToken cancellationToken = default)
            {
                Keys.Add(record.Key);
                return _inner.SaveAsync(record, ttl, cancellationToken);
            }

            public Task RemoveAsync(string key, CancellationToken cancellationToken = default)
            {
                Keys.Add(key);
                return _inner.RemoveAsync(key, cancellationToken);
            }
        }
    }
}
