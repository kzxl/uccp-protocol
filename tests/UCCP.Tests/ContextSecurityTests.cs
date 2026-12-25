using System.Text;
using UCCP.Core.Contracts.Storage;
using UCCP.Runtime.Context;
using UCCP.Runtime.Security;
using UCCP.Runtime.Storage;

namespace UCCP.Tests
{
    public class ContextSecurityTests
    {
        private readonly InMemoryContextEngine _engine = new InMemoryContextEngine("context_security_secret");

        [Fact]
        public async Task Hmac_ValidHandle_ResolvesPayload()
        {
            var handle = await _engine.StoreContextAsync("tenant_a", "payload-value", TimeSpan.FromMinutes(5));

            var resolved = await _engine.ResolveContextAsync<string>("tenant_a", handle);

            Assert.Equal("payload-value", resolved);
        }

        [Fact]
        public async Task Hmac_TamperedSignatureCharacter_IsRejected()
        {
            var handle = await _engine.StoreContextAsync("tenant_a", "payload-value", TimeSpan.FromMinutes(5));
            var parts = handle.Split(':');
            var signature = parts[3].ToCharArray();
            signature[0] = signature[0] == 'A' ? 'B' : 'A';
            var tampered = $"{parts[0]}:{parts[1]}:{parts[2]}:{new string(signature)}";

            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => _engine.ResolveContextAsync<string>("tenant_a", tampered));
        }

        [Fact]
        public async Task Hmac_TruncatedSignature_IsRejected()
        {
            var handle = await _engine.StoreContextAsync("tenant_a", "payload-value", TimeSpan.FromMinutes(5));
            var truncated = handle.Substring(0, handle.Length - 4);

            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => _engine.ResolveContextAsync<string>("tenant_a", truncated));
        }

        [Fact]
        public async Task Hmac_WrongLengthSignature_IsRejected()
        {
            var handle = await _engine.StoreContextAsync("tenant_a", "payload-value", TimeSpan.FromMinutes(5));

            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => _engine.ResolveContextAsync<string>("tenant_a", handle + "AAAA"));
        }

        [Fact]
        public async Task Hmac_HandleSignedWithDifferentSecret_IsRejected()
        {
            var otherEngine = new InMemoryContextEngine("another_secret_value");
            var foreignHandle = await otherEngine.StoreContextAsync("tenant_a", "payload-value", TimeSpan.FromMinutes(5));

            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => _engine.ResolveContextAsync<string>("tenant_a", foreignHandle));
        }

        [Fact]
        public async Task Hmac_MalformedHandle_ThrowsArgumentException()
        {
            await Assert.ThrowsAsync<ArgumentException>(() => _engine.ResolveContextAsync<string>("tenant_a", "ctx_hnd:only-two-parts"));
        }

        [Fact]
        public void FixedTimeEquals_ComparesBytesExactly()
        {
            var expected = Encoding.UTF8.GetBytes("signature");

            Assert.True(CryptoUtilities.FixedTimeEquals(expected, Encoding.UTF8.GetBytes("signature")));
            Assert.False(CryptoUtilities.FixedTimeEquals(expected, Encoding.UTF8.GetBytes("signaturf")));
            Assert.False(CryptoUtilities.FixedTimeEquals(expected, Encoding.UTF8.GetBytes("signatur")));
            Assert.False(CryptoUtilities.FixedTimeEquals(expected, Encoding.UTF8.GetBytes("signature!")));
            Assert.False(CryptoUtilities.FixedTimeEquals(expected, (byte[]?)null!));
            Assert.False(CryptoUtilities.FixedTimeEquals("abc", (string?)null!));
        }

        [Fact]
        public async Task TenantIsolation_ForgedTenantSegment_FailsSignatureCheck()
        {
            var handle = await _engine.StoreContextAsync("tenant_a", "payload-value", TimeSpan.FromMinutes(5));
            var parts = handle.Split(':');
            var forged = $"{parts[0]}:tenant_b:{parts[2]}:{parts[3]}";

            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => _engine.ResolveContextAsync<string>("tenant_b", forged));
        }

        [Fact]
        public async Task TenantIsolation_HandleStoreHidesEntriesFromOtherTenants()
        {
            var store = new InMemoryContextHandleStore();
            await store.SaveAsync(new ContextHandleEntry
            {
                Handle = "h1",
                TenantId = "tenant_a",
                Data = "value",
                ExpiresUtc = DateTime.UtcNow.AddMinutes(5)
            });

            Assert.NotNull(await store.TryGetAsync("h1", "tenant_a"));
            Assert.Null(await store.TryGetAsync("h1", "tenant_b"));

            await store.RemoveAsync("h1", "tenant_b");
            Assert.NotNull(await store.TryGetAsync("h1", "tenant_a"));
        }

        [Fact]
        public async Task HandleTtl_ExpiredHandle_ResolvesToNull()
        {
            var handle = await _engine.StoreContextAsync("tenant_a", "short-lived", TimeSpan.FromSeconds(-1));

            var resolved = await _engine.ResolveContextAsync<string>("tenant_a", handle);

            Assert.Null(resolved);
        }

        [Fact]
        public async Task HandleTtl_PurgeExpired_RemovesOnlyExpiredEntries()
        {
            var store = new InMemoryContextHandleStore();
            await store.SaveAsync(new ContextHandleEntry { Handle = "old", TenantId = "t", ExpiresUtc = DateTime.UtcNow.AddSeconds(-5) });
            await store.SaveAsync(new ContextHandleEntry { Handle = "new", TenantId = "t", ExpiresUtc = DateTime.UtcNow.AddMinutes(5) });

            var removed = store.PurgeExpired();

            Assert.Equal(1, removed);
            Assert.Equal(1, store.Count);
            Assert.NotNull(await store.TryGetAsync("new", "t"));
        }

        [Fact]
        public async Task StoreContext_TenantContainingSeparator_IsRejected()
        {
            await Assert.ThrowsAsync<ArgumentException>(() => _engine.StoreContextAsync("tenant:evil", "x", TimeSpan.FromMinutes(1)));
        }
    }
}
