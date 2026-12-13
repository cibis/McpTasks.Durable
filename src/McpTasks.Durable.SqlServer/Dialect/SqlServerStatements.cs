using static McpTasks.Durable.SqlServer.Dialect.SqlServerCommands;

namespace McpTasks.Durable.SqlServer.Dialect;

/// <summary>The text of the thirteen statements.</summary>
/// <remarks>
/// STO-030, SQL-002, SQL-017. Times come from <c>SYSUTCDATETIME()</c> only (STO-016); a task's
/// stored times stay in order (SQL-017). Filtered-index
/// predicates are literals. Index hints keep a statement from locking rows it does not touch.
/// </remarks>
internal static class SqlServerStatements
{
    /// <summary>1. Enqueue.</summary>
    public static readonly string Enqueue =
        $"""
        DECLARE @now datetime2(6) = SYSUTCDATETIME();
        INSERT INTO mcptasks.active_tasks
            (task_id, owner_issuer, owner_subject, status, tool_name, tool_version, request,
             queued_at, created_at, expires_at)
        VALUES
            (@task_id, @owner_issuer, @owner_subject, N'queued', @tool_name, @tool_version, @request,
             @now, @now, {After("@now", "@ttl")});
        """;

    /// <summary>
    /// 2. Claim: one transaction. The <c>REPEATABLEREAD</c> read holds a shared lock on the
    /// instance's active row until commit, so the row cannot be marked dead while tasks are claimed.
    /// <c>READPAST</c> skips rows another transaction has locked. Returns whether the row was
    /// active, then the claimed tasks.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The queue index is read as <c>q</c> from row versions, without locks, and filtered by tool
    /// name there. Only the rows that pass are then sought and locked as <c>t</c>, which checks again
    /// that they are still queued. So no task of another tool is ever locked. The hints fix this
    /// order and keep the order of the queue.
    /// </para>
    /// <para>
    /// The names are one table parameter, so there is one plan for any number of them; the correlated
    /// <c>TOP (1)</c> makes it seek each name, whatever number the plan was compiled for. Both sides
    /// of the name comparison end in <c>.</c>, because <c>=</c> ignores trailing spaces (SQL-015).
    /// </para>
    /// <para>
    /// <c>claimed_at</c> is never before <c>queued_at</c> (SQL-017): the clock is read before the
    /// update, and can step back.
    /// </para>
    /// </remarks>
    public static readonly string Claim =
        $"""
        SET NOCOUNT ON;
        SET XACT_ABORT ON;
        BEGIN TRANSACTION;
        DECLARE @active bit = 0, @now datetime2(6);
        SELECT @active = 1
        FROM mcptasks.instances WITH (REPEATABLEREAD, ROWLOCK, FORCESEEK)
        WHERE instance_id = @instance_id AND state = N'active';
        SELECT @active;
        IF @active = 1
        BEGIN
            SET @now = SYSUTCDATETIME();
            WITH next AS (
                SELECT TOP (@max_tasks)
                       t.task_id, t.status, t.instance_id, t.claimed_at, t.status_message, t.tool_name,
                       t.tool_version, t.request, t.queued_at
                FROM mcptasks.active_tasks AS q WITH (READCOMMITTED, INDEX(ix_active_queue))
                CROSS APPLY (
                    SELECT TOP (1) 1 AS given FROM @tools AS n WHERE n.tool_key = q.tool_name + N'.') AS g
                INNER JOIN mcptasks.active_tasks AS t
                    WITH (UPDLOCK, READPAST, ROWLOCK, READCOMMITTEDLOCK, FORCESEEK) ON t.seq = q.seq
                WHERE q.status = N'queued' AND t.status = N'queued'
                ORDER BY q.queued_at)
            UPDATE next
            SET status = N'working', instance_id = @instance_id, claimed_at = {Latest("@now", "queued_at")},
                status_message = NULL
            OUTPUT inserted.task_id, inserted.request, inserted.tool_name, inserted.tool_version,
                   {ElapsedMicroseconds("inserted.queued_at", "inserted.claimed_at")}
            OPTION (FORCE ORDER, LOOP JOIN, MAXDOP 1);
        END;
        COMMIT TRANSACTION;
        """;

    /// <summary>3. Move, for a writer that does not own the task.</summary>
    public static readonly string Move = MoveStatement(ownerFilter: string.Empty);

    /// <summary>3. Move, owner variant.</summary>
    public static readonly string OwnerMove = MoveStatement(" AND t.instance_id = @owner_instance_id");

