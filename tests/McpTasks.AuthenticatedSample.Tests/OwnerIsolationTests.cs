using System.Text.Json;
using System.Text.Json.Nodes;
using McpTasks.AuthenticatedSample.Tests.Infrastructure;

namespace McpTasks.AuthenticatedSample.Tests;

/// <summary>Owner = (iss, sub) of the verified token (REF-021 to REF-023).</summary>
public abstract class OwnerIsolationTestsBase(SampleTarget target) : IDisposable
{
    private static readonly string[] ActiveStatuses = ["queued", "working"];

    private readonly McpHttp _client = new(target.BaseUri);

    public void Dispose()
    {
        _client.Dispose();
        GC.SuppressFinalize(this);
    }

    private static string NewUser(string prefix) => $"{prefix}-{Guid.NewGuid():N}";

    [Fact]
    [Trait("Req", "REF-021")]
    public async Task OwnerHeader_NamingOtherUser_IsNotHonoured()
    {
        var a = NewUser("a");
        var b = NewUser("b");
        var tokenA = target.Issuer.For(a);
        var tokenB = target.Issuer.For(b);
        var created = await _client.SleepAsync(60, tokenA, new Dictionary<string, string> { ["X-Sample-Owner"] = b });
        var id = created.TaskId!;

        try
        {
            Assert.NotNull(created.TaskId);
            Assert.NotNull((await _client.GetAsync(id, tokenA)).TaskStatus);
            var asB = await _client.GetAsync(id, tokenB);
            Assert.Equal(-32602, asB.ErrorCode);
        }
        finally
        {
            await _client.CancelAsync(id, tokenA);
        }
    }

    [Fact]
    [Trait("Req", "REF-021")]
    public async Task OwnerHeader_WithoutToken_Is401()
    {
        var reply = await _client.SleepAsync(1, token: null, new Dictionary<string, string> { ["X-Sample-Owner"] = "alice" });

        Assert.Equal(401, reply.Status);
        Assert.Null(reply.TaskId);
    }

    [Fact]
    [Trait("Req", "REF-021")]
    public async Task OwnerHeader_WithInvalidToken_Is401()
    {
        var reply = await _client.SleepAsync(
            1, target.Issuer.Variant("unknown-key", "x"), new Dictionary<string, string> { ["X-Sample-Owner"] = "alice" });

        Assert.Equal(401, reply.Status);
    }

    [Fact]
    [Trait("Req", "REF-022")]
    public async Task Get_OtherUsersTask_GivesSameNotFoundAsUnknownId()
    {
        var tokenA = target.Issuer.For(NewUser("a"));
        var tokenB = target.Issuer.For(NewUser("b"));
        var id = (await _client.SleepAsync(60, tokenA)).TaskId!;

        try
        {
            var unknownId = Guid.NewGuid().ToString("N");
            var other = await _client.GetAsync(id, tokenB);
            var unknown = await _client.GetAsync(unknownId, tokenB);

            Assert.Equal(-32602, unknown.ErrorCode);
            Assert.Equal(unknown.Status, other.Status);
            Assert.Equal(unknown.ErrorCode, other.ErrorCode);
            Assert.Equal(unknown.ErrorMessage!.Replace(unknownId, "<id>"), other.ErrorMessage!.Replace(id, "<id>"));
            Assert.NotNull((await _client.GetAsync(id, tokenA)).TaskStatus);
        }
        finally
        {
            await _client.CancelAsync(id, tokenA);
        }
    }

    [Fact]
    [Trait("Req", "REF-022")]
    public async Task Update_OtherUsersTask_GivesSameNotFoundAsUnknownId()
    {
        var tokenA = target.Issuer.For(NewUser("a"));
        var tokenB = target.Issuer.For(NewUser("b"));
        var id = (await _client.SleepAsync(60, tokenA)).TaskId!;

        try
        {
            var unknownId = Guid.NewGuid().ToString("N");
            var other = await Update(id, tokenB);
            var unknown = await Update(unknownId, tokenB);

            Assert.Equal(-32602, unknown.ErrorCode);
            Assert.Equal(unknown.Status, other.Status);
            Assert.Equal(unknown.ErrorCode, other.ErrorCode);
            Assert.Equal(unknown.ErrorMessage!.Replace(unknownId, "<id>"), other.ErrorMessage!.Replace(id, "<id>"));
        }
        finally
        {
            await _client.CancelAsync(id, tokenA);
        }
    }

