using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using UCCP.Core.Contracts.Context;
using UCCP.Core.Contracts.Storage;
using UCCP.Runtime.Security;
using UCCP.Runtime.Storage;

namespace UCCP.Runtime.Context
{
    /// <summary>Maps a principal claim onto <see cref="ExecutionContextData.BusinessAttributes"/>.</summary>
    public class ClaimAttributeMapping
    {
        public ClaimAttributeMapping(string claimType, string attributeName, bool parseAsDecimal = false)
        {
            ClaimType = claimType ?? throw new ArgumentNullException(nameof(claimType));
            AttributeName = attributeName ?? throw new ArgumentNullException(nameof(attributeName));
            ParseAsDecimal = parseAsDecimal;
        }

        public string ClaimType { get; }
        public string AttributeName { get; }
        public bool ParseAsDecimal { get; }
    }

    /// <summary>Configuration for <see cref="InMemoryContextEngine"/>.</summary>
    public class ContextEngineOptions
    {
        /// <summary>HMAC secret used to sign handles. A random per-instance secret is generated when empty.</summary>
        public string Secret { get; set; }

        /// <summary>
        /// Optional key ring (v2.1). When set it takes precedence over <see cref="Secret"/>. A ring exposing a key
        /// identifier (for example <see cref="RotatingKeyRing"/>) issues <c>ctx_hnd:v2</c> handles.
        /// </summary>
        public IContextHandleKeyRing KeyRing { get; set; }

        /// <summary>Backing store for handle payloads. Defaults to <see cref="InMemoryContextHandleStore"/>.</summary>
        public IContextHandleStore HandleStore { get; set; }

        /// <summary>Optional external compressor used to condense raw payloads.</summary>
        public IContextCompressor Compressor { get; set; }

        /// <summary>Default compression options.</summary>
        public ContextHydrationOptions HydrationOptions { get; set; } = new ContextHydrationOptions();

        /// <summary>Claim type carrying the tenant identifier.</summary>
        public string TenantClaimType { get; set; } = "tenant_id";

        /// <summary>Claim-to-attribute mappings applied during hydration. Defaults reproduce v1.0 behavior.</summary>
        public List<ClaimAttributeMapping> ClaimMappings { get; set; } = new List<ClaimAttributeMapping>
        {
            new ClaimAttributeMapping("department", "Department"),
            new ClaimAttributeMapping("approval_limit", "ApprovalLimit", parseAsDecimal: true)
        };

        /// <summary>Interval of the background sweep that purges expired in-memory handles.</summary>
        public TimeSpan CleanupInterval { get; set; } = TimeSpan.FromSeconds(60);
    }

    /// <summary>
    /// v2.1 extension of <see cref="IContextEngine"/> that binds handles to the issuing actor and exposes verified
    /// entries (including TTL metadata) to adapters such as MCP <c>resources/read</c>.
    /// </summary>
    public interface IPrincipalBoundContextEngine : IContextEngine
    {
        /// <summary>Stores <paramref name="data"/> under a new handle bound to <paramref name="tenantId"/> and <paramref name="ownerId"/>.</summary>
        Task<string> StoreOwnedContextAsync(string tenantId, string ownerId, object data, TimeSpan ttl);

        /// <summary>
        /// Verifies the handle signature, tenant, owner and expiry and returns the stored entry. Returns null when the
        /// entry is unknown or expired. Throws <see cref="ArgumentException"/> for malformed handles and
        /// <see cref="UnauthorizedAccessException"/> for forged handles, tenant mismatches or owner mismatches.
        /// Entries stored without an owner (v2.0 API) are tenant-scoped only.
        /// </summary>
        Task<ContextHandleEntry> ResolveEntryForOwnerAsync(
            string tenantId,
            string ownerId,
            string contextHandle,
            CancellationToken cancellationToken = default(CancellationToken));
    }

    /// <summary>
    /// Context engine issuing HMAC-signed, tenant-scoped opaque handles.
    /// Legacy v1 format (default, unchanged from v1.0):
    /// <c>ctx_hnd:{tenantId}:{id}:{base64url(HMACSHA256(key, "{tenantId}:{id}"))}</c>.
    /// v2 format (when the key ring exposes a key identifier):
    /// <c>ctx_hnd:v2:{kid}:{base64url("{tenantId}:{id}")}.{base64url(HMACSHA256(key, "ctx_hnd:v2:{kid}:{payload}"))}</c>.
    /// </summary>
    public class InMemoryContextEngine : IPrincipalBoundContextEngine, IContextCompressor, IDisposable
    {
        private const string HandlePrefix = "ctx_hnd";
        private const string V2Marker = "v2";

        /// <summary>Upper bound on accepted handle length; longer input is rejected before any cryptographic work.</summary>
        internal const int MaxHandleLength = 1024;

