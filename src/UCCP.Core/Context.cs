using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Threading.Tasks;

namespace UCCP.Core.Contracts.Context
{
    public class ExecutionContextData
    {
        public string TenantId { get; set; } = "default";
        public string UserId { get; set; }
        public string UserName { get; set; }
        public List<string> Roles { get; set; } = new List<string>();
        public List<string> Permissions { get; set; } = new List<string>();
        public Dictionary<string, object> BusinessAttributes { get; set; } = new Dictionary<string, object>();
        public Dictionary<string, object> AmbientData { get; set; } = new Dictionary<string, object>();
        public ClaimsPrincipal Principal { get; set; }
    }

    public interface IContextEngine
    {
        Task<string> StoreContextAsync(string tenantId, object data, TimeSpan ttl);

        Task<T> ResolveContextAsync<T>(string tenantId, string contextHandle);

        Task<ExecutionContextData> HydrateExecutionContextAsync(ClaimsPrincipal principal, string contextHandle);
    }

    /// <summary>Controls how raw capability output is condensed before being returned to an agent.</summary>
    public class ContextHydrationOptions
    {
        /// <summary>Maximum number of characters of the compressed text. Zero or negative disables the cap.</summary>
        public int MaxChars { get; set; } = 2000;

        /// <summary>Maximum number of collection items to include. Zero or negative disables the cap.</summary>
        public int MaxItems { get; set; } = 20;

        /// <summary>When true only a summary line is produced, without item samples.</summary>
        public bool SummaryOnly { get; set; }

        /// <summary>When true metadata such as item counts and type names is included.</summary>
        public bool IncludeMetadata { get; set; } = true;
    }

    /// <summary>
    /// External context engine seam: condenses a raw payload (for example a large result set) into a
    /// compact, token-efficient textual representation. Returns null when the payload is not supported.
    /// </summary>
    public interface IContextCompressor
    {
        string Compress(object rawPayload, ContextHydrationOptions options);
    }
}
