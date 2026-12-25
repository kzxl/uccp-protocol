using System;
using System.Data.Common;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UCCP.Core.Contracts.Storage;

namespace UCCP.Storage.SqlServer
{
    /// <summary>
    /// SQL Server backed <see cref="IContextHandleStore"/> for multi-node deployments (v2.1).
    /// Handles are bearer secrets, so only their SHA-256 hash is persisted. Every lookup and delete is filtered by
    /// tenant, and expired rows are never returned. Payloads are stored as JSON and read back as <see cref="JToken"/>.
    /// </summary>
    public class SqlServerContextHandleStore : SqlServerStoreBase, IContextHandleStore
    {
        /// <summary>Default number of rows removed per statement by <see cref="PruneOlderThanAsync"/>.</summary>
        public const int DefaultPruneBatchSize = 1000;

        public SqlServerContextHandleStore(string connectionString, SqlServerStoreOptions options = null)
            : base(connectionString, options)
        {
        }

        public SqlServerContextHandleStore(Func<DbConnection> connectionFactory, SqlServerStoreOptions options = null)
            : base(connectionFactory, options)
        {
        }

        public Task SaveAsync(ContextHandleEntry entry, CancellationToken cancellationToken = default(CancellationToken))
        {
            if (entry == null) throw new ArgumentNullException(nameof(entry));
            if (string.IsNullOrEmpty(entry.Handle)) throw new ArgumentException("Handle is required.", nameof(entry));

            var now = DateTime.UtcNow;
            return ExecuteAsync(
                Statements.ContextHandleInsert,
                new
                {
                    HandleHash = HashHandle(entry.Handle),
                    TenantId = NormalizeTenant(entry.TenantId),
                    OwnerId = string.IsNullOrEmpty(entry.OwnerId) ? null : entry.OwnerId,
                    PayloadJson = entry.Data == null ? null : SerializePayload(entry.Data),
                    CreatedUtc = entry.CreatedUtc == default(DateTime) ? now : AsUtc(entry.CreatedUtc),
                    ExpiresUtc = AsUtc(entry.ExpiresUtc)
                },
                cancellationToken);
        }

        public async Task<ContextHandleEntry> TryGetAsync(string handle, string tenantId, CancellationToken cancellationToken = default(CancellationToken))
        {
            if (string.IsNullOrEmpty(handle)) return null;

            var row = await QuerySingleOrDefaultAsync<ContextHandleRow>(
                Statements.ContextHandleSelect,
                new { HandleHash = HashHandle(handle), TenantId = NormalizeTenant(tenantId), NowUtc = DateTime.UtcNow },
                cancellationToken).ConfigureAwait(false);

            if (row == null) return null;

            var expires = AsUtc(row.ExpiresUtc);
            if (expires < DateTime.UtcNow) return null;

            return new ContextHandleEntry
            {
                Handle = handle,
                TenantId = row.TenantId,
                OwnerId = row.OwnerId,
                Data = DeserializePayload(row.PayloadJson),
                CreatedUtc = AsUtc(row.CreatedUtc),
                ExpiresUtc = expires
            };
        }

        public Task RemoveAsync(string handle, string tenantId, CancellationToken cancellationToken = default(CancellationToken))
        {
            if (string.IsNullOrEmpty(handle)) return Task.FromResult(0);

            return ExecuteAsync(
                Statements.ContextHandleDelete,
                new { HandleHash = HashHandle(handle), TenantId = NormalizeTenant(tenantId) },
                cancellationToken);
        }

        /// <summary>
        /// Deletes rows that expired before <paramref name="cutoffUtc"/> in chunks of <paramref name="batchSize"/> rows
        /// (<c>DELETE TOP (@BatchSize)</c>) to keep lock footprints and log growth bounded. Returns the total number of
        /// removed rows.
        /// </summary>
        public async Task<int> PruneOlderThanAsync(
            DateTime cutoffUtc,
            int batchSize = DefaultPruneBatchSize,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            if (batchSize <= 0) throw new ArgumentOutOfRangeException(nameof(batchSize), "Batch size must be positive.");

            var cutoff = AsUtc(cutoffUtc);
            int total = 0;

            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();

                int removed = await ExecuteAsync(
                    Statements.ContextHandlePrune,
                    new { BatchSize = batchSize, CutoffUtc = cutoff },
                    cancellationToken).ConfigureAwait(false);

                if (removed > 0) total += removed;
                if (removed < batchSize) return total;
            }
        }

        /// <summary>Lowercase hexadecimal SHA-256 of the handle; the raw handle is never persisted.</summary>
        public static string HashHandle(string handle)
        {
            if (handle == null) throw new ArgumentNullException(nameof(handle));

            using (var sha = SHA256.Create())
            {
                var bytes = sha.ComputeHash(Encoding.UTF8.GetBytes(handle));
                var builder = new StringBuilder(bytes.Length * 2);
                foreach (var b in bytes)
                {
                    builder.Append(b.ToString("x2", System.Globalization.CultureInfo.InvariantCulture));
                }

                return builder.ToString();
            }
        }

        private static string NormalizeTenant(string tenantId)
        {
            return string.IsNullOrEmpty(tenantId) ? "default" : tenantId;
        }

        private static string SerializePayload(object data)
        {
            var token = data as JToken;
            return token != null ? token.ToString(Formatting.None) : JsonConvert.SerializeObject(data);
        }

        private static object DeserializePayload(string payloadJson)
        {
            if (string.IsNullOrEmpty(payloadJson)) return null;

            try
            {
                return JToken.Parse(payloadJson);
            }
            catch (JsonException)
            {
                return null;
            }
        }

        internal sealed class ContextHandleRow
        {
            public string TenantId { get; set; }
            public string OwnerId { get; set; }
            public string PayloadJson { get; set; }
            public DateTime CreatedUtc { get; set; }
            public DateTime ExpiresUtc { get; set; }
        }
    }
}
