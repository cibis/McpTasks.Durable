using System.Data.Common;

namespace McpTasks.Durable.Storage.Contracts;

/// <summary>What a database provider package implements.</summary>
/// <remarks>STO-031, STO-032, STO-033, STO-036, STO-037, STO-043, STO-044</remarks>
internal interface ITaskStorageProvider
{
    /// <summary>The provider name used as a telemetry attribute.</summary>
    /// <remarks>STO-033</remarks>
    public string Name { get; }

    /// <summary>The thirteen guarantee statements.</summary>
    /// <remarks>STO-030</remarks>
    public ITaskDialect Dialect { get; }

    /// <summary>The schema version this package expects: the number of its last embedded script.</summary>
    /// <remarks>STO-006, STO-033</remarks>
    public int ExpectedSchemaVersion { get; }

    /// <summary>
    /// Opens a connection configured for <paramref name="plane"/>, including its statement timeout
    /// (<see cref="StatementTimeouts"/>). The caller disposes it. Data connections come from the
    /// main pool; a heartbeat connection is not pooled; control connections never take from the main
    /// pool.
    /// <para>
    /// A control connection carries its limits: a command created on it is limited without the caller
    /// setting a timeout, by the statement timeout while the server answers, and the open and every
    /// round trip by a client-side limit derived from it when it does not. The provider states that
    /// limit; with default settings it is below <c>SelfFenceAfter</c>.
    /// </para>
    /// </summary>
    /// <remarks>STO-032, STO-043, STO-046</remarks>
    public ValueTask<DbConnection> OpenConnectionAsync(
        ConnectionPlane plane,
        CancellationToken cancellationToken);

    /// <summary>
    /// <see cref="OpenConnectionAsync"/> for <see cref="ConnectionPlane.Heartbeat"/>, synchronously:
    /// a provider implements it with its driver's synchronous calls, so that the whole open runs on
    /// the calling thread and needs no thread pool thread. The caller disposes the connection.
    /// </summary>
    /// <remarks>STO-043, CTL-003</remarks>
    public DbConnection OpenHeartbeatConnection();

    /// <summary>
    /// Dialect operation 5 (<see cref="ITaskDialect.HeartbeatAsync"/>), synchronously: the same one
    /// statement with the same result, run with the driver's synchronous calls on the calling thread,
    /// with the heartbeat connection's limits (<see cref="OpenConnectionAsync"/>). Not a fourteenth
    /// operation.
    /// </summary>
    /// <param name="connection">A heartbeat connection.</param>
    /// <param name="transaction">
    /// The transaction open on <paramref name="connection"/>, which the statement joins and does not
    /// end; null when there is none.
    /// </param>
    /// <param name="instanceId">The instance whose lease is extended.</param>
    /// <param name="lease">The length of the lease, from now on the database clock.</param>
    /// <param name="claims15m">The claim count to report.</param>
    /// <returns>The rows updated (0 or 1).</returns>
    /// <remarks>STO-016, STO-030, STO-043, CTL-003</remarks>
    public int Heartbeat(
        DbConnection connection,
        DbTransaction? transaction,
        Guid instanceId,
        TimeSpan lease,
        int claims15m);

    /// <summary>
    /// The SQL expression for the database's current time, comparable with the schema's UTC time
    /// columns whatever the server's or session's time zone. Shared statements use it; it is a fixed
    /// literal of the provider, never built from input.
    /// </summary>
    /// <remarks>
    /// STO-016, STO-044. The default, <c>CURRENT_TIMESTAMP</c>, is right only where that value
    /// carries its time zone or is UTC; a provider where it is the server's local time overrides it.
    /// </remarks>
    public string UtcNowSql => "CURRENT_TIMESTAMP";

    /// <summary>
    /// The SQL expression for the time that is the given number of seconds before
    /// <paramref name="timeSql"/>, comparable with the schema's UTC time columns. Both arguments are
    /// fixed text of the shared statement (a column, <see cref="UtcNowSql"/> or a parameter name),
    /// never built from input.
    /// </summary>
    /// <param name="timeSql">A SQL expression for a UTC time.</param>
    /// <param name="secondsParameter">The name of an integer parameter, such as <c>@age</c>.</param>
    /// <remarks>
    /// STO-061. The default is PostgreSQL's form; a provider whose database has no interval
    /// arithmetic of that form (SQL Server: <c>DATEADD</c>) overrides it.
    /// </remarks>
    public string SubtractSecondsSql(string timeSql, string secondsParameter) =>
        $"({timeSql} - {secondsParameter} * INTERVAL '1 second')";

    /// <summary>
    /// Runs the provider's startup checks. Returns only the failed ones. The schema version is not
    /// one of them: a missing, older or newer schema is never reported here and does not make the
    /// checks throw, and objects added by a later version are not findings.
    /// </summary>
    /// <remarks>STO-033, STO-037</remarks>
    public Task<IReadOnlyList<StartupCheckFinding>> RunStartupChecksAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Queries the schema version in the database, which may be newer than
    /// <see cref="ExpectedSchemaVersion"/>; null only when the database has no schema version. Works
    /// under the application's login. Throws on any other failure.
    /// </summary>
    /// <remarks>STO-007, STO-033, STO-037</remarks>
    public Task<int?> GetSchemaVersionAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Brings the database to <see cref="ExpectedSchemaVersion"/>: runs the embedded scripts in
    /// version order in one transaction. Settings the database refuses inside a transaction are
    /// applied outside it, idempotently. Running again succeeds; on a newer schema nothing changes.
    /// Connects with the configured connection string, whose login must be allowed to create the
    /// schema (not the application role), on its own connection, outside the planes and their
    /// statement timeouts. Throws when the schema cannot be applied.
    /// </summary>
    /// <remarks>STO-036</remarks>
    public Task ApplySchemaAsync(CancellationToken cancellationToken);

    /// <summary>Reads the cleanup debt and the oldest transaction age.</summary>
    /// <remarks>STO-033</remarks>
    public Task<StorageDiagnostics> GetDiagnosticsAsync(CancellationToken cancellationToken);
}
