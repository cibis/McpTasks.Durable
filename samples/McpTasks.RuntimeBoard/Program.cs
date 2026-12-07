using McpTasks.RuntimeBoard;

// Local dev tool (REF-014): no authentication, no TLS, bound to 127.0.0.1 unless told otherwise
// (the container binds 0.0.0.0 inside; Compose publishes it on 127.0.0.1 only).

// MCPTASKS_BOARD_PROVIDER: "postgresql" (default when unset) or "sqlserver" (REF-034).
var provider = Environment.GetEnvironmentVariable("MCPTASKS_BOARD_PROVIDER")?.Trim().ToLowerInvariant();
IBoardQueries queries = provider switch
{
    null or "" or "postgresql" => new PostgresQueries(),
    "sqlserver" => new SqlServerQueries(),
    _ => throw new InvalidOperationException("MCPTASKS_BOARD_PROVIDER must be postgresql or sqlserver."),
};

var connectionString = Environment.GetEnvironmentVariable("MCPTASKS_BOARD_CONNECTION");
if (string.IsNullOrWhiteSpace(connectionString))
{
    throw new InvalidOperationException("MCPTASKS_BOARD_CONNECTION must hold a connection string of a read-only login.");
}

var port = Environment.GetEnvironmentVariable("MCPTASKS_BOARD_PORT") is { Length: > 0 } p ? p : "18090";
var bind = Environment.GetEnvironmentVariable("MCPTASKS_BOARD_BIND") is { Length: > 0 } b ? b : "127.0.0.1";

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseUrls($"http://{bind}:{port}");
builder.Services.AddSingleton(queries);
builder.Services.AddSingleton(sp => new Board(sp.GetRequiredService<IBoardQueries>(), connectionString,
    sp.GetRequiredService<ILogger<Board>>()));
builder.Services.AddHostedService(sp => sp.GetRequiredService<Board>());

var app = builder.Build();

app.UseDefaultFiles();
app.UseStaticFiles();

app.MapGet("/health", () => Results.Text("Healthy"));
app.MapGet("/api/snapshot", (Board board) => Results.Text(board.SnapshotJson(), "application/json"));
app.MapGet("/api/events", async (Board board, HttpContext context) =>
{
    context.Response.Headers.ContentType = "text/event-stream";
    context.Response.Headers.CacheControl = "no-cache";
    var reader = board.Subscribe();
    try
    {
        await foreach (var message in reader.ReadAllAsync(context.RequestAborted))
        {
            await context.Response.WriteAsync(message, context.RequestAborted);
            await context.Response.Body.FlushAsync(context.RequestAborted);
        }
    }
    catch (OperationCanceledException)
    {
        // The browser went away.
    }
    finally
    {
        board.Unsubscribe(reader);
    }
});

await app.RunAsync();
