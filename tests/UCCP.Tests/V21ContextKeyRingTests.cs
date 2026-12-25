using System.Text;
using Newtonsoft.Json.Linq;
using UCCP.Core.Contracts.Envelopes;
using UCCP.Core.Contracts.Execution;
using UCCP.Runtime;
using UCCP.Runtime.Context;
using UCCP.Runtime.Registry;
using UCCP.Runtime.Security;
using UCCP.Runtime.Storage;

namespace UCCP.Tests
{
    public class V21ContextKeyRingTests
    {
        private const string CurrentSecret = "current-signing-secret-0001";
        private const string PreviousSecret = "previous-signing-secret-0001";

        private static InMemoryContextEngine Engine(IContextHandleKeyRing ring, InMemoryContextHandleStore? store = null)
        {
            return InMemoryContextEngine.Create(new ContextEngineOptions { KeyRing = ring, HandleStore = store, CleanupInterval = TimeSpan.Zero });
        }

        [Fact]
        public async Task DefaultEngine_KeepsLegacyV1Format()
        {
            var engine = new InMemoryContextEngine("legacy_secret_value");

            var handle = await engine.StoreContextAsync("tenant_a", "data", TimeSpan.FromMinutes(1));

            var parts = handle.Split(':');
            Assert.Equal(4, parts.Length);
            Assert.Equal("ctx_hnd", parts[0]);
            Assert.Equal("tenant_a", parts[1]);
            Assert.DoesNotContain(".", parts[3]);
            Assert.Null(engine.KeyRing.CurrentKeyId);
        }

        [Fact]
        public async Task StaticKeyRing_WithSameSecret_VerifiesHandlesFromV20Engine()
        {
            var legacy = new InMemoryContextEngine("shared_secret_value");
            var store = (InMemoryContextHandleStore)legacy.HandleStore;
            var handle = await legacy.StoreContextAsync("tenant_a", "data", TimeSpan.FromMinutes(1));

            var upgraded = Engine(new StaticKeyRing("shared_secret_value"), store);

            Assert.Equal("data", await upgraded.ResolveContextAsync<string>("tenant_a", handle));
        }

        [Fact]
        public async Task RotatingKeyRing_EmitsV2Handles_AndResolves()
        {
            var engine = Engine(new RotatingKeyRing(new ContextHandleKey("k2", CurrentSecret)));

            var handle = await engine.StoreContextAsync("tenant_a", "data", TimeSpan.FromMinutes(1));

            Assert.StartsWith("ctx_hnd:v2:k2:", handle);
            var parts = handle.Split(':');
            Assert.Equal(4, parts.Length);
            Assert.Contains(".", parts[3]);
            Assert.DoesNotContain("tenant_a", handle);
            Assert.Equal("data", await engine.ResolveContextAsync<string>("tenant_a", handle));
        }

        [Fact]
        public async Task Rotation_PreviousKeyVerifiesInsideWindow_AndIsRejectedAfter()
        {
            var store = new InMemoryContextHandleStore();
            var oldEngine = Engine(new RotatingKeyRing(new ContextHandleKey("k1", PreviousSecret)), store);
            var oldHandle = await oldEngine.StoreContextAsync("tenant_a", "data", TimeSpan.FromHours(1));

            var now = new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc);
            var clock = now;
            var rotated = new RotatingKeyRing(
                new ContextHandleKey("k2", CurrentSecret),
                new[] { new ContextHandleKey("k1", PreviousSecret, now.AddMinutes(30)) },
                () => clock);
            var newEngine = Engine(rotated, store);

            Assert.Equal("data", await newEngine.ResolveContextAsync<string>("tenant_a", oldHandle));

            var newHandle = await newEngine.StoreContextAsync("tenant_a", "fresh", TimeSpan.FromHours(1));
            Assert.StartsWith("ctx_hnd:v2:k2:", newHandle);