    /// <summary>4. Read: the active task, and only if there is none the finished one.</summary>
    /// <remarks>
    /// The comparison of the lengths keeps an owner that differs only by trailing spaces, which
    /// <c>=</c> ignores, from matching.
    /// </remarks>
    public static readonly string Read =
        $"""
        SET NOCOUNT ON;
        DECLARE @now datetime2(6) = SYSUTCDATETIME();
        SELECT task_id, owner_issuer, owner_subject, status, instance_id, tool_name, tool_version, request,
               status_message, queued_at, claimed_at, created_at, expires_at,
               {ElapsedMicroseconds("claimed_at", "@now")}
        FROM mcptasks.active_tasks
        WHERE task_id = @task_id AND {OwnerFilter};
        IF @@ROWCOUNT = 0
            SELECT task_id, owner_issuer, owner_subject, instance_id, tool_name, status, terminal_reason,
                   status_message, created_at, queued_ms, run_ms, ended_at, result, result_expires_at,
                   delete_after, {ElapsedMicroseconds("@now", "result_expires_at")}
            FROM mcptasks.finished_tasks
            WHERE task_id = @task_id AND {OwnerFilter} AND result_expires_at > @now;
        """;

    /// <summary>5. Heartbeat.</summary>
    public static readonly string Heartbeat =
        $"""
        UPDATE i
        SET lease_expires_at = {After("SYSUTCDATETIME()", "@lease")}, claims_15m = @claims_15m
        FROM mcptasks.instances AS i WITH (ROWLOCK, FORCESEEK)
        WHERE i.instance_id = @instance_id AND i.state = N'active';
        """;

    /// <summary>6. Delivery claim.</summary>
    public const string ClaimDelivery =
        """
        UPDATE r
        SET delivered_at = SYSUTCDATETIME()
        FROM mcptasks.input_requests AS r WITH (ROWLOCK, FORCESEEK)
        WHERE r.request_id = @request_id AND r.delivered_at IS NULL;
        """;

    /// <summary>
    /// 7. Answer write. The update lock on the task, taken first as the move takes it, is held to
    /// the commit: the write waits for a move in progress and then finds no task. Returns 0 when
    /// written, 1 when already answered, 2 when the task is not active.
    /// </summary>
    public static readonly string WriteAnswer =
        $"""
        SET NOCOUNT ON;
        SET XACT_ABORT ON;
        BEGIN TRANSACTION;
        DECLARE @outcome int = 2;
        IF EXISTS (
            SELECT 1
            FROM mcptasks.active_tasks WITH (UPDLOCK, ROWLOCK, FORCESEEK)
            WHERE task_id = @task_id AND {OwnerFilter})
        BEGIN
            UPDATE r
            SET answer = @answer, answered_at = SYSUTCDATETIME()
            FROM mcptasks.input_requests AS r WITH (ROWLOCK, FORCESEEK)
            WHERE r.request_id = @request_id AND r.task_id = @task_id AND r.answered_at IS NULL;
            IF @@ROWCOUNT = 1
                SET @outcome = 0;
            ELSE IF EXISTS (
                SELECT 1 FROM mcptasks.input_requests
                WHERE request_id = @request_id AND task_id = @task_id)
                SET @outcome = 1;
        END;
        COMMIT TRANSACTION;
        SELECT @outcome;
        """;

    /// <summary>8. Instance-loop poll.</summary>
    public const string PollInstance =
        """
        SELECT t.task_id, ir.request_id
        FROM mcptasks.active_tasks AS t
        LEFT JOIN mcptasks.input_requests AS ir
               ON ir.task_id = t.task_id AND ir.answered_at IS NOT NULL AND ir.delivered_at IS NULL
        WHERE t.instance_id = @instance_id;
        """;

    /// <summary>9. Admission statistics.</summary>
    public static readonly string AdmissionStatistics =
        $"""
        DECLARE @now datetime2(6) = SYSUTCDATETIME();
        SELECT q.depth, {ElapsedMicroseconds("q.oldest", "@now")}, c.claims, @now
        FROM (SELECT COUNT_BIG(*) AS depth, MIN(queued_at) AS oldest
              FROM mcptasks.active_tasks
              WHERE status = N'queued') AS q
        CROSS JOIN (SELECT COALESCE(SUM(CAST(claims_15m AS bigint)), 0) AS claims
                    FROM mcptasks.instances
                    WHERE state = N'active') AS c;
        """;

    /// <summary>10. Reaper: mark dead.</summary>
    public const string MarkDead =
        """
        UPDATE mcptasks.instances
        SET state = N'dead', dead_reason = N'expired'
        WHERE state = N'active' AND lease_expires_at < SYSUTCDATETIME();
        """;

