using McpTasks.Durable.Storage.Contracts;

namespace McpTasks.Durable.Hosting.Contracts;

/// <summary>
/// The timers and limits of durable tasks. Binds from the configuration section <c>Tasks</c>
/// (for example the environment variable <c>Tasks__LeaseSeconds</c>); values set in the
/// <c>WithDurableTasks</c> delegate override configuration. For <see cref="AllowedOrigins"/> the
/// delegate adds to the configured entries, or clears them.
/// </summary>
/// <remarks>HST-010</remarks>
public sealed class DurableTasksOptions
{
    /// <summary>The time between heartbeats, in seconds.</summary>
    /// <remarks>HST-010, HST-011</remarks>
    public int HeartbeatIntervalSeconds { get; set; } = 5;

    /// <summary>The instance lease, in seconds, on the database clock. At least six heartbeats.</summary>
    /// <remarks>HST-010, HST-011</remarks>
    public int LeaseSeconds { get; set; } = 90;

    /// <summary>
    /// How long after the start of its last successful heartbeat an instance fences itself, in
    /// seconds. At most the lease minus three heartbeats.
    /// </summary>
    /// <remarks>HST-010, HST-011</remarks>
    public int SelfFenceAfterSeconds { get; set; } = 75;

    /// <summary>The time between the leader's reaper runs.</summary>
    /// <remarks>HST-010</remarks>
    public TimeSpan ReaperInterval { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>The reaper acts only if the leader's own heartbeat succeeded within this time.</summary>
    /// <remarks>HST-010</remarks>
    public TimeSpan ReaperHeartbeatWindow { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>How long the reaper waits after the leader's own connection recovers.</summary>
    /// <remarks>HST-010</remarks>
    public TimeSpan ReaperReconnectGrace { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>The time between instance loop ticks.</summary>
    /// <remarks>HST-010</remarks>
    public TimeSpan InstanceLoopInterval { get; set; } = TimeSpan.FromMilliseconds(500);

    /// <summary>The time between claims while the last claim found no work.</summary>
    /// <remarks>HST-010</remarks>
    public TimeSpan IdleClaimInterval { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>
    /// The most tasks one claim takes. One claim never takes more than 16, so a value above 16 has
    /// no effect.
    /// </summary>
    /// <remarks>HST-010, CTL-024</remarks>
    public int ClaimBatchSize { get; set; } = 16;

    /// <summary>The most tasks one instance runs at once.</summary>
    /// <remarks>HST-010</remarks>
    public int MaxConcurrentTasks { get; set; } = 50;

    /// <summary>The most tasks one instance holds while they wait for input.</summary>
    /// <remarks>HST-010</remarks>
    public int MaxWaitingTasks { get; set; } = 200;

    /// <summary>The time between refreshes of the admission statistics.</summary>
    /// <remarks>HST-010</remarks>
    public TimeSpan AdmissionStatisticsInterval { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// The longest estimated queue wait at which a call is still accepted. When not set, the smaller
    /// of half of <see cref="TaskTtl"/> and 30 minutes.
    /// </summary>
    /// <remarks>HST-013</remarks>
    public TimeSpan? AdmissionMaxWait { get; set; }

    /// <summary>The estimated wait is not checked while the window has fewer claims than this.</summary>
    /// <remarks>HST-010</remarks>
    public int AdmissionMinClaims { get; set; } = 10;

    /// <summary>The most queued tasks one owner may have, across all instances.</summary>
    /// <remarks>HST-010</remarks>
    public int MaxQueuedPerOwner { get; set; } = 100;

    /// <summary>The most queued tasks across all instances and owners.</summary>
    /// <remarks>HST-010</remarks>
    public int MaxQueuedTasks { get; set; } = 10_000;

    /// <summary>The shortest poll interval returned for a queued task.</summary>
    /// <remarks>HST-010</remarks>
    public TimeSpan QueuedPollIntervalMin { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>The longest poll interval returned for a queued task.</summary>
    /// <remarks>HST-010</remarks>
    public TimeSpan QueuedPollIntervalMax { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>The poll interval for a task that has just started running.</summary>
    /// <remarks>HST-010</remarks>
    public TimeSpan ShortRunPollInterval { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>The poll interval for a task that has been running for a while.</summary>
    /// <remarks>HST-010</remarks>
    public TimeSpan MediumRunPollInterval { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>The poll interval for a long-running task.</summary>
    /// <remarks>HST-010</remarks>
    public TimeSpan LongRunPollInterval { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>The poll interval for a task that waits for input.</summary>
    /// <remarks>HST-010</remarks>
    public TimeSpan WaitingPollInterval { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>The sustained <c>tasks/get</c> calls per second allowed per owner on one instance.</summary>
    /// <remarks>HST-010</remarks>
    public int GetRateLimitPerSecond { get; set; } = 5;

    /// <summary>The <c>tasks/get</c> burst allowed per owner on one instance.</summary>
    /// <remarks>HST-010</remarks>
    public int GetRateLimitBurst { get; set; } = 20;

    /// <summary>
    /// The sustained <c>tasks/update</c> and <c>tasks/cancel</c> calls per second allowed per owner on one
    /// instance, both together in one bucket, apart from the <c>tasks/get</c> bucket. At least 1.
    /// </summary>
    /// <remarks>HST-010, HST-051</remarks>
    public int WriteRateLimitPerSecond { get; set; } = 5;

    /// <summary>
    /// The <c>tasks/update</c> and <c>tasks/cancel</c> burst allowed per owner on one instance. At least 1.
    /// </summary>
    /// <remarks>HST-010, HST-051</remarks>
    public int WriteRateLimitBurst { get; set; } = 20;

    /// <summary>The shortest time between status-message writes of one task without a state change.</summary>
    /// <remarks>HST-010</remarks>
    public TimeSpan StatusMessageInterval { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>A task waiting for input longer than this fails.</summary>
    /// <remarks>HST-010</remarks>
    public TimeSpan MaxInputWait { get; set; } = TimeSpan.FromMinutes(60);

    /// <summary>The statement timeout on the control connections.</summary>
    /// <remarks>HST-010</remarks>
    public TimeSpan ControlStatementTimeout { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>The statement timeout on the data connections.</summary>
    /// <remarks>HST-010</remarks>
    public TimeSpan DataStatementTimeout { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>The size of the main connection pool of one instance.</summary>
    /// <remarks>HST-010</remarks>
    public int MainPoolMax { get; set; } = 20;

    /// <summary>New calls are refused while the wait for a main pool connection exceeds this.</summary>
    /// <remarks>HST-010</remarks>
    public TimeSpan PoolWaitShedThreshold { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>The first delay before a failed final move is retried.</summary>
    /// <remarks>HST-010</remarks>
    public TimeSpan FinalMoveRetryInitialDelay { get; set; } = TimeSpan.FromMilliseconds(500);

    /// <summary>The longest delay between retries of a failed final move.</summary>
    /// <remarks>HST-010</remarks>
    public TimeSpan FinalMoveRetryMaxDelay { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// The time the platform gives the instance to stop, from the drain start until it is killed,
    /// in seconds. Set it to the grace or stop timeout of the platform, such as a container
    /// platform like Azure Container Apps; the library does not read it from the platform. Every
    /// stop of the host takes the whole drain window, also when no task is running.
    /// </summary>
    /// <remarks>HST-016, CTL-042</remarks>
    public int TerminationGracePeriodSeconds { get; set; } = 30;

    /// <summary>
    /// How long before the end of the termination grace period the drain deadline falls, leaving
    /// time to cancel, move and exit. The drain window is
    /// <see cref="TerminationGracePeriodSeconds"/> minus this margin, never below zero.
    /// </summary>
    /// <remarks>HST-010, HST-016</remarks>
    public TimeSpan DrainSafetyMargin { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>
    /// How long the <c>prestop</c> command waits after the server has acknowledged the drain, in
    /// seconds, so that the platform stops sending requests before it stops the server. Not negative.
    /// </summary>
    /// <remarks>HST-033</remarks>
    public int PreStopDelaySeconds { get; set; } = 15;

    /// <summary>
    /// The local endpoint on which the server listens for <c>prestop</c>: a named pipe name on
    /// Windows, a Unix domain socket path elsewhere. When not set, both processes derive it from the
    /// application name: pipe <c>mcptasks-&lt;application name&gt;</c>, socket
    /// <c>mcptasks-&lt;application name&gt;.sock</c> in the temporary directory. Set it when two
    /// servers of one application run on one machine.
    /// </summary>
    /// <remarks>HST-037</remarks>
    public string? PreStopEndpoint { get; set; }

    /// <summary>The time between the leader's cleaner runs.</summary>
    /// <remarks>HST-010</remarks>
    public TimeSpan CleanerInterval { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>The most finished tasks one cleaner statement deletes.</summary>
    /// <remarks>HST-010</remarks>
    public int CleanerBatchSize { get; set; } = 1_000;

    /// <summary>The longest one cleaner run keeps deleting batches.</summary>
    /// <remarks>HST-010</remarks>
    public TimeSpan CleanerTimeBudget { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// The largest result of a tool call a task may store, in bytes; at most 1 MiB applies, whatever the value. A
    /// larger tool result is not stored: the task completes with a tool error result that names the limit. A larger
    /// JSON-RPC error is dropped and the task fails.
    /// </summary>
    /// <remarks>HST-010, EXE-032</remarks>
    public int MaxResultBytes { get; set; } = 1024 * 1024;

    /// <summary>
    /// The largest stored request of a task-augmented <c>tools/call</c> (the <c>params</c>, with the tool
    /// arguments), in bytes of UTF-8 JSON before protection. A larger request is refused and no task is
    /// created. From 1 KiB to 16 MiB. The largest HTTP request body the server buffers is this plus 64 KiB.
    /// </summary>
    /// <remarks>HST-010, HST-052</remarks>
    public int MaxArgumentsBytes { get; set; } = 1024 * 1024;

    /// <summary>
    /// The largest stored answer to an input request of a task (<c>tasks/update</c>), in bytes of UTF-8
    /// JSON. A larger answer is refused and the task is unchanged. From 1 KiB to 16 MiB.
    /// </summary>
    /// <remarks>HST-010, HST-052</remarks>
    public int MaxAnswerBytes { get; set; } = 256 * 1024;

    /// <summary>The time to live of a task.</summary>
    /// <remarks>HST-010</remarks>
    public TimeSpan TaskTtl { get; set; } = TimeSpan.FromHours(24);

    /// <summary>
    /// How long a finished task is kept. When not set, <see cref="TaskTtl"/>. Never below
    /// <see cref="TaskTtl"/> and at most 30 days.
    /// </summary>
    /// <remarks>HST-012</remarks>
    public TimeSpan? FinishedRetention { get; set; }

    /// <summary>
    /// Labels of this instance, such as pod, host or region. Binds from <c>Tasks:InstanceLabels</c>.
    /// </summary>
    /// <remarks>HST-032</remarks>
    public IDictionary<string, string> InstanceLabels { get; } =
        new Dictionary<string, string>(StringComparer.Ordinal);

    /// <summary>
    /// The origins allowed on the MCP endpoint (HTTP). Empty by default: a request with an
    /// <c>Origin</c> header gets 403, and a request without one passes. Each entry is the header as
    /// a browser sends it: <c>scheme://host</c>, with <c>:port</c> unless it is the scheme's default,
    /// in ASCII (an international host name as punycode), with no path, trailing slash or wildcard.
    /// Another form stops startup. The header is compared with an entry as a whole, ignoring case.
    /// Binds from <c>Tasks:AllowedOrigins</c> (<c>Tasks__AllowedOrigins__0</c>, <c>__1</c>, …); the
    /// <c>WithDurableTasks</c> delegate runs afterwards, so it adds to the configured entries or
    /// clears them. Allowing an origin does not configure CORS.
    /// </summary>
    /// <remarks>HST-039, PRO-060</remarks>
    public IList<string> AllowedOrigins { get; } = [];

    /// <summary>
    /// Creates the storage provider; null until one is selected. Set only by a provider package's
    /// <c>Use…</c> extension, which captures its connection string; the last call wins. The factory
    /// receives the application's root services, from which the provider may read
    /// <c>IOptions&lt;DurableTasksOptions&gt;</c>. The library calls it at most once per container.
    /// Not bound from configuration.
    /// </summary>
    /// <remarks>HST-004</remarks>
    internal Func<IServiceProvider, ITaskStorageProvider>? StorageProviderFactory { get; set; }

    /// <summary>True once <see cref="UseDataProtection"/> was called. Not bound from configuration.</summary>
    internal bool DataProtectionRequested { get; set; }

    /// <summary>The claim of <see cref="OwnerBy"/>; null when another owner choice was made last.</summary>
    internal string? OwnerClaimType { get; set; }

    /// <summary>The name of <see cref="OwnerShared"/>; null when another owner choice was made last.</summary>
    internal string? SharedOwnerName { get; set; }

    /// <summary>
    /// Protects stored requests with ASP.NET Core Data Protection, built from the host's
    /// <c>IDataProtectionProvider</c>. The host calls <c>AddDataProtection()</c> and, outside Development,
    /// configures a key ring all instances share. Without this call, and without a registered
    /// <see cref="IMcpTaskRequestProtector"/>, requests are stored as plain JSON. A registered
    /// <see cref="IMcpTaskRequestProtector"/> wins over this call.
    /// </summary>
    /// <returns>These options.</returns>
    /// <remarks>HST-041, HST-014, HST-040</remarks>
    public DurableTasksOptions UseDataProtection()
    {
        DataProtectionRequested = true;
        return this;
    }

    /// <summary>
    /// Owns each task by the token's issuer and the value of <paramref name="claimType"/>, for example a
    /// tenant or organisation claim, so that everyone of that tenant shares their tasks. A request without
    /// an authenticated user, an issuer or a value for the claim is refused. The last call of
    /// <see cref="OwnerBy"/> and <see cref="OwnerShared"/> wins; a registered
    /// <see cref="IMcpTaskOwnerResolver"/> wins over both.
    /// </summary>
    /// <param name="claimType">The claim type, not empty.</param>
    /// <returns>These options.</returns>
    /// <exception cref="ArgumentException"><paramref name="claimType"/> is null or empty.</exception>
    /// <remarks>HST-042</remarks>
    public DurableTasksOptions OwnerBy(string claimType)
    {
        ArgumentException.ThrowIfNullOrEmpty(claimType);
        OwnerClaimType = claimType;
        SharedOwnerName = null;
        return this;
    }

    /// <summary>
    /// Gives every request the one owner (<c>mcptasks:shared</c>, <paramref name="name"/>), authenticated
    /// or not: every caller who reaches the server can see and cancel every task, and the server logs a
    /// warning at start. The last call of <see cref="OwnerBy"/> and <see cref="OwnerShared"/> wins; a
    /// registered <see cref="IMcpTaskOwnerResolver"/> wins over both.
    /// </summary>
    /// <param name="name">The owner's name, not empty.</param>
    /// <returns>These options.</returns>
    /// <exception cref="ArgumentException"><paramref name="name"/> is null or empty.</exception>
    /// <remarks>HST-042, HST-044</remarks>
    public DurableTasksOptions OwnerShared(string name)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        SharedOwnerName = name;
        OwnerClaimType = null;
        return this;
    }
}
