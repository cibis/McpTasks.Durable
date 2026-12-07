namespace McpTasks.Durable.SqlServer.Tests.Database;

/// <summary>
/// In external database mode (<c>MCPTASKS_SQLSERVER_CONNECTION</c>) every test class resets the one
/// database, so a class waits, from its start to its end, for the one before it, whatever the xUnit
/// parallelism. In container mode it does nothing.
/// </summary>
public sealed class ExternalClassGate : IAsyncLifetime
{
    private static readonly SemaphoreSlim OneClass = new(1, 1);

    private bool _held;

    public async ValueTask InitializeAsync()
    {
        if (SqlServerServer.ExternalConnectionString is not null)
        {
            await OneClass.WaitAsync(TestContext.Current.CancellationToken);
            _held = true;
        }
    }

    public ValueTask DisposeAsync()
    {
        if (_held)
        {
            _held = false;
            OneClass.Release();
        }

        return ValueTask.CompletedTask;
    }
}
