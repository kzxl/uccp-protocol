using System.Data;
using UCCP.Core.Contracts.Envelopes;
using UCCP.Core.Contracts.Execution;
using UCCP.Core.Contracts.Storage;
using UCCP.Storage.SqlServer;

namespace UCCP.Tests
{
    public class SqlServerStoreTests
    {
        private static readonly string[] ForbiddenSql2012Tokens =
        {
            "CREATE OR ALTER",
            "DROP TABLE IF EXISTS",
            "DROP INDEX IF EXISTS",
            "TRIM(",
            "STRING_AGG",
            "OPENJSON",
            "JSON_VALUE",
            "CONCAT_WS",
            "MERGE ",
            "GO\n"
        };

        private readonly FakeDatabase _db = new FakeDatabase();

        private static IEnumerable<string> AllStatements(UccpSqlServerStatements statements)
        {
            return statements.SchemaStatements.Concat(new[]
            {
                statements.IdempotencySelect,
                statements.IdempotencyReserve,
                statements.IdempotencyUpsert,
                statements.IdempotencyDelete,
                statements.IdempotencyPurgeExpired,
                statements.ApprovalTicketInsert,
                statements.ApprovalTicketSelect,
                statements.ApprovalTicketUpdate,
                statements.ApprovalTicketListPending,
                statements.AuditEventInsert,
                statements.SagaStateUpsert,
                statements.SagaStateSelect
            });
        }

        private static DataTable TicketTable(params ApprovalTicket[] tickets)
        {
            var table = new DataTable();
            table.Columns.Add("TicketId", typeof(string));
            table.Columns.Add("CapabilityId", typeof(string));
            table.Columns.Add("PayloadJson", typeof(string));
            table.Columns.Add("ActorId", typeof(string));
            table.Columns.Add("TenantId", typeof(string));
            table.Columns.Add("RequiredRole", typeof(string));
            table.Columns.Add("Reason", typeof(string));
            table.Columns.Add("Status", typeof(int));
            table.Columns.Add("CreatedUtc", typeof(DateTime));
            table.Columns.Add("ExpiresUtc", typeof(DateTime));
            table.Columns.Add("DecidedBy", typeof(string));
            table.Columns.Add("DecidedUtc", typeof(DateTime));
            table.Columns.Add("DecisionNote", typeof(string));
            table.Columns.Add("ConsumedUtc", typeof(DateTime));

            foreach (var t in tickets)
            {
                table.Rows.Add(
                    t.TicketId, t.CapabilityId, t.PayloadJson, t.ActorId, t.TenantId,
                    (object?)t.RequiredRole ?? DBNull.Value, (object?)t.Reason ?? DBNull.Value, (int)t.Status,
                    t.CreatedUtc, t.ExpiresUtc, (object?)t.DecidedBy ?? DBNull.Value,
                    (object?)t.DecidedUtc ?? DBNull.Value, (object?)t.DecisionNote ?? DBNull.Value,
                    (object?)t.ConsumedUtc ?? DBNull.Value);
            }

            return table;
        }

        [Fact]
        public void Statements_AreSqlServer2012Compatible()
        {
            var statements = new UccpSqlServerStatements(new SqlServerStoreOptions { Schema = "uccp" });

            foreach (var sql in AllStatements(statements))
            {
                var upper = sql.ToUpperInvariant().Replace("\r\n", "\n");
                foreach (var token in ForbiddenSql2012Tokens)
                {
                    Assert.DoesNotContain(token, upper);
                }
            }
        }

        [Fact]
        public void SchemaStatements_GuardEveryCreateWithExistenceCheck()
        {
            var statements = new UccpSqlServerStatements();
            var ddl = statements.SchemaStatements;

            Assert.Equal(4, ddl.Count(s => s.Contains("CREATE TABLE")));
            Assert.Equal(3, ddl.Count(s => s.Contains("CREATE NONCLUSTERED INDEX")));
            foreach (var statement in ddl.Where(s => s.Contains("CREATE TABLE")))
            {
                Assert.StartsWith("IF OBJECT_ID(N'", statement);
                Assert.Contains("', N'U') IS NULL", statement);
            }

            foreach (var statement in ddl.Where(s => s.Contains("CREATE NONCLUSTERED INDEX")))
            {
                Assert.StartsWith("IF NOT EXISTS (SELECT 1 FROM sys.indexes", statement);
            }

            Assert.DoesNotContain(ddl, s => s.Contains("CREATE SCHEMA"));
        }

        [Fact]
        public void CustomSchemaAndPrefix_AreQualifiedAndSchemaCreatedViaExec()
        {
            var statements = new UccpSqlServerStatements(new SqlServerStoreOptions { Schema = "orchestration", TablePrefix = "Agent" });

            Assert.Equal("[orchestration].[AgentIdempotency]", statements.IdempotencyTable);
            Assert.Equal("[orchestration].[AgentSagaState]", statements.SagaStateTable);
            Assert.StartsWith("IF SCHEMA_ID(N'orchestration') IS NULL EXEC(N'CREATE SCHEMA [orchestration]');", statements.SchemaStatements[0]);
            Assert.Contains("[orchestration].[AgentApprovalTicket]", statements.ApprovalTicketUpdate);
        }