        /// <summary>Length of an unpadded base64url HMAC-SHA256 tag.</summary>
        private const int MacLength = 43;

        private readonly IContextHandleKeyRing _keyRing;
        private readonly IContextHandleStore _store;
        private readonly IContextCompressor _compressor;
        private readonly ContextEngineOptions _options;
        private readonly Timer _cleanupTimer;
        private bool _disposed;

        /// <summary>v1.0-compatible constructor.</summary>
        public InMemoryContextEngine(string secret = null)
            : this(new ContextEngineOptions { Secret = secret }, true)
        {
        }

        public InMemoryContextEngine(string secret, IContextHandleStore handleStore, IContextCompressor compressor = null)
            : this(new ContextEngineOptions { Secret = secret, HandleStore = handleStore, Compressor = compressor }, true)
        {
        }

        /// <summary>Creates an engine from full options. A factory avoids <c>new InMemoryContextEngine(null)</c> overload ambiguity.</summary>
        public static InMemoryContextEngine Create(ContextEngineOptions options)
        {
            return new InMemoryContextEngine(options, true);
        }

        private InMemoryContextEngine(ContextEngineOptions options, bool _)
        {
            _options = options ?? throw new ArgumentNullException(nameof(options));

            if (options.KeyRing != null)
            {
                _keyRing = options.KeyRing;
            }
            else if (string.IsNullOrEmpty(options.Secret))
            {
                _keyRing = StaticKeyRing.CreateRandom();
            }
            else
            {
                _keyRing = new StaticKeyRing(options.Secret);
            }

            _store = options.HandleStore ?? new InMemoryContextHandleStore();
            _compressor = options.Compressor;

            if (_store is InMemoryContextHandleStore && options.CleanupInterval > TimeSpan.Zero)
            {
                _cleanupTimer = new Timer(CleanupExpiredHandles, null, options.CleanupInterval, options.CleanupInterval);
            }
        }

        public IContextHandleStore HandleStore
        {
            get { return _store; }
        }

        /// <summary>The key ring signing and verifying handles.</summary>
        public IContextHandleKeyRing KeyRing
        {
            get { return _keyRing; }
        }

        public Task<string> StoreContextAsync(string tenantId, object data, TimeSpan ttl)
        {
            return StoreCoreAsync(tenantId, null, data, ttl);
        }

        public Task<string> StoreOwnedContextAsync(string tenantId, string ownerId, object data, TimeSpan ttl)
        {
            return StoreCoreAsync(tenantId, string.IsNullOrEmpty(ownerId) ? null : ownerId, data, ttl);
        }

        private async Task<string> StoreCoreAsync(string tenantId, string ownerId, object data, TimeSpan ttl)
        {
            if (string.IsNullOrEmpty(tenantId)) tenantId = "default";
            if (tenantId.IndexOf(':') >= 0)
            {
                throw new ArgumentException("Tenant identifier must not contain ':'.", nameof(tenantId));
            }

            var id = Guid.NewGuid().ToString("N");
            var handle = IssueHandle(tenantId, id);
            var now = DateTime.UtcNow;

            await _store.SaveAsync(new ContextHandleEntry
            {
                Handle = handle,
                TenantId = tenantId,
                OwnerId = ownerId,
                Data = data,
                CreatedUtc = now,
                ExpiresUtc = now.Add(ttl)
            }).ConfigureAwait(false);

            return handle;
        }

        public async Task<ContextHandleEntry> ResolveEntryForOwnerAsync(
            string tenantId,
            string ownerId,
            string contextHandle,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            if (string.IsNullOrEmpty(contextHandle)) return null;

            var handleTenant = VerifyHandleAndTenant(tenantId, contextHandle);

            var entry = await _store.TryGetAsync(contextHandle, handleTenant, cancellationToken).ConfigureAwait(false);
            if (entry == null || entry.IsExpired(DateTime.UtcNow)) return null;

            if (!string.IsNullOrEmpty(entry.OwnerId) && !string.Equals(entry.OwnerId, ownerId, StringComparison.Ordinal))
            {
                throw new UnauthorizedAccessException("Context handle is bound to a different principal.");
            }

            return entry;
        }

        public async Task<T> ResolveContextAsync<T>(string tenantId, string contextHandle)
        {
            if (string.IsNullOrEmpty(contextHandle)) return default(T);

            var handleTenant = VerifyHandleAndTenant(tenantId, contextHandle);

            var entry = await _store.TryGetAsync(contextHandle, handleTenant).ConfigureAwait(false);
            if (entry == null || entry.Data == null) return default(T);

            if (entry.Data is T typed) return typed;

            // Durable stores may round-trip payloads as JSON.
            try
            {
                var json = entry.Data as JToken;
                if (json == null && entry.Data is string text && typeof(T) != typeof(string))
                {
                    json = JToken.Parse(text);
                }

                if (json != null) return json.ToObject<T>();
            }
            catch (Exception ex) when (ex is Newtonsoft.Json.JsonException || ex is InvalidCastException || ex is FormatException)
            {
                // Incompatible payload type: treat as unresolved.
            }

            return default(T);
        }

