using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Dapper;
using Microsoft.Data.SqlClient;

namespace UCCP.Storage.SqlServer
{
    /// <summary>
    /// Shared connection handling for the SQL Server stores. Connections come from a factory so the stores can be
    /// exercised offline with any <see cref="DbConnection"/> implementation.
    /// </summary>
    public abstract class SqlServerStoreBase
    {
        private readonly Func<DbConnection> _connectionFactory;

        protected SqlServerStoreBase(string connectionString, SqlServerStoreOptions options)
            : this(CreateFactory(connectionString), options)
        {
        }

        protected SqlServerStoreBase(Func<DbConnection> connectionFactory, SqlServerStoreOptions options)
        {
            _connectionFactory = connectionFactory ?? throw new ArgumentNullException(nameof(connectionFactory));
            Options = (options ?? new SqlServerStoreOptions()).Snapshot();
            Statements = new UccpSqlServerStatements(Options);
        }

        public SqlServerStoreOptions Options { get; }

        public UccpSqlServerStatements Statements { get; }

        protected async Task<int> ExecuteAsync(string sql, object parameters, CancellationToken cancellationToken)
        {
            using (var connection = OpenConnection())
            {
                return await connection.ExecuteAsync(Command(sql, parameters, cancellationToken)).ConfigureAwait(false);
            }
        }

        protected async Task<T> ExecuteScalarAsync<T>(string sql, object parameters, CancellationToken cancellationToken)
        {
            using (var connection = OpenConnection())
            {
                return await connection.ExecuteScalarAsync<T>(Command(sql, parameters, cancellationToken)).ConfigureAwait(false);
            }
        }

        protected async Task<T> QuerySingleOrDefaultAsync<T>(string sql, object parameters, CancellationToken cancellationToken)
        {
            using (var connection = OpenConnection())
            {
                return await connection.QueryFirstOrDefaultAsync<T>(Command(sql, parameters, cancellationToken)).ConfigureAwait(false);
            }
        }

        protected async Task<List<T>> QueryListAsync<T>(string sql, object parameters, CancellationToken cancellationToken)
        {
            using (var connection = OpenConnection())
            {
                var rows = await connection.QueryAsync<T>(Command(sql, parameters, cancellationToken)).ConfigureAwait(false);
                return rows.ToList();
            }
        }

        protected static DateTime AsUtc(DateTime value)
        {
            return value.Kind == DateTimeKind.Utc ? value : DateTime.SpecifyKind(value, DateTimeKind.Utc);
        }

        protected static DateTime? AsUtc(DateTime? value)
        {
            return value.HasValue ? AsUtc(value.Value) : (DateTime?)null;
        }

        /// <summary>True for primary key or unique index violations (SQL Server errors 2627 and 2601).</summary>
        protected static bool IsDuplicateKey(Exception exception)
        {
            var sqlException = exception as SqlException;
            return sqlException != null && (sqlException.Number == 2627 || sqlException.Number == 2601);
        }

        private DbConnection OpenConnection()
        {
            var connection = _connectionFactory();
            if (connection == null) throw new InvalidOperationException("The connection factory returned null.");
            return connection;
        }

        private CommandDefinition Command(string sql, object parameters, CancellationToken cancellationToken)
        {
            return new CommandDefinition(sql, parameters, commandTimeout: Options.CommandTimeoutSeconds, cancellationToken: cancellationToken);
        }

        private static Func<DbConnection> CreateFactory(string connectionString)
        {
            if (string.IsNullOrWhiteSpace(connectionString)) throw new ArgumentNullException(nameof(connectionString));
            return () => new SqlConnection(connectionString);
        }
    }
}
