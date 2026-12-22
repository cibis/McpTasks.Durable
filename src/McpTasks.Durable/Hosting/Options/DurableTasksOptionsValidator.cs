using System.Text;
using McpTasks.Durable.Hosting.Contracts;
using Microsoft.Extensions.Options;

namespace McpTasks.Durable.Hosting.Options;

/// <summary>The rules on options that stop startup when broken.</summary>
/// <remarks>HST-004, HST-011, HST-012, HST-033, HST-039, HST-051, HST-052</remarks>
internal sealed class DurableTasksOptionsValidator : IValidateOptions<DurableTasksOptions>
{
    private static readonly TimeSpan MaxFinishedRetention = TimeSpan.FromDays(30);
    private const int MinPayloadBytes = 1024;
    private const int MaxPayloadBytes = 16 * 1024 * 1024;

    public ValidateOptionsResult Validate(string? name, DurableTasksOptions options)
    {
        var failures = new List<string>();

        // long: large configured values must not overflow and pass.
        long heartbeat = options.HeartbeatIntervalSeconds;
        long lease = options.LeaseSeconds;

        if (options.SelfFenceAfterSeconds > lease - (3 * heartbeat))
        {
            failures.Add(
                $"Tasks: SelfFenceAfterSeconds ({options.SelfFenceAfterSeconds}) must be at most " +
                $"LeaseSeconds ({lease}) - 3 x HeartbeatIntervalSeconds ({heartbeat}).");
        }

        if (lease < 6 * heartbeat)
        {
            failures.Add(
                $"Tasks: LeaseSeconds ({lease}) must be at least " +
                $"6 x HeartbeatIntervalSeconds ({heartbeat}).");
        }

        // Unset means TaskTtl (DurableTasksOptionsDefaults).
        var retention = options.FinishedRetention ?? options.TaskTtl;

        if (retention < options.TaskTtl)
        {
            failures.Add(
                $"Tasks: FinishedRetention ({retention}) must not be below TaskTtl ({options.TaskTtl}).");
        }

        if (retention > MaxFinishedRetention)
        {
            failures.Add($"Tasks: FinishedRetention ({retention}) must be at most 30 days.");
        }

        if (options.PreStopDelaySeconds < 0)
        {
            failures.Add($"Tasks: PreStopDelaySeconds ({options.PreStopDelaySeconds}) must not be negative.");
        }

        if (options.WriteRateLimitPerSecond < 1)
        {
            failures.Add($"Tasks: WriteRateLimitPerSecond ({options.WriteRateLimitPerSecond}) must be at least 1.");
        }

        if (options.WriteRateLimitBurst < 1)
        {
            failures.Add($"Tasks: WriteRateLimitBurst ({options.WriteRateLimitBurst}) must be at least 1.");
        }

        if (options.MaxArgumentsBytes is < MinPayloadBytes or > MaxPayloadBytes)
        {
            failures.Add(
                $"Tasks: MaxArgumentsBytes ({options.MaxArgumentsBytes}) must be from {MinPayloadBytes} to {MaxPayloadBytes}.");
        }

        if (options.MaxAnswerBytes is < MinPayloadBytes or > MaxPayloadBytes)
        {
            failures.Add(
                $"Tasks: MaxAnswerBytes ({options.MaxAnswerBytes}) must be from {MinPayloadBytes} to {MaxPayloadBytes}.");
        }

        for (var index = 0; index < options.AllowedOrigins.Count; index++)
        {
            var origin = options.AllowedOrigins[index];

            if (!IsOrigin(origin))
            {
                failures.Add(
                    $"Tasks: AllowedOrigins[{index}] ('{origin}') must be an origin as a browser sends it: " +
                    "scheme://host, with :port unless it is the scheme's default, in ASCII (punycode " +
                    "for an international host name), with no user info, path, trailing slash or wildcard.");
            }
        }

        if (options.StorageProviderFactory is null)
        {
            failures.Add(
                "Tasks: no database provider is selected. Add the package " +
                "McpTasks.Durable.PostgreSql or McpTasks.Durable.SqlServer and " +
                "call o.UsePostgreSql(connectionString) or o.UseSqlServer(connectionString) " +
                "in WithDurableTasks.");
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }

    // HST-039: the header is compared as a whole, so an entry in any other form would never match.
    // Any scheme: browser extensions and web views have their own.
    private static bool IsOrigin(string? entry) =>
        Uri.TryCreate(entry, UriKind.Absolute, out var uri)
        && Ascii.IsValid(entry)
        && !entry.Contains('@') // user info, also empty, which Uri.UserInfo does not show
        && uri.Host.Length > 0
        && string.Equals(entry, uri.GetLeftPart(UriPartial.Authority), StringComparison.OrdinalIgnoreCase);
}
