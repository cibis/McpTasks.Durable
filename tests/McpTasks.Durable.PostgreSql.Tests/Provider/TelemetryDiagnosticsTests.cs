// Compiled into both provider test projects.
using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using McpTasks.Durable.Storage.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

#if SQLSERVER_TESTS
namespace McpTasks.Durable.SqlServer.Tests.Provider;
#else
namespace McpTasks.Durable.PostgreSql.Tests.Provider;
#endif

/// <summary>The two database gauges of telemetry over the provider's diagnostics.</summary>
public sealed class TelemetryDiagnosticsTests(TestServer server) : IServerTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "TEL-007")]
    [Trait("Req", "TEL-011")]
    public async Task DatabaseGauges_OfAStartedProvider_ReportItsDiagnosticsWithItsName()
    {
        await using var db = await ProviderDatabase.CreateAsync(server);
        await using var open = await db.HoldOldTransactionAsync();
        await using var services = ProviderDatabase.Services(db.Database.App);
        var factory = services.GetRequiredService<IMeterFactory>();
        var seen = new ConcurrentDictionary<string, (double Value, string? Provider)>();
        using var listener = new MeterListener
        {
            InstrumentPublished = (instrument, l) =>
            {
                if (ReferenceEquals(instrument.Meter.Scope, factory) &&
                    instrument.Name is "mcptasks.db.cleanup_debt" or "mcptasks.db.oldest_xact_age")
                {
                    l.EnableMeasurementEvents(instrument);
                }
            },
        };
        void Add(Instrument instrument, double value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
        {
            string? provider = null;
            foreach (var tag in tags)
            {
                if (tag.Key == "provider")
                {
                    provider = tag.Value?.ToString();
                }
            }

            seen[instrument.Name] = (value, provider);
        }

        listener.SetMeasurementEventCallback<long>((i, v, t, _) => Add(i, v, t));
        listener.SetMeasurementEventCallback<int>((i, v, t, _) => Add(i, v, t));
        listener.SetMeasurementEventCallback<double>((i, v, t, _) => Add(i, v, t));
        var name = services.GetRequiredService<ITaskStorageProvider>().Name;
        var hosted = services.GetServices<IHostedService>().ToList();
        foreach (var service in hosted)
        {
            await service.StartAsync(Token);
        }

        listener.Start();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        while (seen.Count < 2)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(100), deadline.Token);
            listener.RecordObservableInstruments();
        }

        foreach (var service in hosted)
        {
            await service.StopAsync(Token);
        }

        Assert.All(seen.Values, m => Assert.Equal(name, m.Provider));
        Assert.True(seen["mcptasks.db.cleanup_debt"].Value >= 0);
        Assert.InRange(seen["mcptasks.db.oldest_xact_age"].Value, 1, 60);
    }
}
