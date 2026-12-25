using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Threading;
using System.Threading.Tasks;

namespace UCCP.Storage.SqlServer
{
    /// <summary>
    /// Creates the UCCP tables and indexes when they do not exist. Every statement is idempotent and SQL Server 2012
    /// compatible, so the initializer can run on every application start.
    /// </summary>
    public class UccpSqlServerSchemaInitializer : SqlServerStoreBase
    {
        public UccpSqlServerSchemaInitializer(string connectionString, SqlServerStoreOptions options = null)
            : base(connectionString, options)
        {
        }

        public UccpSqlServerSchemaInitializer(Func<DbConnection> connectionFactory, SqlServerStoreOptions options = null)
            : base(connectionFactory, options)
        {
        }

        /// <summary>
        /// The DDL statements executed by <see cref="InitializeAsync"/>, one batch each: the v2.0 tables followed by the
        /// v2.1 context handle table.
        /// </summary>
        public IReadOnlyList<string> GetStatements()
        {
            return Statements.AllSchemaStatements;
        }

        public async Task InitializeAsync(CancellationToken cancellationToken = default(CancellationToken))
        {
            foreach (var statement in Statements.AllSchemaStatements)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await ExecuteAsync(statement, null, cancellationToken).ConfigureAwait(false);
            }
        }
    }
}
