using System;
using System.Data.Common;
using System.Threading;
using System.Threading.Tasks;
using UCCP.Core.Contracts.Storage;

namespace UCCP.Storage.SqlServer
{
    /// <summary>SQL Server backed <see cref="IIdempotencyStore"/> safe for multi-node deployments.</summary>
    public class SqlServerIdempotencyStore : SqlServerStoreBase, IIdempotencyStore
    {
        public SqlServerIdempotencyStore(string connectionString, SqlServerStoreOptions options = null)
            : base(connectionString, options)
        {
        }

        public SqlServerIdempotencyStore(Func<DbConnection> connectionFactory, SqlServerStoreOptions options = null)
            : base(connectionFactory, options)
        {
        }

        public async Task<IdempotencyRecord> TryGetAsync(string key, CancellationToken cancellationToken = default(CancellationToken))
        {
            if (string.IsNullOrEmpty(key)) return null;

            var row = await QuerySingleOrDefaultAsync<IdempotencyRow>(
                Statements.IdempotencySelect,
                new { Key = key, NowUtc = DateTime.UtcNow },
                cancellationToken).ConfigureAwait(false);

            if (row == null) return null;

            return new IdempotencyRecord
            {
                Key = row.IdempotencyKey,
                IsCompleted = row.IsCompleted,
                ResponseJson = row.ResponseJson,
                CreatedUtc = AsUtc(row.CreatedUtc),
                ExpiresUtc = AsUtc(row.ExpiresUtc)
            };
        }

        public async Task<bool> TryReserveAsync(string key, TimeSpan ttl, CancellationToken cancellationToken = default(CancellationToken))
        {
            if (string.IsNullOrEmpty(key)) throw new ArgumentNullException(nameof(key));

            var now = DateTime.UtcNow;
            try
            {
                int inserted = await ExecuteScalarAsync<int>(
                    Statements.IdempotencyReserve,
                    new { Key = key, NowUtc = now, ExpiresUtc = now.Add(ttl) },
                    cancellationToken).ConfigureAwait(false);

                return inserted == 1;
            }
            catch (Exception ex) when (IsDuplicateKey(ex))
            {
                // A concurrent request reserved the key first.
                return false;
            }
        }

        public Task SaveAsync(IdempotencyRecord record, TimeSpan ttl, CancellationToken cancellationToken = default(CancellationToken))
        {
            if (record == null) throw new ArgumentNullException(nameof(record));
            if (string.IsNullOrEmpty(record.Key)) throw new ArgumentException("Idempotency record key is required.", nameof(record));

            var now = DateTime.UtcNow;
            return ExecuteAsync(
                Statements.IdempotencyUpsert,
                new
                {
                    Key = record.Key,
                    IsCompleted = record.IsCompleted,
                    ResponseJson = record.ResponseJson,
                    CreatedUtc = record.CreatedUtc == default(DateTime) ? now : record.CreatedUtc,
                    ExpiresUtc = now.Add(ttl)
                },
                cancellationToken);
        }

        public Task RemoveAsync(string key, CancellationToken cancellationToken = default(CancellationToken))
        {
            if (string.IsNullOrEmpty(key)) return Task.FromResult(0);
            return ExecuteAsync(Statements.IdempotencyDelete, new { Key = key }, cancellationToken);
        }

        /// <summary>Deletes expired records. Returns the number of removed rows.</summary>
        public Task<int> PurgeExpiredAsync(CancellationToken cancellationToken = default(CancellationToken))
        {
            return ExecuteAsync(Statements.IdempotencyPurgeExpired, new { NowUtc = DateTime.UtcNow }, cancellationToken);
        }

        internal sealed class IdempotencyRow
        {
            public string IdempotencyKey { get; set; }
            public bool IsCompleted { get; set; }
            public string ResponseJson { get; set; }
            public DateTime CreatedUtc { get; set; }
            public DateTime ExpiresUtc { get; set; }
        }
    }
}
