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
    /// Context engine issuing HMAC-signed, tenant-scoped opaque handles. Handle format (unchanged from v1.0):
    /// <c>ctx_hnd:{tenantId}:{id}:{base64url(HMACSHA256(secret, "{tenantId}:{id}"))}</c>.
    /// </summary>
    public class InMemoryContextEngine : IContextEngine, IContextCompressor, IDisposable
    {
        private const string HandlePrefix = "ctx_hnd";

        private readonly byte[] _hmacSecret;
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

            if (string.IsNullOrEmpty(options.Secret))
            {
                _hmacSecret = new byte[32];
                using (var rng = RandomNumberGenerator.Create())
                {
                    rng.GetBytes(_hmacSecret);
                }
            }
            else
            {
                _hmacSecret = Encoding.UTF8.GetBytes(options.Secret);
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

        public async Task<string> StoreContextAsync(string tenantId, object data, TimeSpan ttl)
        {
            if (string.IsNullOrEmpty(tenantId)) tenantId = "default";
            if (tenantId.IndexOf(':') >= 0)
            {
                throw new ArgumentException("Tenant identifier must not contain ':'.", nameof(tenantId));
            }

            var id = Guid.NewGuid().ToString("N");
            var signature = ComputeSignature($"{tenantId}:{id}");
            var handle = $"{HandlePrefix}:{tenantId}:{id}:{signature}";
            var now = DateTime.UtcNow;

            await _store.SaveAsync(new ContextHandleEntry
            {
                Handle = handle,
                TenantId = tenantId,
                Data = data,
                CreatedUtc = now,
                ExpiresUtc = now.Add(ttl)
            }).ConfigureAwait(false);

            return handle;
        }

        public async Task<T> ResolveContextAsync<T>(string tenantId, string contextHandle)
        {
            if (string.IsNullOrEmpty(contextHandle)) return default(T);

            var parts = contextHandle.Split(':');
            if (parts.Length != 4 || parts[0] != HandlePrefix)
            {
                throw new ArgumentException("Invalid context handle format.", nameof(contextHandle));
            }

            var handleTenant = parts[1];
            var handleId = parts[2];
            var providedSignature = parts[3];

            var expectedSignature = ComputeSignature($"{handleTenant}:{handleId}");
            if (!CryptoUtilities.FixedTimeEquals(expectedSignature, providedSignature))
            {
                throw new UnauthorizedAccessException($"Security violation: Context handle '{contextHandle}' signature verification failed (tampered handle).");
            }

            var normalizedTenant = string.IsNullOrEmpty(tenantId) ? "default" : tenantId;
            if (!handleTenant.Equals(normalizedTenant, StringComparison.OrdinalIgnoreCase))
            {
                throw new UnauthorizedAccessException($"Tenant isolation violation: Context belongs to tenant '{handleTenant}', not '{normalizedTenant}'.");
            }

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

        private string ComputeSignature(string rawData)
        {
            using (var hmac = new HMACSHA256(_hmacSecret))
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
