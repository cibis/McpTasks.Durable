using System.Security.Claims;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Xunit;

namespace McpTasks.Conformance.Harness;

/// <summary>One server instance: its own host, listening on a loopback port.</summary>
internal sealed class ConformanceServer : IAsyncDisposable
{
    // Also bounds the stop of an instance that was cut off from the database.
    private static readonly TimeSpan ShutdownTimeout = TimeSpan.FromSeconds(5);

    private static readonly TimeSpan ShutdownMargin = TimeSpan.FromSeconds(1);

    private readonly WebApplication _app;
    private readonly HttpClient _http = new() { Timeout = Eventually.Deadline };
    private readonly Uri _endpoint;

    private ConformanceServer(ConformanceInstance instance, WebApplication app, LogCapture log)
    {
        Instance = instance;
        _app = app;
        _endpoint = new Uri(app.Urls.First());
        Log = log;
    }

    public ConformanceInstance Instance { get; }

    public string Name => Instance.Name;

    public LogCapture Log { get; }

    public McpConnection Connect(Caller caller, string? origin = null) => new(_http, _endpoint, caller, origin);

    public static async Task<ConformanceServer> StartAsync(
        McpTaskStoreFixture fixture, ConformanceInstance instance, ToolProbe probe)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var log = new LogCapture();
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Logging.AddProvider(log);
        builder.Services.Configure<HostOptions>(options => options.ShutdownTimeout = ShutdownTimeout);

        var server = builder.Services.AddMcpServer()
            .WithHttpTransport(options => options.Stateless = true)
            .WithTools(new ConformanceTools(probe, instance.Name).Create());
        fixture.ConfigureServer(server, instance);

        var app = builder.Build();
        try
        {
            app.Use((context, next) =>
            {
                var issuer = context.Request.Headers[McpConnection.IssuerHeader].ToString();
                var subject = context.Request.Headers[McpConnection.SubjectHeader].ToString();
                if (issuer.Length > 0 && subject.Length > 0)
                {
                    context.User = new ClaimsPrincipal(new ClaimsIdentity(
                        [new Claim(ConformanceCaller.IssuerClaim, issuer), new Claim(ConformanceCaller.SubjectClaim, subject)],
                        "conformance"));
                }

                return next(context);
            });
            app.MapMcp();
            await app.StartAsync(cancellationToken);
            await WaitUntilReadyAsync(app, instance, log);
        }
        catch
        {
            await app.DisposeAsync();
            throw;
        }

        return new ConformanceServer(instance, app, log);
    }

    public async ValueTask DisposeAsync()
    {
        _http.Dispose();
        // The host cuts the stop short by itself after ShutdownTimeout; this token is only a backstop with a
        // margin, so the cancellation never depends on which of two equal timers fires first.
        using var limit = new CancellationTokenSource(ShutdownTimeout + ShutdownMargin);
        var started = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            await _app.StopAsync(limit.Token);
        }
        catch (Exception error) when (started.Elapsed >= ShutdownTimeout - ShutdownMargin && IsCancellation(error))
        {
            // An instance without a database cannot finish its drain within the limit (CTL-044). Decided by
            // measured elapsed time, not by a token state that a delayed timer callback may not have set yet.
            // A cancellation well before the limit, or any other failure, still surfaces.
        }

        await _app.DisposeAsync();
    }

    // The host reports the cancellations of several services together.
    private static bool IsCancellation(Exception error) => error is AggregateException several
        ? several.Flatten().InnerExceptions.All(inner => inner is OperationCanceledException)
        : error is OperationCanceledException;

    // The health checks tagged "ready", if the store registers any (HST-024); healthy at once otherwise.
    private static async Task WaitUntilReadyAsync(WebApplication app, ConformanceInstance instance, LogCapture log)
    {
        if (app.Services.GetService<HealthCheckService>() is not { } health)
        {
            return;
        }

        await Eventually.GetAsync(
            async () =>
            {
                var report = await health.CheckHealthAsync(
                    check => check.Tags.Contains("ready"), TestContext.Current.CancellationToken);
                return (report.Status, Log: report.Status == HealthStatus.Healthy ? string.Empty : log.ToString());
            },
            state => state.Status == HealthStatus.Healthy,
            $"instance '{instance.Name}' is ready");
    }
}
