using System.Globalization;

namespace McpTasks.SystemTests.Infrastructure;

/// <summary>
/// The Azure CLI commands the Azure driver uses on the Container App of a run. Every command goes through an
/// <see cref="IProcessRunner"/>. Command lines carry resource names and server settings only: the connection
/// string never reaches a command line, a log line or an error message.
/// </summary>
/// <remarks>
/// <b>Stopping ONE replica.</b> The CLI has no command for it: <c>az containerapp replica</c> offers
/// <c>list</c> and <c>show</c> only, and the platform picks the replica that scale-in removes. The closest
/// supported way is <see cref="StopOneReplicaAsync"/>: scale in by one. The replica ends gracefully (SIGTERM, then
/// the instance drains), which is a stop, not a crash, and which replica goes is not under our control.
/// </remarks>
public sealed class AzureCli(
    AzureSettings settings,
    IProcessRunner runner,
    Action<string> log,
    Func<TimeSpan, CancellationToken, Task>? delay = null)
{
    private readonly Func<TimeSpan, CancellationToken, Task> _pause = delay ?? Task.Delay;

    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(10);

    private readonly string[] _app = ["-g", settings.ResourceGroup, "-n", settings.AppName];

    private static readonly Lazy<string> Resolved = new(
        () => Resolve(OperatingSystem.IsWindows(), Environment.GetEnvironmentVariable("PATH")));

    /// <summary>
    /// The full path of <c>az.cmd</c> on Windows (a batch file started by bare name through CreateProcess runs with
    /// a wrong <c>%~dp0</c> and fails with exit 1 and its message on stdout), <c>az</c> elsewhere. Cached.
    /// </summary>
    public static string Executable => Resolved.Value;

    /// <summary>
    /// Windows: the first <c>az.cmd</c> found in the <paramref name="path"/> entries, as a full path; the bare name
    /// when none exists. Elsewhere: <c>az</c>.
    /// </summary>
    public static string Resolve(bool windows, string? path)
    {
        if (!windows)
        {
            return "az";
        }

        foreach (var entry in (path ?? string.Empty).Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var candidate = Path.Combine(entry.Trim().Trim('"'), "az.cmd");
                if (File.Exists(candidate))
                {
                    return Path.GetFullPath(candidate);
                }
            }
            catch (ArgumentException)
            {
                // An invalid PATH entry is skipped.
            }
        }

        return "az.cmd";
    }

    /// <summary>The names of the running replicas.</summary>
    public async Task<IReadOnlyList<string>> ReplicasAsync(CancellationToken cancellationToken) =>
        Lines(await RunAsync(
            ["containerapp", "replica", "list", .. _app, "--query", "[].name", "-o", "tsv"], cancellationToken));

    /// <summary>The name of the app's newest revision.</summary>
    public async Task<string> LatestRevisionAsync(CancellationToken cancellationToken) =>
        Lines(await RunAsync(
            ["containerapp", "show", .. _app, "--query", "properties.latestRevisionName", "-o", "tsv"],
            cancellationToken)).FirstOrDefault()
        ?? throw new InvalidOperationException("The app has no revision.");

    /// <summary>Restarts the replicas of the newest revision.</summary>
    public async Task RestartRevisionAsync(CancellationToken cancellationToken)
    {
        var revision = await LatestRevisionAsync(cancellationToken);
        await RunAsync(["containerapp", "revision", "restart", .. _app, "--revision", revision], cancellationToken);
    }

    /// <summary>Sets exactly <paramref name="replicas"/> replicas (minimum and maximum).</summary>
    public Task ScaleAsync(int replicas, CancellationToken cancellationToken) =>
        UpdateAsync(replicas, new Dictionary<string, string>(), [], cancellationToken);

    /// <summary>
    /// Scales in by one replica; the closest supported way to stop one replica (see the class remarks).
    /// Returns the new number of replicas.
    /// </summary>
    public async Task<int> StopOneReplicaAsync(CancellationToken cancellationToken)
    {
        var replicas = (await ReplicasAsync(cancellationToken)).Count;
        if (replicas < 2)
        {
            throw new InvalidOperationException("Only one replica runs; scaling in would stop the app.");
        }

        await ScaleAsync(replicas - 1, cancellationToken);
        return replicas - 1;
    }

    /// <summary>
    /// One <c>az containerapp update</c>: the replica count, server settings to set (<c>Tasks__*</c>, not secrets)
    /// and the names of settings to remove.
    /// </summary>
    public Task UpdateAsync(
        int replicas,
        IReadOnlyDictionary<string, string> setEnvironment,
        IReadOnlyCollection<string> removeEnvironment,
        CancellationToken cancellationToken)
    {
        var count = replicas.ToString(CultureInfo.InvariantCulture);
        List<string> arguments = ["containerapp", "update", .. _app, "--min-replicas", count, "--max-replicas", count];
        if (setEnvironment.Count > 0)
        {
            arguments.Add("--set-env-vars");
            arguments.AddRange(setEnvironment.Select(s => $"{s.Key}={s.Value}"));
        }

        if (removeEnvironment.Count > 0)
        {
            arguments.Add("--remove-env-vars");
            arguments.AddRange(removeEnvironment);
        }

        arguments.AddRange(["-o", "none"]);
        return RunAsync(arguments, cancellationToken);
    }

    private static string[] Lines(string output) =>
        output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.TrimEnd('\r')).Where(l => l.Length > 0).ToArray();

    /// <summary>
    /// Waits until the app has exactly <paramref name="count"/> replicas and every one belongs to the newest
    /// revision (replica names start with the revision name): after a restart the replicas of the previous run
    /// drain for up to the termination grace period (330 s) and must be gone. Logs the list at each poll. The
    /// limit is counted in the pauses taken. Returns the replicas; throws listing them when they do not settle.
    /// </summary>
    public async Task<IReadOnlyList<string>> WaitForReplicasAsync(
        int count, TimeSpan limit, TimeSpan every, CancellationToken cancellationToken)
    {
        var waited = TimeSpan.Zero;
        while (true)
        {
            var revision = await LatestRevisionAsync(cancellationToken);
            var replicas = await ReplicasAsync(cancellationToken);
            var current = replicas.Count(r => r.StartsWith(revision + "-", StringComparison.Ordinal));
            log($"Replicas of {revision}: [{string.Join(", ", replicas)}] ({current} of the current revision, {count} wanted)");
            if (replicas.Count == count && current == count)
            {
                return replicas;
            }

            if (waited >= limit)
            {
                throw new InvalidOperationException(
                    $"The replicas did not settle to {count} of revision {revision} within {limit}: [{string.Join(", ", replicas)}]");
            }

            await _pause(every, cancellationToken);
            waited += every;
        }
    }

    private static readonly TimeSpan[] RetryPauses = [TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5)];

    private static readonly string[] NetworkMarkers =
    [
        "Connection aborted", "ConnectionResetError", "Connection reset", "timed out", "Temporary failure",
        "ServiceUnavailable", "TooManyRequests",
    ];

    /// <summary>True for show and list commands (the first words before an option); never for update, restart or scale.</summary>
    private static bool IsReadOnly(IReadOnlyList<string> arguments) =>
        arguments.TakeWhile(a => !a.StartsWith('-')).Take(4).Any(a => a is "show" or "list");

    private async Task<string> RunAsync(IReadOnlyList<string> arguments, CancellationToken cancellationToken)
    {
        var line = "az " + string.Join(' ', arguments.Select(Quote));
        var readOnly = IsReadOnly(arguments);
        for (var attempt = 0; ; attempt++)
        {
            var result = await runner.RunAsync(Executable, arguments, Timeout, cancellationToken);
            log($"{line} -> exit {result.ExitCode}");
            if (result.ExitCode == 0)
            {
                return result.Output;
            }

            var detail = string.IsNullOrWhiteSpace(result.Error)
                ? Lines(result.Output).FirstOrDefault() ?? string.Empty
                : result.Error;
            if (readOnly && attempt < RetryPauses.Length
                && NetworkMarkers.Any(m => detail.Contains(m, StringComparison.OrdinalIgnoreCase)))
            {
                log($"Transient failure of a read-only command, retry {attempt + 1} of {RetryPauses.Length} after {RetryPauses[attempt]}: {Redact(detail)}");
                await _pause(RetryPauses[attempt], cancellationToken);
                continue;
            }

            throw new InvalidOperationException($"{line} exited {result.ExitCode}: {Redact(detail)}");
        }
    }

    /// <summary>The text of a command line argument as it should be shown: quoted when it has a space.</summary>
    private static string Quote(string argument) => argument.Contains(' ', StringComparison.Ordinal) ? $"\"{argument}\"" : argument;

    /// <summary>Removes the connection string (and its parts) from text that may be shown.</summary>
    private string Redact(string text)
    {
        var shown = text.Trim();
        foreach (var secret in Secrets.Of(settings.Connection))
        {
            shown = shown.Replace(secret, "***", StringComparison.Ordinal);
        }

        return shown.Length <= 2000 ? shown : shown[..2000] + " ...";
    }
}

/// <summary>The parts of a connection string that must never be shown.</summary>
public static class Secrets
{
    /// <summary>The whole string and the values of its password-like keys, longest first.</summary>
    public static IEnumerable<string> Of(string connection)
    {
        var parts = new List<string> { connection };
        foreach (var pair in connection.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var at = pair.IndexOf('=', StringComparison.Ordinal);
            if (at > 0 && pair[..at].Trim().Contains("password", StringComparison.OrdinalIgnoreCase) && at < pair.Length - 1)
            {
                parts.Add(pair[(at + 1)..].Trim());
            }
        }

        return parts.Where(p => p.Length > 0).OrderByDescending(p => p.Length);
    }
}
