using System.Collections;
using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;

namespace UCCP.Tests
{
    /// <summary>A command observed by <see cref="FakeDatabase"/>.</summary>
    internal sealed class CapturedCommand
    {
        public CapturedCommand(string commandText, IReadOnlyDictionary<string, object?> parameters, int commandTimeout)
        {
            CommandText = commandText;
            Parameters = parameters;
            CommandTimeout = commandTimeout;
        }

        public string CommandText { get; }
        public IReadOnlyDictionary<string, object?> Parameters { get; }
        public int CommandTimeout { get; }
    }

    /// <summary>
    /// Offline stand-in for SQL Server. Records every command and lets a test decide each result:
    /// an <see cref="int"/> for non-query/scalar calls, a <see cref="DataTable"/> for reader calls, or any scalar value.
    /// </summary>
    internal sealed class FakeDatabase
    {
        public List<CapturedCommand> Commands { get; } = new List<CapturedCommand>();

        public Func<CapturedCommand, object?>? Responder { get; set; }

        public int OpenCount { get; set; }

        public DbConnection CreateConnection()
        {
            return new FakeDbConnection(this);
        }

        internal object? Execute(FakeDbCommand command)
        {
            var parameters = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            foreach (DbParameter parameter in command.Parameters)
            {
                var value = parameter.Value is DBNull ? null : parameter.Value;
                parameters[(parameter.ParameterName ?? string.Empty).TrimStart('@')] = value;
            }

            var captured = new CapturedCommand(command.CommandText, parameters, command.CommandTimeout);
            Commands.Add(captured);
            return Responder?.Invoke(captured);
        }
    }

    internal sealed class FakeDbConnection : DbConnection
    {
        private readonly FakeDatabase _database;
        private ConnectionState _state = ConnectionState.Closed;

        public FakeDbConnection(FakeDatabase database)
        {
            _database = database;
        }

        [AllowNull]
        public override string ConnectionString { get; set; } = "Server=fake;Database=fake";
        public override string Database => "fake";
        public override string DataSource => "fake";
        public override string ServerVersion => "11.00.2100";
        public override ConnectionState State => _state;

        public override void ChangeDatabase(string databaseName)
        {
        }

        public override void Close()
        {
            _state = ConnectionState.Closed;
        }

        public override void Open()
        {
            _state = ConnectionState.Open;
            _database.OpenCount++;
        }

        protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel)
        {
            throw new NotSupportedException();
        }

        protected override DbCommand CreateDbCommand()
        {
            return new FakeDbCommand(this, _database);
        }
    }

    internal sealed class FakeDbCommand : DbCommand
    {
        private readonly FakeDatabase _database;
        private readonly FakeDbParameterCollection _parameters = new FakeDbParameterCollection();
        private DbConnection? _connection;

        public FakeDbCommand(DbConnection connection, FakeDatabase database)
        {
            _connection = connection;
            _database = database;
        }

        [AllowNull]
        public override string CommandText { get; set; } = string.Empty;
        public override int CommandTimeout { get; set; }
        public override CommandType CommandType { get; set; } = CommandType.Text;
        public override bool DesignTimeVisible { get; set; }
        public override UpdateRowSource UpdatedRowSource { get; set; }

        protected override DbConnection? DbConnection
        {
            get => _connection;
            set => _connection = value;
        }

        protected override DbParameterCollection DbParameterCollection => _parameters;
        protected override DbTransaction? DbTransaction { get; set; }

        public override void Cancel()
        {
        }

        public override void Prepare()
        {
        }

        protected override DbParameter CreateDbParameter()
        {
            return new FakeDbParameter();
        }

        protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior)
        {
            var table = _database.Execute(this) as DataTable ?? new DataTable();
            return table.CreateDataReader();
        }

        public override int ExecuteNonQuery()
        {
            return _database.Execute(this) is int affected ? affected : 1;
        }

        public override object? ExecuteScalar()
        {
            return _database.Execute(this);
        }
    }

    internal sealed class FakeDbParameter : DbParameter
    {
        public override DbType DbType { get; set; } = DbType.String;
        public override ParameterDirection Direction { get; set; } = ParameterDirection.Input;
        public override bool IsNullable { get; set; }

        [AllowNull]
        public override string ParameterName { get; set; } = string.Empty;

        public override int Size { get; set; }

        [AllowNull]
        public override string SourceColumn { get; set; } = string.Empty;

        public override bool SourceColumnNullMapping { get; set; }
        public override object? Value { get; set; }

        public override void ResetDbType()
        {
            DbType = DbType.String;
        }
    }

    internal sealed class FakeDbParameterCollection : DbParameterCollection
    {
        private readonly List<DbParameter> _items = new List<DbParameter>();

        public override int Count => _items.Count;
        public override object SyncRoot => ((ICollection)_items).SyncRoot;

        public override int Add(object value)
        {
            _items.Add((DbParameter)value);
            return _items.Count - 1;
        }

        public override void AddRange(Array values)
        {
            foreach (var value in values)
            {
                Add(value!);
            }
        }

        public override void Clear() => _items.Clear();
        public override bool Contains(object value) => _items.Contains((DbParameter)value);
        public override bool Contains(string value) => IndexOf(value) >= 0;
        public override void CopyTo(Array array, int index) => ((ICollection)_items).CopyTo(array, index);
        public override IEnumerator GetEnumerator() => _items.GetEnumerator();
        public override int IndexOf(object value) => _items.IndexOf((DbParameter)value);

        public override int IndexOf(string parameterName)
        {
            var name = (parameterName ?? string.Empty).TrimStart('@');
            return _items.FindIndex(p => string.Equals((p.ParameterName ?? string.Empty).TrimStart('@'), name, StringComparison.OrdinalIgnoreCase));
        }

        public override void Insert(int index, object value) => _items.Insert(index, (DbParameter)value);
        public override void Remove(object value) => _items.Remove((DbParameter)value);
        public override void RemoveAt(int index) => _items.RemoveAt(index);
        public override void RemoveAt(string parameterName) => _items.RemoveAt(IndexOf(parameterName));
        protected override DbParameter GetParameter(int index) => _items[index];
        protected override DbParameter GetParameter(string parameterName) => _items[IndexOf(parameterName)];
        protected override void SetParameter(int index, DbParameter value) => _items[index] = value;
        protected override void SetParameter(string parameterName, DbParameter value) => _items[IndexOf(parameterName)] = value;
    }
}
