using McpTasks.Durable.Hosting.Contracts;
using McpTasks.Durable.SqlServer.Tests.Database;
using McpTasks.Durable.Tests.Fakes;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace McpTasks.AuthenticatedSample.Tests.Infrastructure;

/// <summary>
/// Two instances of the authenticated sample in this process, on real Kestrel ports and one database of
/// their own, in broker mode (REF-040, HST-046): locally with one shared in-memory broker registered through
/// <c>ConfigureTestServices</c> (<c>ServiceBus:Namespace</c> stays unset, so exactly one broker exists), on
/// Azure (MCPTASKS_SERVICEBUS_NAMESPACE set) with the real Service Bus on a queue pair of its own and the
/// external Azure SQL database.
/// </summary>
public sealed class BrokerCluster : IAsyncDisposable
{
    private readonly List<WebApplicationFactory<Program>> _factories = [];
    private ServiceBusQueuePair? _pair;

    private BrokerCluster()
    {
    }

    /// <summary>True when the run uses the real Service Bus (and then the external Azure SQL database).</summary>
    public static bool IsReal => ServiceBusQueuePairs.IsReal;

    /// <summary>The value of the <c>Broker</c> trait: <c>Real</c> or <c>InMemory</c>.</summary>
    public static string Mode => IsReal ? "Real" : "InMemory";

    /// <summary>The shared in-memory broker; null with the real Service Bus.</summary>
    internal InMemorySignalBroker? Broker { get; private set; }

    public IReadOnlyList<Uri> Uris { get; private set; } = [];

    /// <summary>
    /// Starts <paramref name="instances"/> instances. <paramref name="change"/> changes the settings
    /// (keys as in configuration, <c>Section:Key</c>) after the standard ones.
    /// </summary>
    public static async Task<BrokerCluster> StartAsync(
        AuthSampleHost host, Action<Dictionary<string, string?>>? change = null, int instances = 2)
    {
        var cluster = new BrokerCluster();
        try
        {
            await cluster.StartInstancesAsync(host, change, instances);
        }
        catch
        {
            await cluster.DisposeAsync();
            throw;
        }

        return cluster;
    }

    public SampleTarget Target(int instance, LocalIssuer issuer) =>
        new(Uris[instance], issuer, () => string.Empty);

    public async ValueTask DisposeAsync()
    {
        foreach (var factory in _factories)
        {
            await factory.DisposeAsync();
        }

        _factories.Clear();
        if (_pair is { } pair)
        {
            _pair = null;
            await ServiceBusQueuePairs.ReturnAsync(pair, [], CancellationToken.None);
        }
    }

    private async Task StartInstancesAsync(AuthSampleHost host, Action<Dictionary<string, string?>>? change, int instances)
    {
        string provider;
        string connection;
        if (IsReal)
        {
            (provider, connection) = ("sqlserver", await ExternalAzureSql.PrepareAsync());
            _pair = await ServiceBusQueuePairs.TakeAsync(CancellationToken.None);
        }
        else
        {
            (provider, connection) = ("postgresql", await host.NewDatabaseAsync());
            Broker = new InMemorySignalBroker();
        }

        var uris = new List<Uri>();
        for (var i = 0; i < instances; i++)
        {
            var port = SampleProcess.FreePort();
            var settings = new Dictionary<string, string?>
            {
                ["ConnectionStrings:Tasks"] = connection,
                ["Tasks:Provider"] = provider,
                ["Authentication:Authority"] = host.Issuer.Authority,
                ["Authentication:Audience"] = host.Issuer.Audience,
                ["Authentication:ResourceUrl"] = AuthSampleHost.ResourceUrl(port),
                ["Authentication:RequireHttpsMetadata"] = "false",
                // One endpoint per instance: instances of one process would share the default pipe name.
                ["Tasks:PreStopEndpoint"] = "authsample-" + Guid.NewGuid().ToString("N"),
                ["urls"] = $"http://127.0.0.1:{port}",
            };
            if (_pair is { } pair)
            {
                settings["ServiceBus:Namespace"] = ServiceBusQueuePairs.Namespace;
                settings["ServiceBus:WorkQueueName"] = pair.WorkQueueName;
                settings["ServiceBus:SignalQueueName"] = pair.SignalQueueName;
            }

            change?.Invoke(settings);

            var broker = Broker;
            var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment("Production");
                foreach (var (key, value) in settings)
                {
                    builder.UseSetting(key, value);
                }

                if (broker is not null)
                {
                    builder.ConfigureTestServices(services =>
                    {
                        services.RemoveAll<IMcpTaskSignalBroker>();
                        services.AddSingleton<IMcpTaskSignalBroker>(broker);
                    });
                }
            });
            factory.UseKestrel();
            _factories.Add(factory);
            factory.StartServer();
            uris.Add(new Uri($"http://127.0.0.1:{port}"));
        }

        Uris = uris;
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        foreach (var uri in uris)
        {
            await WaitReadyAsync(http, uri);
        }
    }

    private static async Task WaitReadyAsync(HttpClient http, Uri baseUri)
    {
        var deadline = DateTime.UtcNow.AddSeconds(120);
        HttpResponseMessage? last = null;
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                last?.Dispose();
                last = await http.GetAsync(new Uri(baseUri, "/health/ready"));
                if (last.IsSuccessStatusCode)
                {
                    last.Dispose();
                    return;
                }
            }
            catch (HttpRequestException)
            {
                // not listening yet
            }
            catch (TaskCanceledException)
            {
                // slow answer
            }

            await Task.Delay(500);
        }

        throw new TimeoutException($"{baseUri} /health/ready did not answer 200 in time (last: {(int?)last?.StatusCode}).");
    }
}
