using System;
using System.Data.Common;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using UCCP.Core.Contracts.Storage;

namespace UCCP.Storage.SqlServer
{
    /// <summary>
    /// SQL Server backed <see cref="ISagaStateStore"/>. The full checkpoint is stored as JSON; status, workflow and tenant
    /// are duplicated into columns for operational queries.
    /// </summary>
    public class SqlServerSagaStateStore : SqlServerStoreBase, ISagaStateStore
    {
        private static readonly JsonSerializerSettings SerializerSettings = new JsonSerializerSettings
        {
            DateTimeZoneHandling = DateTimeZoneHandling.Utc,
            NullValueHandling = NullValueHandling.Include
        };

        public SqlServerSagaStateStore(string connectionString, SqlServerStoreOptions options = null)
            : base(connectionString, options)
        {
        }

        public SqlServerSagaStateStore(Func<DbConnection> connectionFactory, SqlServerStoreOptions options = null)
            : base(connectionFactory, options)
        {
        }

        public Task SaveAsync(SagaState state, CancellationToken cancellationToken = default(CancellationToken))
        {
            if (state == null) throw new ArgumentNullException(nameof(state));
            if (string.IsNullOrEmpty(state.SagaId)) throw new ArgumentException("SagaId is required.", nameof(state));

            var copy = state.Clone();
            copy.UpdatedUtc = DateTime.UtcNow;

            return ExecuteAsync(
                Statements.SagaStateUpsert,
                new
                {
                    SagaId = copy.SagaId,
                    WorkflowId = copy.WorkflowId,
                    TenantId = copy.TenantId,
                    Status = (int)copy.Status,
                    StateJson = Serialize(copy),
                    ErrorMessage = copy.ErrorMessage,
                    UpdatedUtc = copy.UpdatedUtc
                },
                cancellationToken);
        }

        public async Task<SagaState> GetAsync(string sagaId, CancellationToken cancellationToken = default(CancellationToken))
        {
            if (string.IsNullOrEmpty(sagaId)) return null;

            var json = await ExecuteScalarAsync<string>(
                Statements.SagaStateSelect,
                new { SagaId = sagaId },
                cancellationToken).ConfigureAwait(false);

            return string.IsNullOrEmpty(json) ? null : Deserialize(json);
        }

        /// <summary>Serializes a saga checkpoint exactly as it is persisted in the <c>StateJson</c> column.</summary>
        public static string Serialize(SagaState state)
        {
            return JsonConvert.SerializeObject(state, Formatting.None, SerializerSettings);
        }

        public static SagaState Deserialize(string json)
        {
            return JsonConvert.DeserializeObject<SagaState>(json, SerializerSettings);
        }
    }
}
