using System;
using System.Collections.Generic;

namespace UCCP.Storage.SqlServer
{
    /// <summary>
    /// All SQL text used by the UCCP SQL Server stores, generated from <see cref="SqlServerStoreOptions"/>.
    /// Statements are SQL Server 2012 compatible: existence checks use <c>OBJECT_ID</c> / <c>sys.indexes</c>, upserts use
    /// <c>UPDATE</c> + <c>IF @@ROWCOUNT = 0 INSERT</c> under <c>UPDLOCK, SERIALIZABLE</c>, and no <c>CREATE OR ALTER</c>,
    /// <c>DROP ... IF EXISTS</c>, <c>TRIM</c>, <c>STRING_AGG</c>, <c>OPENJSON</c> or <c>MERGE</c> is emitted.
    /// The text is public so it can be inspected and tested without a database.
    /// </summary>
    public class UccpSqlServerStatements
    {
        public UccpSqlServerStatements()
            : this(new SqlServerStoreOptions())
        {
        }

        public UccpSqlServerStatements(SqlServerStoreOptions options)
        {
            var effective = (options ?? new SqlServerStoreOptions()).Snapshot();

            Schema = effective.Schema;
            IdempotencyTable = Qualify(effective, "Idempotency");
            ApprovalTicketTable = Qualify(effective, "ApprovalTicket");
            AuditEventTable = Qualify(effective, "AuditEvent");
            SagaStateTable = Qualify(effective, "SagaState");

            var prefix = effective.TablePrefix;

            #region DDL

            var ddl = new List<string>();

            if (!string.Equals(effective.Schema, "dbo", StringComparison.OrdinalIgnoreCase))
            {
                // CREATE SCHEMA must be the only statement in its batch, hence the dynamic EXEC.
                ddl.Add($"IF SCHEMA_ID(N'{effective.Schema}') IS NULL EXEC(N'CREATE SCHEMA [{effective.Schema}]');");
            }

            ddl.Add($@"IF OBJECT_ID(N'{IdempotencyTable}', N'U') IS NULL
BEGIN
    CREATE TABLE {IdempotencyTable} (
        [IdempotencyKey] NVARCHAR(200) NOT NULL,
        [IsCompleted] BIT NOT NULL,
        [ResponseJson] NVARCHAR(MAX) NULL,
        [CreatedUtc] DATETIME2(7) NOT NULL,
        [ExpiresUtc] DATETIME2(7) NOT NULL,
        CONSTRAINT [PK_{prefix}Idempotency] PRIMARY KEY CLUSTERED ([IdempotencyKey])
    );
END;");

            ddl.Add(CreateIndex(IdempotencyTable, $"IX_{prefix}Idempotency_ExpiresUtc", "[ExpiresUtc]"));

            ddl.Add($@"IF OBJECT_ID(N'{ApprovalTicketTable}', N'U') IS NULL
BEGIN
    CREATE TABLE {ApprovalTicketTable} (
        [TicketId] NVARCHAR(100) NOT NULL,
        [CapabilityId] NVARCHAR(400) NOT NULL,
        [PayloadJson] NVARCHAR(MAX) NULL,
        [ActorId] NVARCHAR(200) NULL,
        [TenantId] NVARCHAR(200) NULL,
        [RequiredRole] NVARCHAR(200) NULL,
        [Reason] NVARCHAR(2000) NULL,
        [Status] INT NOT NULL,
        [CreatedUtc] DATETIME2(7) NOT NULL,
        [ExpiresUtc] DATETIME2(7) NOT NULL,
        [DecidedBy] NVARCHAR(200) NULL,
        [DecidedUtc] DATETIME2(7) NULL,
        [DecisionNote] NVARCHAR(2000) NULL,
        [ConsumedUtc] DATETIME2(7) NULL,
        CONSTRAINT [PK_{prefix}ApprovalTicket] PRIMARY KEY CLUSTERED ([TicketId])
    );
END;");

            ddl.Add(CreateIndex(ApprovalTicketTable, $"IX_{prefix}ApprovalTicket_Status_Tenant", "[Status], [TenantId], [CreatedUtc]"));

            ddl.Add($@"IF OBJECT_ID(N'{AuditEventTable}', N'U') IS NULL
BEGIN
    CREATE TABLE {AuditEventTable} (
        [Id] BIGINT IDENTITY(1,1) NOT NULL,
        [EventId] NVARCHAR(64) NOT NULL,
        [RequestId] NVARCHAR(100) NULL,
        [CorrelationId] NVARCHAR(100) NULL,
        [CapabilityId] NVARCHAR(400) NULL,
        [ActorId] NVARCHAR(200) NULL,
        [TenantId] NVARCHAR(200) NULL,
        [Status] INT NOT NULL,
        [DurationMs] FLOAT NOT NULL,
        [TimestampUtc] DATETIME2(7) NOT NULL,
        [Summary] NVARCHAR(MAX) NULL,
        [ErrorCode] NVARCHAR(100) NULL,
        CONSTRAINT [PK_{prefix}AuditEvent] PRIMARY KEY CLUSTERED ([Id])
    );
END;");

            ddl.Add(CreateIndex(AuditEventTable, $"IX_{prefix}AuditEvent_Tenant_Timestamp", "[TenantId], [TimestampUtc]"));

            ddl.Add($@"IF OBJECT_ID(N'{SagaStateTable}', N'U') IS NULL
BEGIN
    CREATE TABLE {SagaStateTable} (
        [SagaId] NVARCHAR(100) NOT NULL,
        [WorkflowId] NVARCHAR(400) NULL,
        [TenantId] NVARCHAR(200) NULL,
        [Status] INT NOT NULL,
        [StateJson] NVARCHAR(MAX) NOT NULL,
        [ErrorMessage] NVARCHAR(MAX) NULL,
        [UpdatedUtc] DATETIME2(7) NOT NULL,
        CONSTRAINT [PK_{prefix}SagaState] PRIMARY KEY CLUSTERED ([SagaId])
    );
END;");

            SchemaStatements = ddl.AsReadOnly();

            ContextHandleTable = Qualify(effective, "ContextHandle");

            // v2.1 table, kept in a separate list so the v2.0 SchemaStatements contract is unchanged.
            var contextDdl = new List<string>
            {
                $@"IF OBJECT_ID(N'{ContextHandleTable}', N'U') IS NULL
BEGIN
    CREATE TABLE {ContextHandleTable} (
        [HandleHash] CHAR(64) NOT NULL,
        [TenantId] NVARCHAR(200) NOT NULL,
        [OwnerId] NVARCHAR(200) NULL,
        [PayloadJson] NVARCHAR(MAX) NULL,
        [CreatedUtc] DATETIME2(7) NOT NULL,
        [ExpiresUtc] DATETIME2(7) NOT NULL,
        CONSTRAINT [PK_{prefix}ContextHandle] PRIMARY KEY CLUSTERED ([HandleHash])
    );
END;",
                CreateIndex(ContextHandleTable, $"IX_{prefix}ContextHandle_Tenant_ExpiresUtc", "[TenantId], [ExpiresUtc]"),
                CreateIndex(ContextHandleTable, $"IX_{prefix}ContextHandle_ExpiresUtc", "[ExpiresUtc]")
            };

            ContextHandleSchemaStatements = contextDdl.AsReadOnly();

            var all = new List<string>(ddl);
            all.AddRange(contextDdl);
            AllSchemaStatements = all.AsReadOnly();

            #endregion

            #region Idempotency

            IdempotencySelect = $@"SELECT [IdempotencyKey], [IsCompleted], [ResponseJson], [CreatedUtc], [ExpiresUtc]
FROM {IdempotencyTable}
WHERE [IdempotencyKey] = @Key AND [ExpiresUtc] >= @NowUtc;";

            IdempotencyReserve = $@"SET NOCOUNT ON;
DELETE FROM {IdempotencyTable}
WHERE [IdempotencyKey] = @Key AND [ExpiresUtc] < @NowUtc;
INSERT INTO {IdempotencyTable} ([IdempotencyKey], [IsCompleted], [ResponseJson], [CreatedUtc], [ExpiresUtc])
VALUES (@Key, 0, NULL, @NowUtc, @ExpiresUtc);
SELECT 1;";

            IdempotencyUpsert = $@"SET NOCOUNT ON;
SET XACT_ABORT ON;
BEGIN TRANSACTION;
UPDATE {IdempotencyTable} WITH (UPDLOCK, SERIALIZABLE)
SET [IsCompleted] = @IsCompleted, [ResponseJson] = @ResponseJson, [ExpiresUtc] = @ExpiresUtc
WHERE [IdempotencyKey] = @Key;
IF @@ROWCOUNT = 0
BEGIN
    INSERT INTO {IdempotencyTable} ([IdempotencyKey], [IsCompleted], [ResponseJson], [CreatedUtc], [ExpiresUtc])
    VALUES (@Key, @IsCompleted, @ResponseJson, @CreatedUtc, @ExpiresUtc);
END;
COMMIT TRANSACTION;";

            IdempotencyDelete = $"DELETE FROM {IdempotencyTable} WHERE [IdempotencyKey] = @Key;";

            IdempotencyPurgeExpired = $"DELETE FROM {IdempotencyTable} WHERE [ExpiresUtc] < @NowUtc;";

            #endregion

            #region Approval tickets

            const string ticketColumns = "[TicketId], [CapabilityId], [PayloadJson], [ActorId], [TenantId], [RequiredRole], [Reason], [Status], [CreatedUtc], [ExpiresUtc], [DecidedBy], [DecidedUtc], [DecisionNote], [ConsumedUtc]";

            ApprovalTicketInsert = $@"INSERT INTO {ApprovalTicketTable} ({ticketColumns})
VALUES (@TicketId, @CapabilityId, @PayloadJson, @ActorId, @TenantId, @RequiredRole, @Reason, @Status, @CreatedUtc, @ExpiresUtc, @DecidedBy, @DecidedUtc, @DecisionNote, @ConsumedUtc);";

            ApprovalTicketSelect = $@"SELECT {ticketColumns}
FROM {ApprovalTicketTable}
WHERE [TicketId] = @TicketId;";

            ApprovalTicketUpdate = $@"UPDATE {ApprovalTicketTable}
SET [Status] = @Status, [ExpiresUtc] = @ExpiresUtc, [DecidedBy] = @DecidedBy, [DecidedUtc] = @DecidedUtc,
    [DecisionNote] = @DecisionNote, [ConsumedUtc] = @ConsumedUtc
WHERE [TicketId] = @TicketId AND [Status] = @ExpectedStatus AND ([ExpiresUtc] >= @NowUtc OR @Status = 3);";

            ApprovalTicketListPending = $@"SELECT TOP (@MaxResults) {ticketColumns}
FROM {ApprovalTicketTable}
WHERE [Status] = @PendingStatus AND [ExpiresUtc] >= @NowUtc AND (@TenantId IS NULL OR [TenantId] = @TenantId)
ORDER BY [CreatedUtc];";

            #endregion

            #region Audit

            AuditEventInsert = $@"INSERT INTO {AuditEventTable} ([EventId], [RequestId], [CorrelationId], [CapabilityId], [ActorId], [TenantId], [Status], [DurationMs], [TimestampUtc], [Summary], [ErrorCode])
VALUES (@EventId, @RequestId, @CorrelationId, @CapabilityId, @ActorId, @TenantId, @Status, @DurationMs, @TimestampUtc, @Summary, @ErrorCode);";

            #endregion

            #region Saga state

            SagaStateUpsert = $@"SET NOCOUNT ON;
SET XACT_ABORT ON;
BEGIN TRANSACTION;
UPDATE {SagaStateTable} WITH (UPDLOCK, SERIALIZABLE)
SET [WorkflowId] = @WorkflowId, [TenantId] = @TenantId, [Status] = @Status, [StateJson] = @StateJson,
    [ErrorMessage] = @ErrorMessage, [UpdatedUtc] = @UpdatedUtc
WHERE [SagaId] = @SagaId;
IF @@ROWCOUNT = 0
BEGIN
    INSERT INTO {SagaStateTable} ([SagaId], [WorkflowId], [TenantId], [Status], [StateJson], [ErrorMessage], [UpdatedUtc])
    VALUES (@SagaId, @WorkflowId, @TenantId, @Status, @StateJson, @ErrorMessage, @UpdatedUtc);
END;
COMMIT TRANSACTION;";

            SagaStateSelect = $"SELECT [StateJson] FROM {SagaStateTable} WHERE [SagaId] = @SagaId;";

            #endregion

            #region Context handles

            ContextHandleInsert = $@"INSERT INTO {ContextHandleTable} ([HandleHash], [TenantId], [OwnerId], [PayloadJson], [CreatedUtc], [ExpiresUtc])
VALUES (@HandleHash, @TenantId, @OwnerId, @PayloadJson, @CreatedUtc, @ExpiresUtc);";

            ContextHandleSelect = $@"SELECT [TenantId], [OwnerId], [PayloadJson], [CreatedUtc], [ExpiresUtc]
FROM {ContextHandleTable}
WHERE [HandleHash] = @HandleHash AND [TenantId] = @TenantId AND [ExpiresUtc] >= @NowUtc;";

            ContextHandleDelete = $"DELETE FROM {ContextHandleTable} WHERE [HandleHash] = @HandleHash AND [TenantId] = @TenantId;";

            ContextHandlePrune = $"DELETE TOP (@BatchSize) FROM {ContextHandleTable} WHERE [ExpiresUtc] < @CutoffUtc;";

            #endregion
        }

        public string Schema { get; }
        public string IdempotencyTable { get; }
        public string ApprovalTicketTable { get; }
        public string AuditEventTable { get; }
        public string SagaStateTable { get; }

        /// <summary>Idempotent DDL statements, executed one per batch in list order.</summary>
        public IReadOnlyList<string> SchemaStatements { get; }

        public string IdempotencySelect { get; }
        public string IdempotencyReserve { get; }
        public string IdempotencyUpsert { get; }
        public string IdempotencyDelete { get; }
        public string IdempotencyPurgeExpired { get; }

        public string ApprovalTicketInsert { get; }
        public string ApprovalTicketSelect { get; }
        public string ApprovalTicketUpdate { get; }
        public string ApprovalTicketListPending { get; }

        public string AuditEventInsert { get; }

        public string SagaStateUpsert { get; }
        public string SagaStateSelect { get; }

        /// <summary>Context handle table (v2.1).</summary>
        public string ContextHandleTable { get; }

        /// <summary>Idempotent DDL for the v2.1 context handle table and its indexes.</summary>
        public IReadOnlyList<string> ContextHandleSchemaStatements { get; }

        /// <summary><see cref="SchemaStatements"/> followed by <see cref="ContextHandleSchemaStatements"/>.</summary>
        public IReadOnlyList<string> AllSchemaStatements { get; }

        public string ContextHandleInsert { get; }

        /// <summary>Tenant-filtered, expiry-filtered lookup by handle hash.</summary>
        public string ContextHandleSelect { get; }

        public string ContextHandleDelete { get; }

        /// <summary>Chunked delete of rows expired before <c>@CutoffUtc</c>, at most <c>@BatchSize</c> rows per statement.</summary>
        public string ContextHandlePrune { get; }

        private static string Qualify(SqlServerStoreOptions options, string table)
        {
            return $"[{options.Schema}].[{options.TablePrefix}{table}]";
        }

        private static string CreateIndex(string table, string indexName, string columns)
        {
            return $@"IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE [name] = N'{indexName}' AND [object_id] = OBJECT_ID(N'{table}'))
BEGIN
    CREATE NONCLUSTERED INDEX [{indexName}] ON {table} ({columns});
END;";
        }
    }
}
