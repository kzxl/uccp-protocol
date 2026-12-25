using System.Collections.Generic;
using UCCP.Core.Contracts.Context;

namespace UCCP.Adapters.Mcp
{
    /// <summary>Optional v2.1 settings for <see cref="McpServerDispatcher"/>. Every member has a safe default.</summary>
    public class McpServerOptions
    {
        /// <summary>Protocol revision advertised when the client does not request a supported one.</summary>
        public const string DefaultProtocolVersion = "2025-06-18";

        /// <summary>Server name reported by <c>initialize</c>.</summary>
        public string ServerName { get; set; } = "uccp";

        /// <summary>Server version reported by <c>initialize</c>.</summary>
        public string ServerVersion { get; set; } = "2.1.0";

        /// <summary>Protocol revisions this server accepts, newest first. The first entry is the default.</summary>
        public IList<string> SupportedProtocolVersions { get; set; } = new List<string>
        {
            DefaultProtocolVersion,
            "2025-03-26",
            "2024-11-05"
        };

        /// <summary>Optional instructions returned by <c>initialize</c>.</summary>
        public string Instructions { get; set; }

        /// <summary>
        /// Context engine used to serve <c>uccp://context/{handle}</c> resources. When null (default) the
        /// <c>resources/*</c> methods are not exposed and return JSON-RPC <c>-32601</c>, exactly as in v2.0.
        /// For owner binding and TTL metadata, supply an engine implementing <c>IPrincipalBoundContextEngine</c>.
        /// </summary>
        public IContextEngine ContextEngine { get; set; }

        /// <summary>Claim type carrying the caller tenant. Must match the context engine configuration.</summary>
        public string TenantClaimType { get; set; } = "tenant_id";

        /// <summary>Maximum size (characters) of a resource body returned by <c>resources/read</c>. Zero disables the cap.</summary>
        public int MaxResourceChars { get; set; } = 1024 * 1024;
    }
}
