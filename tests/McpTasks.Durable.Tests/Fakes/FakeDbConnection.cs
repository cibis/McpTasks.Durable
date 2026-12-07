using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using McpTasks.Durable.Storage.Contracts;

namespace McpTasks.Durable.Tests.Fakes;

/// <summary>A connection that goes nowhere; it only remembers its plane and whether it is open.</summary>
internal sealed class FakeDbConnection(ConnectionPlane plane) : DbConnection
{
    private ConnectionState _state = ConnectionState.Open;

    public ConnectionPlane Plane { get; } = plane;

    /// <summary>When set, releasing the connection fails with it.</summary>
    public Exception? DisposeFailure { get; set; }

    /// <summary>How often a release failed with <see cref="DisposeFailure"/>.</summary>
    public int FailedDisposals { get; private set; }

    [AllowNull]
    public override string ConnectionString { get; set; } = string.Empty;

    public override string Database => "fake";

    public override string DataSource => "fake";

    public override string ServerVersion => "0";

    public override ConnectionState State => _state;

    public override void ChangeDatabase(string databaseName) => throw new NotSupportedException();

    public override void Close() => _state = ConnectionState.Closed;

    public override void Open() => _state = ConnectionState.Open;

    protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) =>
        throw new NotSupportedException();

    protected override DbCommand CreateDbCommand() => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        _state = ConnectionState.Closed;
        base.Dispose(disposing);
        if (disposing && DisposeFailure is { } failure)
        {
            FailedDisposals++;
            throw failure;
        }
    }
}

/// <summary>The failure of a database call.</summary>
internal sealed class FakeDbException : DbException
{
    public FakeDbException()
        : base("The fake database is unavailable.")
    {
    }

    public FakeDbException(string message)
        : base(message)
    {
    }

    public FakeDbException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
