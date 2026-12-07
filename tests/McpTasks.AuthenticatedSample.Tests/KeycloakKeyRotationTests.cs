using System.Diagnostics;
using McpTasks.AuthenticatedSample.Tests.Infrastructure;

namespace McpTasks.AuthenticatedSample.Tests;

/// <summary>
/// Signing key rotation and removal at a real provider, against the guarantees of REF-033 (and REF-020).
/// Each test starts a sample process of its own, so its key cache is fresh. Every key provider a test
/// adds is removed again in a finally block, so the long-lived sample of the other Keycloak tests is not
/// disturbed.
/// </summary>
[Collection(KeycloakGroup.Name)]
[Trait("Category", "AuthSample")]
[Trait("Realm", "Keycloak")]
public sealed class KeycloakKeyRotationTests(KeycloakHost keycloak)
{
    private const int UnknownKeyRefreshSeconds = 5;
    private static int _priority = 200;

    private static void Note(string text)
    {
        TestContext.Current.TestOutputHelper?.WriteLine(text);
        TestContext.Current.SendDiagnosticMessage(text);
    }

    private static int NextPriority() => Interlocked.Add(ref _priority, 10);

    private async Task RemoveAsync(List<string> componentIds)
    {
        foreach (var id in componentIds)
        {
            await keycloak.RemoveComponentAsync(id);
        }

        componentIds.Clear();
    }

    /// <summary>
    /// Presents the token about every second until it is accepted or the limit is reached. Returns the
    /// statuses and the seconds from the first request to the first 200 (null when never accepted).
    /// </summary>
    private static async Task<(List<int> Statuses, double? AcceptedAfter)> PollUntilAcceptedAsync(McpHttp client, string token, TimeSpan limit)
    {
        var clock = Stopwatch.StartNew();
        var statuses = new List<int>();
        while (true)
        {
            var started = clock.Elapsed;
            var status = (await client.SleepAsync(1, token)).Status;
            statuses.Add(status);
            if (status == 200)
            {
                return (statuses, started.TotalSeconds);
            }

            if (clock.Elapsed > limit)
            {
                return (statuses, null);
            }

            var wait = TimeSpan.FromSeconds(1) - (clock.Elapsed - started);
            if (wait > TimeSpan.Zero)
            {
                await Task.Delay(wait, TestContext.Current.CancellationToken);
            }
        }
    }

    private static string Fmt(double? value) =>
        value is { } v ? v.ToString("F1", System.Globalization.CultureInfo.InvariantCulture) : "never";

