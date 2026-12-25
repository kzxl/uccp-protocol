using System.Data;
using Newtonsoft.Json.Linq;
using UCCP.Core.Contracts.Storage;
using UCCP.Runtime.Context;
using UCCP.Runtime.Security;
using UCCP.Storage.SqlServer;

namespace UCCP.Tests
{
    public class V21SqlServerContextHandleStoreTests
    {
        private static readonly string[] ForbiddenSql2012Tokens =
        {
            "CREATE OR ALTER", "DROP TABLE IF EXISTS", "DROP INDEX IF EXISTS", "TRIM(", "STRING_AGG",
            "OPENJSON", "JSON_VALUE", "CONCAT_WS", "MERGE ", "GO\n"
        };

        private readonly FakeDatabase _db = new FakeDatabase();

        private static DataTable Row(string tenant, string? owner, string? payloadJson, DateTime expiresUtc)
        {
            var table = new DataTable();
            table.Columns.Add("TenantId", typeof(string));
            table.Columns.Add("OwnerId", typeof(string));
            table.Columns.Add("PayloadJson", typeof(string));
            table.Columns.Add("CreatedUtc", typeof(DateTime));
            table.Columns.Add("ExpiresUtc", typeof(DateTime));
            table.Rows.Add(tenant, (object?)owner ?? DBNull.Value, (object?)payloadJson ?? DBNull.Value, DateTime.UtcNow, expiresUtc);
            return table;
        }

        [Fact]
        public void ContextHandleStatements_AreSqlServer2012Compatible()
        {
            var statements = new UccpSqlServerStatements(new SqlServerStoreOptions { Schema = "uccp" });
            var all = statements.ContextHandleSchemaStatements.Concat(new[]
            {
                statements.ContextHandleInsert,
                statements.ContextHandleSelect,
                statements.ContextHandleDelete,
                statements.ContextHandlePrune
            });

            foreach (var sql in all)
            {
                var upper = sql.ToUpperInvariant().Replace("\r\n", "\n");
                foreach (var token in ForbiddenSql2012Tokens)
                {
                    Assert.DoesNotContain(token, upper);
                }
            }
        }

        [Fact]
        public void ContextHandleDdl_IsGuarded_AndHasCompositeTenantIndex()
        {
            var statements = new UccpSqlServerStatements();
            var ddl = statements.ContextHandleSchemaStatements;

            Assert.Equal("[dbo].[UccpContextHandle]", statements.ContextHandleTable);
            Assert.Single(ddl, s => s.Contains("CREATE TABLE"));
            Assert.StartsWith("IF OBJECT_ID(N'[dbo].[UccpContextHandle]', N'U') IS NULL", ddl[0]);
            Assert.Contains("[HandleHash] CHAR(64) NOT NULL", ddl[0]);
            Assert.Contains("[TenantId] NVARCHAR(200) NOT NULL", ddl[0]);
            Assert.Contains(ddl, s => s.Contains("CREATE NONCLUSTERED INDEX [IX_UccpContextHandle_Tenant_ExpiresUtc]") && s.Contains("([TenantId], [ExpiresUtc])"));
            Assert.All(ddl.Where(s => s.Contains("CREATE NONCLUSTERED INDEX")), s => Assert.StartsWith("IF NOT EXISTS (SELECT 1 FROM sys.indexes", s));

            // v2.0 SchemaStatements contract is unchanged; the full list appends the v2.1 table.
            Assert.Equal(4, statements.SchemaStatements.Count(s => s.Contains("CREATE TABLE")));
            Assert.Equal(statements.SchemaStatements.Concat(ddl), statements.AllSchemaStatements);
        }

        [Fact]
        public void EveryReadAndDelete_FiltersByTenant()
        {
            var statements = new UccpSqlServerStatements();

            Assert.Contains("[TenantId] = @TenantId", statements.ContextHandleSelect);
            Assert.Contains("[ExpiresUtc] >= @NowUtc", statements.ContextHandleSelect);
            Assert.Contains("[TenantId] = @TenantId", statements.ContextHandleDelete);
            Assert.StartsWith("DELETE TOP (@BatchSize) FROM [dbo].[UccpContextHandle]", statements.ContextHandlePrune);
        }

        [Fact]
        public async Task SchemaInitializer_CreatesContextHandleTable()
        {
            var initializer = new UccpSqlServerSchemaInitializer(_db.CreateConnection);

            await initializer.InitializeAsync();

            Assert.Contains(_db.Commands, c => c.CommandText.Contains("[dbo].[UccpContextHandle]") && c.CommandText.Contains("CREATE TABLE"));
            Assert.Equal(initializer.GetStatements().Count, _db.Commands.Count);
        }

        [Fact]
        public async Task Save_PersistsHashNotRawHandle_AndNormalizesTenant()
        {
            var store = new SqlServerContextHandleStore(_db.CreateConnection);
            _db.Responder = c => 1;

            await store.SaveAsync(new ContextHandleEntry
            {
                Handle = "ctx_hnd:v2:k1:secret.payload",
                TenantId = null,
                OwnerId = "user_1",
                Data = new JObject { ["n"] = 1 },
                ExpiresUtc = DateTime.UtcNow.AddMinutes(5)
            });

            var command = Assert.Single(_db.Commands);
            Assert.Equal(store.Statements.ContextHandleInsert, command.CommandText);
            var hash = (string)command.Parameters["HandleHash"]!;
            Assert.Matches("^[0-9a-f]{64}$", hash);
            Assert.Equal(SqlServerContextHandleStore.HashHandle("ctx_hnd:v2:k1:secret.payload"), hash);
            Assert.DoesNotContain(command.Parameters.Values, v => v is string s && s.Contains("secret.payload"));
            Assert.Equal("default", command.Parameters["TenantId"]);
            Assert.Equal("user_1", command.Parameters["OwnerId"]);
            Assert.Equal("{\"n\":1}", command.Parameters["PayloadJson"]);
        }