    /// <summary>
    /// 11. Reaper sweep: one move per dead instance that has tasks, with its reason, and one for
    /// owners with no row, in one transaction and at most <c>@batch_size</c> tasks in all. Each
    /// move returns the tasks it moved as one result, so there are as many results as moves, none
    /// when there was nothing to do.
    /// </summary>
    /// <remarks>
    /// The results are sent before the commit. They count only once the whole response has been
    /// read without an error (STO-050).
    /// </remarks>
    public static readonly string Sweep =
        $"""
        SET NOCOUNT ON;
        SET XACT_ABORT ON;
        DECLARE @now datetime2(6), @left int = @batch_size, @owner uniqueidentifier,
                @reason nvarchar(16);
        DECLARE @owners TABLE (instance_id uniqueidentifier PRIMARY KEY, reason nvarchar(16) NOT NULL);

        INSERT INTO @owners (instance_id, reason)
        SELECT i.instance_id,
               CASE i.dead_reason WHEN N'fenced' THEN N'fenced' WHEN N'drained' THEN N'drained'
                    ELSE N'instance_dead' END
        FROM mcptasks.instances AS i
        WHERE i.state = N'dead'
          AND EXISTS (SELECT 1 FROM mcptasks.active_tasks AS t WHERE t.instance_id = i.instance_id);

        BEGIN TRANSACTION;
        WHILE @left > 0 AND EXISTS (SELECT 1 FROM @owners)
        BEGIN
            SELECT TOP (1) @owner = instance_id, @reason = reason FROM @owners ORDER BY instance_id;
            DELETE FROM @owners WHERE instance_id = @owner;
            SET @now = SYSUTCDATETIME();

            {ReaperMove("@left", "ix_active_instance", "@reason", ExpiresAt)}
            WHERE t.instance_id = @owner AND t.instance_id IS NOT NULL
            {SeekCascade};

            SET @left -= @@ROWCOUNT;
        END;

        -- Looked for without locks first, so that the usual case, no such owner, locks no task.
        IF @left > 0 AND EXISTS (
            SELECT 1 FROM mcptasks.active_tasks AS t
            WHERE t.instance_id IS NOT NULL
              AND NOT EXISTS (SELECT 1 FROM mcptasks.instances AS i WHERE i.instance_id = t.instance_id))
        BEGIN
            SET @now = SYSUTCDATETIME();

            -- The locking read sees an instance that registered after this statement started.
            {ReaperMove("@left", "ix_active_instance", "N'instance_dead'", ExpiresAt)}
            WHERE t.instance_id IS NOT NULL
              AND NOT EXISTS (
                  SELECT 1 FROM mcptasks.instances AS i WITH (READCOMMITTEDLOCK)
                  WHERE i.instance_id = t.instance_id)
            {SeekCascade};
        END;
        COMMIT TRANSACTION;
        """;

    /// <summary>
    /// 12. Reaper TTL: one move in one transaction, returning the tasks it moved. Their result
    /// stays readable for the row's own TTL from now, but never past <c>delete_after</c>.
    /// </summary>
    /// <remarks>
    /// STO-013, STO-050. As in the sweep, the result is sent before the commit.
    /// </remarks>
    public static readonly string Expire =
        $"""
        SET NOCOUNT ON;
        SET XACT_ABORT ON;
        DECLARE @now datetime2(6) = SYSUTCDATETIME();
        BEGIN TRANSACTION;
        {ReaperMove("@batch_size", "ix_active_expires", "N'ttl'", TtlResultExpiresAt())}
        WHERE t.expires_at < @now
        {SeekCascade};
        COMMIT TRANSACTION;
        """;

    /// <summary>13. Reaper: delete instance rows.</summary>
    /// <remarks>
    /// The locking read of the tasks sees a claim committed just before the instance was marked
    /// dead, even when that happened after this statement started.
    /// </remarks>
    public const string DeleteDeadInstances =
        """
        DELETE i
        FROM mcptasks.instances AS i
        WHERE i.state = N'dead'
          AND NOT EXISTS (
              SELECT 1
              FROM mcptasks.active_tasks AS t WITH (READCOMMITTEDLOCK, INDEX(ix_active_instance))
              WHERE t.instance_id = i.instance_id AND t.instance_id IS NOT NULL);
        """;

    private const string OwnerFilter =
        """
        owner_issuer = @owner_issuer AND owner_subject = @owner_subject
          AND DATALENGTH(owner_issuer) = DATALENGTH(@owner_issuer)
          AND DATALENGTH(owner_subject) = DATALENGTH(@owner_subject)
        """;