        [Theory]
        [InlineData("dbo]; DROP TABLE x; --", "Uccp")]
        [InlineData("dbo", "Uccp'")]
        [InlineData("", "Uccp")]
        public void InvalidIdentifiers_AreRejected(string schema, string prefix)
        {
            Assert.Throws<ArgumentException>(() => new UccpSqlServerStatements(new SqlServerStoreOptions { Schema = schema, TablePrefix = prefix }));
        }

        [Fact]
        public async Task SchemaInitializer_ExecutesEachStatementInOrder()
        {
            var initializer = new UccpSqlServerSchemaInitializer(_db.CreateConnection, new SqlServerStoreOptions { CommandTimeoutSeconds = 45 });

            await initializer.InitializeAsync();

            Assert.Equal(initializer.GetStatements(), _db.Commands.Select(c => c.CommandText));
            Assert.All(_db.Commands, c => Assert.Equal(45, c.CommandTimeout));
            Assert.True(_db.OpenCount >= initializer.GetStatements().Count);
        }

        [Fact]
        public async Task IdempotencyStore_TryReserve_SendsAtomicStatementAndMapsScalar()
        {
            var store = new SqlServerIdempotencyStore(_db.CreateConnection);
            _db.Responder = c => c.Parameters["Key"] as string == "free" ? 1 : 0;

            var reserved = await store.TryReserveAsync("free", TimeSpan.FromMinutes(5));
            var taken = await store.TryReserveAsync("taken", TimeSpan.FromMinutes(5));

            Assert.True(reserved);
            Assert.False(taken);
            var command = _db.Commands[0];
            Assert.Equal(store.Statements.IdempotencyReserve, command.CommandText);
            Assert.Contains("DELETE FROM", command.CommandText);
            Assert.Contains("INSERT INTO", command.CommandText);
            var now = (DateTime)command.Parameters["NowUtc"]!;
            var expires = (DateTime)command.Parameters["ExpiresUtc"]!;
            Assert.Equal(TimeSpan.FromMinutes(5), expires - now);
        }

        [Fact]
        public async Task IdempotencyStore_TryGet_MapsRow_AndSaveSendsUpsertParameters()
        {
            var store = new SqlServerIdempotencyStore(_db.CreateConnection);
            var table = new DataTable();
            table.Columns.Add("IdempotencyKey", typeof(string));
            table.Columns.Add("IsCompleted", typeof(bool));
            table.Columns.Add("ResponseJson", typeof(string));
            table.Columns.Add("CreatedUtc", typeof(DateTime));
            table.Columns.Add("ExpiresUtc", typeof(DateTime));
            table.Rows.Add("k1", true, "{\"status\":0}", new DateTime(2026, 1, 1), new DateTime(2026, 1, 2));
            _db.Responder = c => c.CommandText == store.Statements.IdempotencySelect ? table : (object)0;

            var record = await store.TryGetAsync("k1");
            await store.SaveAsync(new IdempotencyRecord { Key = "k1", IsCompleted = true, ResponseJson = "{}" }, TimeSpan.FromMinutes(1));

            Assert.NotNull(record);
            Assert.True(record!.IsCompleted);
            Assert.Equal("{\"status\":0}", record.ResponseJson);
            Assert.Equal(DateTimeKind.Utc, record.ExpiresUtc.Kind);
            var save = _db.Commands[1];
            Assert.Equal(store.Statements.IdempotencyUpsert, save.CommandText);
            Assert.Equal(true, save.Parameters["IsCompleted"]);
            Assert.Equal("{}", save.Parameters["ResponseJson"]);
        }

        [Fact]
        public async Task ApprovalStore_Update_UsesExpectedStatusForOptimisticConcurrency()
        {
            var store = new SqlServerApprovalTicketStore(_db.CreateConnection);
            var affected = 1;
            _db.Responder = c => affected;
            var ticket = new ApprovalTicket { TicketId = "appr_ticket:1", Status = ApprovalTicketStatus.Approved, DecidedBy = "approver" };

            var first = await store.UpdateAsync(ticket, ApprovalTicketStatus.Pending);
            affected = 0;
            var second = await store.UpdateAsync(ticket, ApprovalTicketStatus.Pending);

            Assert.True(first);
            Assert.False(second);
            var command = _db.Commands[0];
            Assert.Contains("WHERE [TicketId] = @TicketId AND [Status] = @ExpectedStatus", command.CommandText);
            Assert.Equal((int)ApprovalTicketStatus.Pending, command.Parameters["ExpectedStatus"]);
            Assert.Equal((int)ApprovalTicketStatus.Approved, command.Parameters["Status"]);
            Assert.Equal("approver", command.Parameters["DecidedBy"]);
        }

