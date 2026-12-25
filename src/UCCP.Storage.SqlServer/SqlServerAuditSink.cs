using System;
using System.Data.Common;
using System.Threading;
using System.Threading.Tasks;
using UCCP.Core.Contracts.Execution;

namespace UCCP.Storage.SqlServer
{
    /// <summary>Append-only SQL Server <see cref="IAuditSink"/>.</summary>
    public class SqlServerAuditSink : SqlServerStoreBase, IAuditSink
    {
        public SqlServerAuditSink(string connectionString, SqlServerStoreOptions options = null)
            : base(connectionString, options)
        {
        }

        public SqlServerAuditSink(Func<DbConnection> connectionFactory, SqlServerStoreOptions options = null)
            : base(connectionFactory, options)
        {
        }

        public Task RecordAsync(AuditEvent auditEvent)
        {
            return RecordAsync(auditEvent, CancellationToken.None);
        }

        public Task RecordAsync(AuditEvent auditEvent, CancellationToken cancellationToken)
        {
            if (auditEvent == null) throw new ArgumentNullException(nameof(auditEvent));

            return ExecuteAsync(
                Statements.AuditEventInsert,
                new
                {
                    EventId = auditEvent.EventId ?? Guid.NewGuid().ToString("D"),
                    RequestId = auditEvent.RequestId,
                    CorrelationId = auditEvent.CorrelationId,
                    CapabilityId = auditEvent.CapabilityId,
                    ActorId = auditEvent.ActorId,
                    TenantId = auditEvent.TenantId,
                    Status = (int)auditEvent.Status,
                    DurationMs = auditEvent.DurationMs,
                    TimestampUtc = auditEvent.TimestampUtc,
                    Summary = auditEvent.Summary,
                    ErrorCode = auditEvent.ErrorCode
                },
                cancellationToken);
        }
    }
}