    // The delete of a task cascades to its input requests under range locks. Nested loops make the
    // cascade seek the requests of the moved tasks; a hash join scans, and so locks, all of them.
    private const string SeekCascade = "OPTION (LOOP JOIN)";

    // ended_at of a move (SQL-017): the latest of @now, queued_at and claimed_at. @now is read
    // before the delete, which may wait for the claim of this row, or see a claim that committed
    // after @now was read; the clock can also step back. A NULL claimed_at is ignored. Static
    // properties: the statements above are initialized before any field declared here would be.
    private static string EndedAt => Latest(Latest("@now", "deleted.queued_at"), "deleted.claimed_at");

    // queued_ms and run_ms of a move, from the stored times.
    private static string QueuedMilliseconds =>
        $"{ElapsedMicroseconds("deleted.queued_at", $"COALESCE(deleted.claimed_at, {EndedAt})")} / 1000";

    private static string RunMilliseconds => $"{ElapsedMicroseconds("deleted.claimed_at", EndedAt)} / 1000";

    // What result_expires_at is after every move but the TTL one.
    private const string ExpiresAt = "deleted.expires_at";

    // The later of two times; the first when the second is NULL. SQL Server 2019 has no GREATEST.
    private static string Latest(string time, string other) =>
        $"CASE WHEN {other} > {time} THEN {other} ELSE {time} END";

    private static string MoveStatement(string ownerFilter) =>
        $"""
        SET NOCOUNT ON;
        DECLARE @now datetime2(6) = SYSUTCDATETIME();
        DELETE t
        {MoveOutput("@status", "@reason", "@message", "@result", ExpiresAt)}
        FROM mcptasks.active_tasks AS t WITH (ROWLOCK, FORCESEEK)
        WHERE t.task_id = @task_id{ownerFilter}
        {SeekCascade};
        SELECT @@ROWCOUNT;
        """;

    // A reaper move: failed, no status message, no result. Rows another transaction has locked are
    // skipped. Besides storing the finished rows it returns, for each, what the caller is told
    // (STO-050), in the order SqlServerTaskDialect reads it, from the same expressions and the same
    // @now. The caller appends the WHERE clause.
    private static string ReaperMove(string batch, string index, string reason, string resultExpiresAt) =>
        $"""
        DELETE TOP ({batch}) t
        {MoveOutput(
            "N'failed'",
            reason,
            "CAST(NULL AS nvarchar(max))",
            "CAST(NULL AS varbinary(max))",
            resultExpiresAt)}
        OUTPUT deleted.task_id, {reason}, deleted.owner_issuer, deleted.owner_subject, deleted.tool_name,
               {QueuedMilliseconds}, {RunMilliseconds}, {EndedAt}, deleted.instance_id
        FROM mcptasks.active_tasks AS t WITH (INDEX({index}), ROWLOCK, READPAST, READCOMMITTEDLOCK)
        """;

    // STO-013: the one place that says what a finished row holds.
    private static string MoveOutput(
        string status,
        string reason,
        string message,
        string result,
        string resultExpiresAt) =>
        $"""
        OUTPUT deleted.task_id, deleted.owner_issuer, deleted.owner_subject, deleted.instance_id,
               deleted.tool_name, {status}, {reason}, {message}, deleted.created_at,
               {QueuedMilliseconds}, {RunMilliseconds},
               {EndedAt}, {result}, {resultExpiresAt}, {After("@now", "@keep")}
        INTO mcptasks.finished_tasks
            (task_id, owner_issuer, owner_subject, instance_id, tool_name, status, terminal_reason,
             status_message, created_at, queued_ms, run_ms, ended_at, result, result_expires_at, delete_after)
        """;

    // STO-013, the TTL move: @now plus the row's own TTL, or delete_after where that is earlier.
    // The TTL is added as seconds and the microseconds left, because DATEADD takes 32-bit numbers
    // only; the seconds fit, as the enqueue binds a TTL the same way.
    private static string TtlResultExpiresAt()
    {
        const string Ttl = "DATEDIFF_BIG(microsecond, deleted.created_at, deleted.expires_at)";
        var ttlEnd =
            $"DATEADD(second, CAST({Ttl} / 1000000 AS int), "
            + $"DATEADD(microsecond, CAST({Ttl} % 1000000 AS int), @now))";
        var deleteAfter = After("@now", "@keep");
        return $"CASE WHEN {ttlEnd} < {deleteAfter} THEN {ttlEnd} ELSE {deleteAfter} END";
    }
}