        [Fact]
        public async Task ApprovalStore_GetAndListPending_MapRowsIncludingNulls()
        {
            var store = new SqlServerApprovalTicketStore(_db.CreateConnection);
            var source = new ApprovalTicket
            {
                TicketId = "appr_ticket:2",
                CapabilityId = "documents.record.publish@v1",
                PayloadJson = "{}",
                ActorId = "requester",
                TenantId = "tenant_a",
                Status = ApprovalTicketStatus.Pending,
                CreatedUtc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
                ExpiresUtc = new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc)
            };
            _db.Responder = c => TicketTable(source);

            var ticket = await store.GetAsync("appr_ticket:2");
            var pending = await store.ListPendingAsync(null, 5);

            Assert.NotNull(ticket);
            Assert.Equal(ApprovalTicketStatus.Pending, ticket!.Status);
            Assert.Null(ticket.DecidedUtc);
            Assert.Null(ticket.RequiredRole);
            Assert.Single(pending);
            var list = _db.Commands[1];
            Assert.StartsWith("SELECT TOP (@MaxResults)", list.CommandText);
            Assert.Equal(5, list.Parameters["MaxResults"]);
            Assert.Null(list.Parameters["TenantId"]);
            Assert.Equal((int)ApprovalTicketStatus.Pending, list.Parameters["PendingStatus"]);
        }

        [Fact]
        public async Task ApprovalStore_Create_SendsInsertWithAllColumns()
        {
            var store = new SqlServerApprovalTicketStore(_db.CreateConnection);
            _db.Responder = c => 1;

            await store.CreateAsync(new ApprovalTicket
            {
                TicketId = "appr_ticket:3",
                CapabilityId = "documents.record.publish@v1",
                ActorId = "requester",
                TenantId = "tenant_a",
                Status = ApprovalTicketStatus.Pending,
                ExpiresUtc = DateTime.UtcNow.AddHours(1)
            });

            var command = Assert.Single(_db.Commands);
            Assert.StartsWith("INSERT INTO [dbo].[UccpApprovalTicket]", command.CommandText);
            Assert.Equal("appr_ticket:3", command.Parameters["TicketId"]);
            Assert.Equal(0, command.Parameters["Status"]);
            Assert.True(command.Parameters.ContainsKey("ConsumedUtc"));
        }

        [Fact]
        public async Task AuditSink_InsertsEventParameters()
        {
            var sink = new SqlServerAuditSink(_db.CreateConnection);
            _db.Responder = c => 1;

            await sink.RecordAsync(new AuditEvent
            {
                RequestId = "req-1",
                CapabilityId = "documents.record.search@v1",
                ActorId = "user_1",
                TenantId = "tenant_a",
                Status = ExecutionStatus.Failed,
                DurationMs = 12.5,
                ErrorCode = "UCCP_403_FORBIDDEN"
            });

            var command = Assert.Single(_db.Commands);
            Assert.StartsWith("INSERT INTO [dbo].[UccpAuditEvent]", command.CommandText);
            Assert.Equal((int)ExecutionStatus.Failed, command.Parameters["Status"]);
            Assert.Equal(12.5, command.Parameters["DurationMs"]);
            Assert.Equal("UCCP_403_FORBIDDEN", command.Parameters["ErrorCode"]);
            Assert.False(string.IsNullOrEmpty(command.Parameters["EventId"] as string));
        }

        [Fact]
        public async Task SagaStore_SaveAndGet_RoundTripsCheckpointJson()
        {
            var store = new SqlServerSagaStateStore(_db.CreateConnection);
            string? persisted = null;
            _db.Responder = c =>
            {
                if (c.CommandText == store.Statements.SagaStateUpsert)
                {
                    persisted = (string?)c.Parameters["StateJson"];
                    return 1;
                }

                return persisted;
            };

            var state = new SagaState
            {
                SagaId = "saga-sql",
                WorkflowId = "wf.sql@v1",
                TenantId = "tenant_a",
                Status = SagaStatus.Compensating,
                CompletedStepIds = new List<string> { "first" },
                CompensatedStepIds = new List<string> { "first" },
                StepOutputs = { ["first"] = new Newtonsoft.Json.Linq.JObject { ["summary"] = "s", ["data"] = new Newtonsoft.Json.Linq.JObject { ["n"] = 1 } } }
            };

            await store.SaveAsync(state);
            var loaded = await store.GetAsync("saga-sql");

            var save = _db.Commands[0];
            Assert.Equal((int)SagaStatus.Compensating, save.Parameters["Status"]);
            Assert.Equal("wf.sql@v1", save.Parameters["WorkflowId"]);
            Assert.NotNull(loaded);
            Assert.Equal(SagaStatus.Compensating, loaded!.Status);
            Assert.Equal(new[] { "first" }, loaded.CompensatedStepIds);
            Assert.Equal(1, (int)loaded.StepOutputs["FIRST"]["data"]!["n"]!);
        }

        [Fact]
        public async Task SagaStore_GetUnknown_ReturnsNull()
        {
            var store = new SqlServerSagaStateStore(_db.CreateConnection);
            _db.Responder = c => null;

            Assert.Null(await store.GetAsync("missing"));
            Assert.Contains("WHERE [SagaId] = @SagaId", _db.Commands[0].CommandText);
        }
    }
}