        [Fact]
        public async Task TryGet_SendsTenantFilter_AndMapsRow()
        {
            var store = new SqlServerContextHandleStore(_db.CreateConnection);
            _db.Responder = c => Row("tenant_a", "user_1", "{\"v\":[1,2]}", DateTime.UtcNow.AddMinutes(5));

            var entry = await store.TryGetAsync("handle-1", "tenant_a");

            Assert.NotNull(entry);
            Assert.Equal("handle-1", entry!.Handle);
            Assert.Equal("user_1", entry.OwnerId);
            Assert.Equal(2, ((JToken)entry.Data!)["v"]!.Count());
            Assert.Equal(DateTimeKind.Utc, entry.ExpiresUtc.Kind);
            var command = Assert.Single(_db.Commands);
            Assert.Equal("tenant_a", command.Parameters["TenantId"]);
            Assert.Equal(SqlServerContextHandleStore.HashHandle("handle-1"), command.Parameters["HandleHash"]);
            Assert.True(command.Parameters.ContainsKey("NowUtc"));
        }

        [Fact]
        public async Task TryGet_ExpiredOrMissingRow_ReturnsNull()
        {
            var store = new SqlServerContextHandleStore(_db.CreateConnection);

            _db.Responder = c => Row("tenant_a", null, "{}", DateTime.UtcNow.AddMinutes(-1));
            Assert.Null(await store.TryGetAsync("handle-1", "tenant_a"));

            _db.Responder = c => new DataTable();
            Assert.Null(await store.TryGetAsync("handle-1", "tenant_a"));
            Assert.Null(await store.TryGetAsync("", "tenant_a"));
        }

        [Fact]
        public async Task Remove_IsTenantScoped()
        {
            var store = new SqlServerContextHandleStore(_db.CreateConnection);
            _db.Responder = c => 1;

            await store.RemoveAsync("handle-1", "tenant_b");

            var command = Assert.Single(_db.Commands);
            Assert.Equal(store.Statements.ContextHandleDelete, command.CommandText);
            Assert.Equal("tenant_b", command.Parameters["TenantId"]);
        }

        [Fact]
        public async Task Prune_DeletesInChunksUntilBatchIsNotFull()
        {
            var store = new SqlServerContextHandleStore(_db.CreateConnection);
            var results = new Queue<int>(new[] { 100, 100, 37 });
            _db.Responder = c => results.Dequeue();
            var cutoff = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

            var removed = await store.PruneOlderThanAsync(cutoff, 100);

            Assert.Equal(237, removed);
            Assert.Equal(3, _db.Commands.Count);
            Assert.All(_db.Commands, c =>
            {
                Assert.Equal(store.Statements.ContextHandlePrune, c.CommandText);
                Assert.Equal(100, c.Parameters["BatchSize"]);
                Assert.Equal(cutoff, c.Parameters["CutoffUtc"]);
            });
        }

        [Fact]
        public async Task Prune_RejectsNonPositiveBatchSize()
        {
            var store = new SqlServerContextHandleStore(_db.CreateConnection);

            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => store.PruneOlderThanAsync(DateTime.UtcNow, 0));
        }

        [Fact]
        public async Task ContextEngine_OverSqlStore_RoundTripsOwnedHandle()
        {
            var store = new SqlServerContextHandleStore(_db.CreateConnection);
            var engine = InMemoryContextEngine.Create(new ContextEngineOptions
            {
                KeyRing = new RotatingKeyRing(new ContextHandleKey("k1", "sql-store-signing-secret")),
                HandleStore = store
            });

            string? savedPayload = null;
            string? savedOwner = null;
            string? savedTenant = null;
            _db.Responder = c =>
            {
                if (c.CommandText == store.Statements.ContextHandleInsert)
                {
                    savedPayload = (string?)c.Parameters["PayloadJson"];
                    savedOwner = (string?)c.Parameters["OwnerId"];
                    savedTenant = (string?)c.Parameters["TenantId"];
                    return 1;
                }

                return c.Parameters["TenantId"] as string == savedTenant
                    ? Row(savedTenant!, savedOwner, savedPayload, DateTime.UtcNow.AddMinutes(5))
                    : new DataTable();
            };

            var handle = await engine.StoreOwnedContextAsync("tenant_a", "user_1", new[] { 1, 2, 3 }, TimeSpan.FromMinutes(5));
            var entry = await engine.ResolveEntryForOwnerAsync("tenant_a", "user_1", handle);
            var typed = await engine.ResolveContextAsync<int[]>("tenant_a", handle);

            Assert.Equal("[1,2,3]", savedPayload);
            Assert.NotNull(entry);
            Assert.Equal(new[] { 1, 2, 3 }, typed);
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => engine.ResolveEntryForOwnerAsync("tenant_a", "user_2", handle));
        }
    }
}