        public Task<ExecutionContextData> HydrateExecutionContextAsync(ClaimsPrincipal principal, string contextHandle)
        {
            var ctx = new ExecutionContextData();

            if (principal != null)
            {
                ctx.Principal = principal;
                ctx.UserId = principal.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? principal.Identity?.Name ?? "anonymous";
                ctx.UserName = principal.Identity?.Name ?? ctx.UserId;
                ctx.Roles = principal.FindAll(ClaimTypes.Role).Select(c => c.Value).ToList();
                ctx.TenantId = principal.FindFirst(_options.TenantClaimType ?? "tenant_id")?.Value ?? "default";

                if (_options.ClaimMappings != null)
                {
                    foreach (var mapping in _options.ClaimMappings)
                    {
                        if (mapping == null) continue;
                        var value = principal.FindFirst(mapping.ClaimType)?.Value;
                        if (string.IsNullOrEmpty(value)) continue;

                        if (mapping.ParseAsDecimal)
                        {
                            decimal number;
                            if (decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out number))
                            {
                                ctx.BusinessAttributes[mapping.AttributeName] = number;
                            }
                        }
                        else
                        {
                            ctx.BusinessAttributes[mapping.AttributeName] = value;
                        }
                    }
                }
            }

            return Task.FromResult(ctx);
        }

        /// <summary>
        /// Condenses a raw payload using the configured external <see cref="IContextCompressor"/>, falling back
        /// to a built-in collection summary. Returns null when nothing useful can be produced.
        /// </summary>
        public string Compress(object rawPayload, ContextHydrationOptions options)
        {
            if (rawPayload == null) return null;
            var effective = options ?? _options.HydrationOptions ?? new ContextHydrationOptions();

            if (_compressor != null)
            {
                var external = _compressor.Compress(rawPayload, effective);
                if (external != null) return Truncate(external, effective.MaxChars);
            }

            return DefaultContextCompressor.Instance.Compress(rawPayload, effective);
        }

        private string IssueHandle(string tenantId, string id)
        {
            var keyId = _keyRing.CurrentKeyId;
            var signingKey = _keyRing.GetSigningKey();

            if (string.IsNullOrEmpty(keyId))
            {
                return $"{HandlePrefix}:{tenantId}:{id}:{ComputeSignature(signingKey, $"{tenantId}:{id}")}";
            }

            var payload = CryptoUtilities.ToBase64Url(Encoding.UTF8.GetBytes($"{tenantId}:{id}"));
            var signed = $"{HandlePrefix}:{V2Marker}:{keyId}:{payload}";
            return signed + "." + ComputeSignature(signingKey, signed);
        }

        /// <summary>
        /// Verifies format and signature (v1 or v2), then enforces tenant isolation. Returns the tenant embedded in the handle.
        /// </summary>
        private string VerifyHandleAndTenant(string tenantId, string contextHandle)
        {
            var handleTenant = VerifyHandle(contextHandle);

            var normalizedTenant = string.IsNullOrEmpty(tenantId) ? "default" : tenantId;
            if (!handleTenant.Equals(normalizedTenant, StringComparison.OrdinalIgnoreCase))
            {
                throw new UnauthorizedAccessException($"Tenant isolation violation: Context belongs to tenant '{handleTenant}', not '{normalizedTenant}'.");
            }

            return handleTenant;
        }

        private string VerifyHandle(string contextHandle)
        {
            if (contextHandle.Length > MaxHandleLength)
            {
                throw new ArgumentException("Invalid context handle format.", nameof(contextHandle));
            }

            var parts = contextHandle.Split(':');
            if (parts.Length != 4 || parts[0] != HandlePrefix)
            {
                throw new ArgumentException("Invalid context handle format.", nameof(contextHandle));
            }

            // v2 handles carry a '.'-separated MAC; legacy v1 MACs are base64url and never contain '.'.
            if (parts[1] == V2Marker && parts[3].IndexOf('.') >= 0)
            {
                return VerifyV2Handle(contextHandle, parts[2], parts[3]);
            }

            return VerifyV1Handle(contextHandle, parts[1], parts[2], parts[3]);
        }