    private static Dictionary<string, string> Fast() =>
        new Dictionary<string, string> { ["Authentication__UnknownKeyRefreshSeconds"] = UnknownKeyRefreshSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture) };

    private static string Summary(List<int> statuses) =>
        string.Join(",", statuses.GroupBy(s => s).Select(g => $"{g.Key}x{g.Count()}"));

    [Fact]
    [Trait("Req", "REF-033")]
    [Trait("Req", "REF-020")]
    public async Task NewSigningKey_TokenOfNewKid_IsAcceptedWithinUnknownKeyRefreshPlusTenSeconds()
    {
        var added = new List<string>();
        var (process, uri) = await keycloak.StartOwnSampleAsync(extraSettings: Fast());
        using (process)
        using (var client = new McpHttp(uri))
        {
            try
            {
                added.Add(await keycloak.AddSigningKeyAsync(NextPriority()));
                var tokenA = await keycloak.AliceAsync();
                Assert.Equal(200, (await client.SleepAsync(1, tokenA)).Status);

                // Precondition: no key refresh in the UnknownKeyRefreshSeconds before the first request with the new token.
                await Task.Delay(TimeSpan.FromSeconds(UnknownKeyRefreshSeconds + 1), TestContext.Current.CancellationToken);
                added.Add(await keycloak.AddSigningKeyAsync(NextPriority()));
                var tokenB = await keycloak.AliceAsync();
                Assert.NotEqual(KeycloakHost.Parse(tokenA).Kid, KeycloakHost.Parse(tokenB).Kid);

                var (statuses, acceptedAfter) = await PollUntilAcceptedAsync(client, tokenB, TimeSpan.FromSeconds(UnknownKeyRefreshSeconds + 10));
                Note($"New key: statuses of the polls [{Summary(statuses)}], first 401: {statuses[0] == 401}, first 200 after {Fmt(acceptedAfter)} s (bound {UnknownKeyRefreshSeconds + 10} s).");

                Assert.NotNull(acceptedAfter);
                Assert.True(acceptedAfter <= UnknownKeyRefreshSeconds + 10, $"Accepted after {acceptedAfter} s.");
            }
            finally
            {
                await RemoveAsync(added);
            }
        }
    }

    [Fact]
    [Trait("Req", "REF-033")]
    [Trait("Req", "REF-020")]
    public async Task SecondRotation_AfterEarlierRefresh_IsPickedUpWithinUnknownKeyRefreshPlusTenSeconds()
    {
        var added = new List<string>();
        var (process, uri) = await keycloak.StartOwnSampleAsync(extraSettings: Fast());
        using (process)
        using (var client = new McpHttp(uri))
        {
            try
            {
                added.Add(await keycloak.AddSigningKeyAsync(NextPriority()));
                var tokenA = await keycloak.AliceAsync();
                Assert.Equal(200, (await client.SleepAsync(1, tokenA)).Status);
                await Task.Delay(TimeSpan.FromSeconds(UnknownKeyRefreshSeconds + 1), TestContext.Current.CancellationToken);

                // First rotation: B is accepted, so a refresh happened no later than this moment.
                added.Add(await keycloak.AddSigningKeyAsync(NextPriority()));
                var tokenB = await keycloak.AliceAsync();
                var (statusesB, acceptedB) = await PollUntilAcceptedAsync(client, tokenB, TimeSpan.FromSeconds(UnknownKeyRefreshSeconds + 10));
                Assert.NotNull(acceptedB);
                var earlierRefreshNoLaterThan = Stopwatch.StartNew();

                // Second rotation straight after: bound counted from the earlier refresh.
                added.Add(await keycloak.AddSigningKeyAsync(NextPriority()));
                var tokenC = await keycloak.AliceAsync();
                var kids = await keycloak.JwksKidsAsync();
                Assert.Contains(KeycloakHost.Parse(tokenC).Kid, kids);

                var (statusesC, acceptedC) = await PollUntilAcceptedAsync(client, tokenC, TimeSpan.FromSeconds(UnknownKeyRefreshSeconds + 10));
                var sinceEarlierRefresh = earlierRefreshNoLaterThan.Elapsed.TotalSeconds;
                Note($"First rotation: [{Summary(statusesB)}], accepted after {acceptedB:F1} s. Second rotation: [{Summary(statusesC)}], first 200 after {Fmt(acceptedC)} s of its first request, {sinceEarlierRefresh:F1} s after the first rotation was accepted (bound {UnknownKeyRefreshSeconds + 10} s after the earlier refresh).");

                Assert.NotNull(acceptedC);
                Assert.True(sinceEarlierRefresh <= UnknownKeyRefreshSeconds + 10 + 2, $"Second rotation accepted {sinceEarlierRefresh} s after the earlier refresh.");
            }
            finally
            {
                await RemoveAsync(added);
            }
        }
    }

    [Fact]
    [Trait("Req", "REF-033")]
    [Trait("Req", "REF-020")]
    [Trait("Slow", "true")]
    public async Task RemovedSigningKey_EveryRequestLaterThanIntervalPlusSixtySeconds_IsRefused()
    {
        const int intervalMinutes = 5;
        var boundSeconds = (intervalMinutes * 60) + 60;
        var added = new List<string>();
        var (process, uri) = await keycloak.StartOwnSampleAsync(
            extraSettings: new Dictionary<string, string> { ["Authentication__KeyRefreshIntervalMinutes"] = intervalMinutes.ToString(System.Globalization.CultureInfo.InvariantCulture) });
        using (process)
        using (var client = new McpHttp(uri))
        {
            try
            {
                // The token must outlive the whole observation: a longer access token lifetime (restored below).
                await keycloak.SetAccessTokenLifespanAsync(1800);

                // Key X signs token A (highest priority); the keys of the realm are cached by the first request.
                added.Add(await keycloak.AddSigningKeyAsync(NextPriority()));
                var tokenA = await keycloak.AliceAsync();
                var kidA = KeycloakHost.Parse(tokenA).Kid;
                var expires = KeycloakHost.Parse(tokenA).ValidTo;
                Assert.Equal(200, (await client.SleepAsync(1, tokenA)).Status);

                // Remove the provider of key X and check that the JWKS no longer lists kid A.
                var componentOfA = await keycloak.ComponentOfKidAsync(kidA);
                await keycloak.RemoveComponentAsync(componentOfA);
                added.Remove(componentOfA);
                var removedAt = Stopwatch.StartNew();
                Assert.DoesNotContain(kidA, await keycloak.JwksKidsAsync());
                Assert.True(expires > DateTime.UtcNow.AddSeconds(boundSeconds + 120), $"The token must not expire during the test (exp {expires:O}).");

                // From the removal on, a request with token A every 5 s until the bound plus 90 s.
                var log = new List<(double At, int Status)>();
                var until = TimeSpan.FromSeconds(boundSeconds + 90);
                while (removedAt.Elapsed < until)
                {
                    var at = removedAt.Elapsed.TotalSeconds;
                    log.Add((at, (await client.SleepAsync(1, tokenA)).Status));
                    var wait = TimeSpan.FromSeconds(5) - (removedAt.Elapsed - TimeSpan.FromSeconds(at));
                    if (wait > TimeSpan.Zero)
                    {
                        await Task.Delay(wait, TestContext.Current.CancellationToken);
                    }
                }

                var first401 = log.FirstOrDefault(e => e.Status == 401);
                var lastAccepted = log.LastOrDefault(e => e.Status == 200);
                var later = log.Where(e => e.At > boundSeconds).ToList();
                Note($"Removal of kid {kidA}: {log.Count} requests (every 5 s) over {removedAt.Elapsed.TotalSeconds:F0} s after the removal; first 401 at {(first401.Status == 401 ? Fmt(first401.At) : "never")} s; last 200 at {lastAccepted.At:F0} s; "
                    + $"requests later than {boundSeconds} s: {later.Count}, statuses [{Summary(later.Select(e => e.Status).ToList())}].");

                Assert.True(later.Count >= 10, "Requests were made around and after the bound.");
                Assert.All(later, e => Assert.True(e.Status == 401, $"Request {e.At:F0} s after the removal (bound {boundSeconds} s) answered {e.Status}."));
            }
            finally
            {
                try
                {
                    await RemoveAsync(added);
                }
                finally
                {
                    await keycloak.SetAccessTokenLifespanAsync(300);
                }
            }
        }
    }
}