            clock = now.AddMinutes(31);
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => newEngine.ResolveContextAsync<string>("tenant_a", oldHandle));
            Assert.Equal("fresh", await newEngine.ResolveContextAsync<string>("tenant_a", newHandle));
        }

        [Fact]
        public async Task V2_UnknownKeyId_IsRejected()
        {
            var foreign = Engine(new RotatingKeyRing(new ContextHandleKey("kx", PreviousSecret)));
            var handle = await foreign.StoreContextAsync("tenant_a", "data", TimeSpan.FromMinutes(1));

            var engine = Engine(new RotatingKeyRing(new ContextHandleKey("k2", CurrentSecret)));

            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => engine.ResolveContextAsync<string>("tenant_a", handle));
        }

        [Fact]
        public async Task V2_SameKeyIdDifferentSecret_IsRejected()
        {
            var foreign = Engine(new RotatingKeyRing(new ContextHandleKey("k2", PreviousSecret)));
            var handle = await foreign.StoreContextAsync("tenant_a", "data", TimeSpan.FromMinutes(1));

            var engine = Engine(new RotatingKeyRing(new ContextHandleKey("k2", CurrentSecret)));

            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => engine.ResolveContextAsync<string>("tenant_a", handle));
        }

        [Fact]
        public async Task V2_ForgedTenantPayload_FailsSignature()
        {
            var engine = Engine(new RotatingKeyRing(new ContextHandleKey("k2", CurrentSecret)));
            var handle = await engine.StoreContextAsync("tenant_a", "data", TimeSpan.FromMinutes(1));

            var parts = handle.Split(':');
            var mac = parts[3].Substring(parts[3].LastIndexOf('.') + 1);
            var id = Encoding.UTF8.GetString(Convert.FromBase64String(Pad(parts[3].Substring(0, parts[3].LastIndexOf('.'))))).Split(':')[1];
            var forgedPayload = CryptoUtilities.ToBase64Url(Encoding.UTF8.GetBytes("tenant_b:" + id));
            var forged = $"ctx_hnd:v2:k2:{forgedPayload}.{mac}";

            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => engine.ResolveContextAsync<string>("tenant_b", forged));
        }

        [Fact]
        public async Task V2_TenantMismatch_IsRejected()
        {
            var engine = Engine(new RotatingKeyRing(new ContextHandleKey("k2", CurrentSecret)));
            var handle = await engine.StoreContextAsync("tenant_a", "data", TimeSpan.FromMinutes(1));

            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => engine.ResolveContextAsync<string>("tenant_b", handle));
        }

        [Theory]
        [InlineData("ctx_hnd:v2:k2:.AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
        [InlineData("ctx_hnd:v2:k2:cGF5bG9hZA.short")]
        [InlineData("ctx_hnd:v2:bad kid:cGF5bG9hZA.AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
        public async Task V2_MalformedHandles_AreRejectedAsFormatErrors(string handle)
        {
            var engine = Engine(new RotatingKeyRing(new ContextHandleKey("k2", CurrentSecret)));

            await Assert.ThrowsAsync<ArgumentException>(() => engine.ResolveContextAsync<string>("tenant_a", handle));
        }

        [Fact]
        public async Task OversizedHandle_IsRejectedBeforeVerification()
        {
            var engine = new InMemoryContextEngine("legacy_secret_value");

            await Assert.ThrowsAsync<ArgumentException>(() => engine.ResolveContextAsync<string>("tenant_a", "ctx_hnd:a:b:" + new string('A', 2000)));
        }

        [Fact]
        public async Task RotatingRing_VerifiesLegacyV1Handles_UnlessDisabled()
        {
            var store = new InMemoryContextHandleStore();
            var legacy = Engine(new StaticKeyRing(Encoding.UTF8.GetBytes(PreviousSecret)), store);
            var v1Handle = await legacy.StoreContextAsync("tenant_a", "data", TimeSpan.FromMinutes(5));

            var accepting = new RotatingKeyRing(new ContextHandleKey("k2", CurrentSecret), new[] { new ContextHandleKey("k1", PreviousSecret) });
            var rejecting = new RotatingKeyRing(new ContextHandleKey("k2", CurrentSecret), new[] { new ContextHandleKey("k1", PreviousSecret) })
            {
                AcceptLegacyHandles = false
            };

            Assert.Equal("data", await Engine(accepting, store).ResolveContextAsync<string>("tenant_a", v1Handle));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Engine(rejecting, store).ResolveContextAsync<string>("tenant_a", v1Handle));
        }

        [Fact]
        public void KeyValidation_RejectsWeakOrInvalidKeys()
        {
            Assert.Throws<ArgumentException>(() => new ContextHandleKey("k1", "short"));
            Assert.Throws<ArgumentException>(() => new ContextHandleKey("bad:id", CurrentSecret));
            Assert.Throws<ArgumentException>(() => new ContextHandleKey(new string('a', 33), CurrentSecret));
            Assert.Throws<ArgumentException>(() => new RotatingKeyRing(
                new ContextHandleKey("k1", CurrentSecret),
                new[] { new ContextHandleKey("k1", PreviousSecret) }));
            Assert.Throws<ArgumentException>(() => new StaticKeyRing(Array.Empty<byte>()));
        }

        [Fact]
        public async Task OwnedHandles_AreBoundToIssuingActor()
        {
            var engine = Engine(new RotatingKeyRing(new ContextHandleKey("k2", CurrentSecret)));
            var handle = await engine.StoreOwnedContextAsync("tenant_a", "user_1", new JObject { ["v"] = 1 }, TimeSpan.FromMinutes(1));

            var entry = await engine.ResolveEntryForOwnerAsync("tenant_a", "user_1", handle);

            Assert.NotNull(entry);
            Assert.Equal("user_1", entry!.OwnerId);
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => engine.ResolveEntryForOwnerAsync("tenant_a", "user_2", handle));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => engine.ResolveEntryForOwnerAsync("tenant_b", "user_1", handle));
        }

        [Fact]
        public async Task OwnedHandles_ExpiredEntriesResolveToNull()
        {
            var engine = Engine(new RotatingKeyRing(new ContextHandleKey("k2", CurrentSecret)));
            var handle = await engine.StoreOwnedContextAsync("tenant_a", "user_1", "data", TimeSpan.FromSeconds(-1));

            Assert.Null(await engine.ResolveEntryForOwnerAsync("tenant_a", "user_1", handle));
        }

        [Fact]
        public async Task Runtime_BindsProducedHandlesToCaller()
        {
            var registry = new InMemoryCapabilityRegistry();
            var engine = Engine(new RotatingKeyRing(new ContextHandleKey("k2", CurrentSecret)));
            var runtime = new DefaultUccpRuntime(registry, engine, new AbacPolicyEngine(AbacPolicyOptions.CreateStrict()), null, new UccpRuntimeOptions());
            registry.Register(
                new UCCP.Core.Contracts.Descriptors.CapabilityDescriptor { Id = "records.list@v1", Domain = "records" },
                new DelegateExecutor((p, c) => new ExecutionResult { Success = true, RawContextPayload = new List<int> { 1, 2, 3 } }));

            var response = await runtime.ExecuteAsync(new UccpRequestEnvelope { CapabilityId = "records.list@v1", Payload = new JObject() }, TestPrincipals.Create("user_1"));

            Assert.Equal(ExecutionStatus.Success, response.Status);
            Assert.StartsWith("ctx_hnd:v2:k2:", response.ContextHandle);
            var entry = await engine.ResolveEntryForOwnerAsync("tenant_a", "user_1", response.ContextHandle);
            Assert.Equal("user_1", entry!.OwnerId);
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => engine.ResolveEntryForOwnerAsync("tenant_a", "user_2", response.ContextHandle));
        }

        private static string Pad(string base64Url)
        {
            var text = base64Url.Replace('-', '+').Replace('_', '/');
            return text.PadRight(text.Length + ((4 - (text.Length % 4)) % 4), '=');
        }
    }
}
