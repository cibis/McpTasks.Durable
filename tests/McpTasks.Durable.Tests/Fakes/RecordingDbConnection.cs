using System.Collections;
using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;

namespace McpTasks.Durable.Tests.Fakes;

/// <summary>What a driver sends to the server.</summary>
internal enum RoundTripKind
{
    Begin,
    Execute,
    Commit,
}

/// <summary>
/// A driver that goes nowhere and records what a statement does with it: every round trip (begin,
/// execute, commit), the rollback, every cancellation token it is handed and every
/// <see cref="DbCommand.Cancel"/>. A round trip lasts until the task of <see cref="Hold"/> ends and
/// ignores every token, as a round trip that nothing interrupts.
/// </summary>
internal sealed class RecordingDbConnection : DbConnection
{
    private static readonly TimeSpan _limit = TimeSpan.FromSeconds(60);

    private readonly Lock _gate = new();
    private readonly List<RoundTripKind> _roundTrips = [];
    private readonly List<CancellationToken> _tokens = [];
    private int _cancels;

    /// <summary>
    /// Gets the zero-based number of the round trip and its kind. A returned task is awaited before the
    /// round trip ends; its failure is the driver's failure.
    /// </summary>
    public Func<int, RoundTripKind, Task?> Hold { get; set; } = static (_, _) => null;

    public IReadOnlyList<RoundTripKind> RoundTrips
    {
        get
        {
            lock (_gate)
            {
                return [.. _roundTrips];
            }
        }
    }

    /// <summary>Every token given to an asynchronous driver call.</summary>
    public IReadOnlyList<CancellationToken> Tokens
    {
        get
        {
            lock (_gate)
            {
                return [.. _tokens];
            }
        }
    }

    public int CommandCancels => Volatile.Read(ref _cancels);

    public bool TransactionRolledBack { get; private set; }

    public bool TransactionDisposed { get; private set; }

    [AllowNull]
    public override string ConnectionString { get; set; } = string.Empty;

    public override string Database => "recording";

    public override string DataSource => "recording";

    public override string ServerVersion => "0";

    public override ConnectionState State => ConnectionState.Open;

    public override void ChangeDatabase(string databaseName) => throw new NotSupportedException();

    public override void Close()
    {
    }

    public override void Open()
    {
    }

    protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel)
    {
        Block(RoundTrip(RoundTripKind.Begin));
        return new Transaction(this, isolationLevel);
    }

    protected override async ValueTask<DbTransaction> BeginDbTransactionAsync(
        IsolationLevel isolationLevel,
        CancellationToken cancellationToken)
    {
        Handed(cancellationToken);
        await RoundTrip(RoundTripKind.Begin);
        return new Transaction(this, isolationLevel);
    }

    protected override DbCommand CreateDbCommand() => new Command(this);

    private void CountCancel() => Interlocked.Increment(ref _cancels);

    private void Handed(CancellationToken token)
    {
        lock (_gate)
        {
            _tokens.Add(token);
        }
    }

    private Task RoundTrip(RoundTripKind kind)
    {
        int number;
        lock (_gate)
        {
            number = _roundTrips.Count;
            _roundTrips.Add(kind);
        }

        return Hold(number, kind) ?? Task.CompletedTask;
    }

    private static void Block(Task roundTrip)
    {
        if (!roundTrip.Wait(_limit))
        {
            throw new TimeoutException("The test never ended this round trip.");
        }
    }

    private sealed class Transaction(RecordingDbConnection connection, IsolationLevel level) : DbTransaction
    {
        public override IsolationLevel IsolationLevel => level;

        protected override DbConnection DbConnection => connection;

        public override void Commit() => Block(connection.RoundTrip(RoundTripKind.Commit));

        public override Task CommitAsync(CancellationToken cancellationToken = default)
        {
            connection.Handed(cancellationToken);
            return connection.RoundTrip(RoundTripKind.Commit);
        }

        public override void Rollback() => connection.TransactionRolledBack = true;

        public override Task RollbackAsync(CancellationToken cancellationToken = default)
        {
            connection.Handed(cancellationToken);
            connection.TransactionRolledBack = true;
            return Task.CompletedTask;
        }

        protected override void Dispose(bool disposing)
        {
            connection.TransactionDisposed = true;
            base.Dispose(disposing);
        }
    }

    /// <summary>Every execution affects one row and returns one row whose every column is 1.</summary>
    private sealed class Command(RecordingDbConnection connection) : DbCommand
    {
        private readonly Parameters _parameters = new();

        [AllowNull]
        public override string CommandText { get; set; } = string.Empty;

        public override int CommandTimeout { get; set; }

        public override CommandType CommandType { get; set; } = CommandType.Text;

        public override bool DesignTimeVisible { get; set; }

        public override UpdateRowSource UpdatedRowSource { get; set; }

        protected override DbConnection? DbConnection { get; set; } = connection;

        protected override DbParameterCollection DbParameterCollection => _parameters;

        protected override DbTransaction? DbTransaction { get; set; }

        public override void Cancel() => connection.CountCancel();

        public override void Prepare()
        {
        }

        public override int ExecuteNonQuery()
        {
            Block(connection.RoundTrip(RoundTripKind.Execute));
            return 1;
        }

        public override object ExecuteScalar()
        {
            Block(connection.RoundTrip(RoundTripKind.Execute));
            return 1L;
        }

        public override async Task<int> ExecuteNonQueryAsync(CancellationToken cancellationToken)
        {
            connection.Handed(cancellationToken);
            await connection.RoundTrip(RoundTripKind.Execute);
            return 1;
        }

        public override async Task<object?> ExecuteScalarAsync(CancellationToken cancellationToken)
        {
            connection.Handed(cancellationToken);
            await connection.RoundTrip(RoundTripKind.Execute);
            return 1L;
        }

        protected override DbParameter CreateDbParameter() => new Parameter();

        protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior)
        {
            Block(connection.RoundTrip(RoundTripKind.Execute));
            return OneRow();
        }

        protected override async Task<DbDataReader> ExecuteDbDataReaderAsync(
            CommandBehavior behavior,
            CancellationToken cancellationToken)
        {
            connection.Handed(cancellationToken);
            await connection.RoundTrip(RoundTripKind.Execute);
            return OneRow();
        }

        private static DataTableReader OneRow()
        {
            var table = new DataTable { Locale = System.Globalization.CultureInfo.InvariantCulture };
            table.Columns.Add("value", typeof(long));
            table.Rows.Add(1L);
            return table.CreateDataReader();
        }
    }

    private sealed class Parameter : DbParameter
    {
        public override DbType DbType { get; set; }

        public override ParameterDirection Direction { get; set; } = ParameterDirection.Input;

        public override bool IsNullable { get; set; }

        [AllowNull]
        public override string ParameterName { get; set; } = string.Empty;

        public override int Size { get; set; }

        [AllowNull]
        public override string SourceColumn { get; set; } = string.Empty;

        public override bool SourceColumnNullMapping { get; set; }

        public override object? Value { get; set; }

        public override void ResetDbType() => DbType = DbType.String;
    }

    private sealed class Parameters : DbParameterCollection
    {
        private readonly List<DbParameter> _items = [];

        public override int Count => _items.Count;

        public override object SyncRoot => _items;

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

        public override int IndexOf(string parameterName) =>
            _items.FindIndex(p => p.ParameterName == parameterName);

        public override void Insert(int index, object value) => _items.Insert(index, (DbParameter)value);

        public override void Remove(object value) => _items.Remove((DbParameter)value);

        public override void RemoveAt(int index) => _items.RemoveAt(index);

        public override void RemoveAt(string parameterName) => _items.RemoveAt(IndexOf(parameterName));

        protected override DbParameter GetParameter(int index) => _items[index];

        protected override DbParameter GetParameter(string parameterName) => _items[IndexOf(parameterName)];

        protected override void SetParameter(int index, DbParameter value) => _items[index] = value;

        protected override void SetParameter(string parameterName, DbParameter value) =>
            _items[IndexOf(parameterName)] = value;
    }
}