        private string VerifyV1Handle(string contextHandle, string handleTenant, string handleId, string providedSignature)
        {
            var signedData = $"{handleTenant}:{handleId}";
            bool matched = false;

            // Evaluate every candidate key without early exit so timing does not reveal which key matched.
            foreach (var key in _keyRing.GetLegacyVerificationKeys() ?? Array.Empty<byte[]>())
            {
                if (key == null || key.Length == 0) continue;
                matched |= CryptoUtilities.FixedTimeEquals(ComputeSignature(key, signedData), providedSignature);
            }

            if (!matched)
            {
                throw new UnauthorizedAccessException($"Security violation: Context handle '{contextHandle}' signature verification failed (tampered handle).");
            }

            return handleTenant;
        }

        private string VerifyV2Handle(string contextHandle, string keyId, string payloadAndMac)
        {
            int dot = payloadAndMac.LastIndexOf('.');
            var payload = payloadAndMac.Substring(0, dot);
            var providedMac = payloadAndMac.Substring(dot + 1);

            if (!ContextHandleKey.IsValidKeyId(keyId) || payload.Length == 0 || payload.IndexOf('.') >= 0 || providedMac.Length != MacLength)
            {
                throw new ArgumentException("Invalid context handle format.", nameof(contextHandle));
            }

            byte[] key;
            if (!_keyRing.TryGetVerificationKey(keyId, out key) || key == null || key.Length == 0)
            {
                throw new UnauthorizedAccessException("Security violation: Context handle signing key is unknown or retired.");
            }

            var signed = $"{HandlePrefix}:{V2Marker}:{keyId}:{payload}";
            if (!CryptoUtilities.FixedTimeEquals(ComputeSignature(key, signed), providedMac))
            {
                throw new UnauthorizedAccessException("Security violation: Context handle signature verification failed (tampered handle).");
            }

            byte[] decoded;
            if (!CryptoUtilities.TryFromBase64Url(payload, out decoded))
            {
                throw new ArgumentException("Invalid context handle format.", nameof(contextHandle));
            }

            string text;
            try
            {
                text = new UTF8Encoding(false, true).GetString(decoded);
            }
            catch (ArgumentException)
            {
                throw new ArgumentException("Invalid context handle format.", nameof(contextHandle));
            }

            var segments = text.Split(':');
            if (segments.Length != 2 || segments[0].Length == 0 || segments[1].Length == 0)
            {
                throw new ArgumentException("Invalid context handle format.", nameof(contextHandle));
            }

            return segments[0];
        }

        private static string ComputeSignature(byte[] key, string rawData)
        {
            using (var hmac = new HMACSHA256(key))
            {
                return CryptoUtilities.ToBase64Url(hmac.ComputeHash(Encoding.UTF8.GetBytes(rawData)));
            }
        }

        private void CleanupExpiredHandles(object state)
        {
            try
            {
                var memoryStore = _store as InMemoryContextHandleStore;
                if (memoryStore != null) memoryStore.PurgeExpired();
            }
            catch
            {
                // Background sweep must never crash the process.
            }
        }

        internal static string Truncate(string text, int maxChars)
        {
            if (text == null || maxChars <= 0 || text.Length <= maxChars) return text;
            if (maxChars <= 3) return text.Substring(0, maxChars);
            return text.Substring(0, maxChars - 3) + "...";
        }

        public void Dispose()
        {
            if (!_disposed)
            {
                _cleanupTimer?.Dispose();
                _disposed = true;
            }
        }
    }

    /// <summary>Built-in compressor producing a count summary and an optional bounded JSON sample.</summary>
    public class DefaultContextCompressor : IContextCompressor
    {
        public static readonly DefaultContextCompressor Instance = new DefaultContextCompressor();

        public string Compress(object rawPayload, ContextHydrationOptions options)
        {
            if (rawPayload == null) return null;
            var effective = options ?? new ContextHydrationOptions();

            var collection = rawPayload as System.Collections.ICollection;
            if (collection == null || rawPayload is string) return null;

            var sb = new StringBuilder();
            sb.Append("Output contains ").Append(collection.Count.ToString(CultureInfo.InvariantCulture)).Append(" records.");

            if (effective.IncludeMetadata)
            {
                sb.Append(" Type: ").Append(rawPayload.GetType().Name).Append('.');
            }

            if (!effective.SummaryOnly && collection.Count > 0)
            {
                int take = effective.MaxItems > 0 ? Math.Min(effective.MaxItems, collection.Count) : collection.Count;
                try
                {
                    var sample = JArray.FromObject(collection.Cast<object>().Take(take).ToList());
                    sb.Append(" Sample(").Append(take.ToString(CultureInfo.InvariantCulture)).Append("): ")
                      .Append(sample.ToString(Newtonsoft.Json.Formatting.None));
                }
                catch (Exception ex) when (ex is Newtonsoft.Json.JsonException || ex is ArgumentException)
                {
                    // Non-serializable items: keep the count summary only.
                }
            }

            return InMemoryContextEngine.Truncate(sb.ToString(), effective.MaxChars);
        }
    }
}