    [Fact]
    [Trait("Req", "REF-022")]
    public async Task Cancel_ByOtherUser_IsNotFoundAndTaskKeepsRunning()
    {
        var tokenA = target.Issuer.For(NewUser("a"));
        var tokenB = target.Issuer.For(NewUser("b"));
        var id = (await _client.SleepAsync(60, tokenA)).TaskId!;

        try
        {
            var unknownId = Guid.NewGuid().ToString("N");
            var other = await _client.CancelAsync(id, tokenB);
            var unknown = await _client.CancelAsync(unknownId, tokenB);

            Assert.Equal(-32602, other.ErrorCode);
            Assert.Equal(unknown.ErrorMessage!.Replace(unknownId, "<id>"), other.ErrorMessage!.Replace(id, "<id>"));
            var still = await _client.GetAsync(id, tokenA);
            Assert.Contains(still.TaskStatus, ActiveStatuses);
        }
        finally
        {
            await _client.CancelAsync(id, tokenA);
        }
    }

    [Fact]
    [Trait("Req", "REF-022")]
    public async Task Cancel_ByOwner_EndsTaskCancelled()
    {
        var tokenA = target.Issuer.For(NewUser("a"));
        var id = (await _client.SleepAsync(60, tokenA)).TaskId!;

        var ack = await _client.CancelAsync(id, tokenA);

        Assert.Null(ack.ErrorCode);
        var done = await _client.WaitForStatusAsync(id, tokenA, "cancelled");
        Assert.Equal("cancelled", done.TaskStatus);
    }

    [Fact]
    [Trait("Req", "REF-022")]
    [Trait("Req", "REF-021")]
    public async Task SameUser_TwoDifferentTokens_SeeTheSameTasks()
    {
        var user = NewUser("same");
        var token1 = target.Issuer.For(user);
        var token2 = target.Issuer.For(user);
        Assert.NotEqual(token1, token2);
        var id1 = (await _client.SleepAsync(60, token1)).TaskId!;
        var id2 = (await _client.SleepAsync(60, token2)).TaskId!;

        try
        {
            Assert.NotNull((await _client.GetAsync(id1, token2)).TaskStatus);
            Assert.NotNull((await _client.GetAsync(id2, token1)).TaskStatus);
        }
        finally
        {
            await _client.CancelAsync(id1, token1);
            await _client.CancelAsync(id2, token1);
        }
    }

    [Fact]
    [Trait("Req", "REF-023")]
    [Trait("Req", "REF-021")]
    public async Task Whoami_AsTask_ReportsIssuerAndSubjectOnly()
    {
        var sub = NewUser("who");
        var token = target.Issuer.For(sub, new Dictionary<string, string> { ["scp"] = "read", ["email"] = "who@example.com" });
        var created = await _client.CallToolAsync("whoami", new JsonObject(), token);

        var done = await _client.WaitForStatusAsync(created.TaskId!, token, "completed", "failed");

        Assert.Equal("completed", done.TaskStatus);
        using var document = JsonDocument.Parse(done.ResultText!);
        var root = document.RootElement;
        Assert.Equal(["claimTypes", "iss", "sub"], root.EnumerateObject().Select(p => p.Name).Order().ToArray());
        Assert.Equal(target.Issuer.Authority, root.GetProperty("iss").GetString());
        Assert.Equal(sub, root.GetProperty("sub").GetString());
        Assert.Equal(["iss", "sub"], root.GetProperty("claimTypes").EnumerateArray().Select(e => e.GetString()).ToArray());
    }

    private Task<Reply> Update(string taskId, string token) =>
        _client.SendAsync(
            "tasks/update",
            taskId,
            new JsonObject
            {
                ["taskId"] = taskId,
                ["inputResponses"] = new JsonObject
                {
                    ["k"] = new JsonObject { ["action"] = "accept", ["content"] = new JsonObject { ["answer"] = "x" } },
                },
            },
            token);
}

/// <summary>The checks above against the child process of polling mode.</summary>
[Trait("Category", "AuthSample")]
public sealed class OwnerIsolationTests(AuthSampleHost host) : OwnerIsolationTestsBase(host.Target);
