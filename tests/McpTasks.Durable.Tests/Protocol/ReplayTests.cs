using System.Security.Claims;
using System.Text;
using System.Text.Json.Nodes;
using McpTasks.Durable.Execution.Contracts;
using McpTasks.Durable.Tests.Fakes;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace McpTasks.Durable.Tests.Protocol;

#pragma warning disable MCP9005 // Sampling and roots are deprecated in the SDK and still part of PRO-054.
#pragma warning disable MCPEXP002 // The alternate-result filters are experimental in the SDK.
public sealed class ReplayTests
{
    private static JsonObject Payload(ToolOutcome outcome) =>
        JsonNode.Parse(Encoding.UTF8.GetString(outcome.Payload.Span))!.AsObject();

    private static string TextOf(ToolOutcome outcome) =>
        Payload(outcome)["content"]![0]!["text"]!.GetValue<string>();

    private static ReadOnlyMemory<byte>? Json(string json) => Encoding.UTF8.GetBytes(json);

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static Task WaitAsync(Task task) =>
        task.WaitAsync(ProtocolHarness.RealLimit, TestContext.Current.CancellationToken);

    private static ElicitRequestParams Question() =>
        new() { Message = "Name?", RequestedSchema = new() };

    [Fact]
    [Trait("Req", "PRO-050")]
    public async Task Replay_WhenNewCallsWouldBeRefused_RunsTheToolAndCreatesNoTask()
    {
        await using var harness = new ProtocolHarness();
        var claimed = await harness.AdmitAsync();
        harness.State.Fence();
        harness.Statements.OnCountQueued = (_, _) => 100;
        harness.Statistics.Set(100_000, 900);
        var counted = harness.Log.Count(Calls.CountQueued);
        var resolved = harness.Log.Count(Calls.ResolveOwner);

        var outcome = await harness.InvokeAsync(claimed);

        Assert.False(outcome.Failed);
        Assert.Equal("done", TextOf(outcome));
        Assert.Equal(1, harness.ToolRuns);
        Assert.Single(harness.Enqueued);
        Assert.Equal(counted, harness.Log.Count(Calls.CountQueued));
        Assert.Equal(resolved, harness.Log.Count(Calls.ResolveOwner));
        Assert.Empty(harness.Metrics.Rejections);
    }

    [Fact]
    [Trait("Req", "PRO-050")]
    public async Task Replay_MetadataCopiedByAClient_IsStillAdmittedAsANewCall()
    {
        await using var harness = new ProtocolHarness();
        var claimed = await harness.AdmitAsync();
        JsonObject? replayed = null;
        harness.Tool = (_, context, _, _) =>
        {
            replayed = (JsonObject?)context.Params!.Meta?.DeepClone();
            return Task.FromResult(ProtocolHarness.TextResult("ok"));
        };
        _ = await harness.InvokeAsync(claimed);
        var meta = McpTestConnection.Meta();
        foreach (var (key, value) in replayed ?? [])
        {
            meta[key] ??= value?.DeepClone();
        }

        var reply = await harness.CallToolAsync(meta: meta);

        Assert.Equal("task", reply.Success["resultType"]!.GetValue<string>());
        Assert.Equal(2, harness.Enqueued.Count);
        Assert.Equal(1, harness.ToolRuns);
    }

    [Fact]
    [Trait("Req", "PRO-051")]
    public async Task Replay_User_HasOnlyTheOwnersIssuerAndSubject()
    {
        await using var harness = new ProtocolHarness();
        harness.Owners.OnResolve = _ => new("https://tenant.example", "carol");
        var original = new ClaimsPrincipal(new ClaimsIdentity(
            [
                new Claim("iss", "https://original.example"),
                new Claim("sub", "someone"),
                new Claim("email", "someone@example.com"),
                new Claim(ClaimTypes.Role, "admin"),
            ],
            "test"));
        var claimed = await harness.AdmitAsync(user: original);
        ClaimsPrincipal? seen = null;
        harness.Tool = (_, context, _, _) =>
        {
            seen = context.User;
            return Task.FromResult(ProtocolHarness.TextResult("ok"));
        };

        _ = await harness.InvokeAsync(claimed);

        Assert.NotNull(seen);
        Assert.True(seen.Identity!.IsAuthenticated);
        Assert.Equal(
            [("iss", "https://tenant.example"), ("sub", "carol")],
            seen.Claims.Select(c => (c.Type, c.Value)).Order());
    }

    [Theory]
    [Trait("Req", "PRO-052")]
    [Trait("Req", "PRO-056")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Invoker_ToolResult_IsASuccessfulOutcomeAsPlainJson(bool isError)
    {
        await using var harness = new ProtocolHarness();
        var claimed = await harness.AdmitAsync();
        harness.Tool = (_, _, _, _) => Task.FromResult(ProtocolHarness.TextResult("answer", isError));

        var outcome = await harness.InvokeAsync(claimed);

        Assert.False(outcome.Failed);
        Assert.Equal("answer", TextOf(outcome));
        Assert.Equal(isError, Payload(outcome)["isError"]?.GetValue<bool>() ?? false);
    }

    [Fact]
    [Trait("Req", "PRO-052")]
    public async Task Invoker_OrdinaryToolException_IsAnErrorResult()
    {
        await using var harness = new ProtocolHarness();
        var claimed = await harness.AdmitAsync();
        harness.Tool = (_, _, _, _) => throw new InvalidOperationException("boom");

        var outcome = await harness.InvokeAsync(claimed);

        Assert.False(outcome.Failed);
        Assert.True(Payload(outcome)["isError"]!.GetValue<bool>());
    }

    [Fact]
    [Trait("Req", "PRO-052")]
    [Trait("Req", "PRO-056")]
    public async Task Invoker_JsonRpcError_IsAFailedOutcomeWithTheErrorObject()
    {
        await using var harness = new ProtocolHarness();
        var claimed = await harness.AdmitAsync();
        harness.Tool = (_, _, _, _) => throw new McpProtocolException("No stock", McpErrorCode.InvalidParams);

        var outcome = await harness.InvokeAsync(claimed);

        Assert.True(outcome.Failed);
        var error = Payload(outcome);
        Assert.Equal(-32602, error["code"]!.GetValue<int>());
        Assert.Equal("No stock", error["message"]!.GetValue<string>());
    }

    [Fact]
    [Trait("Req", "PRO-052")]
    public async Task Invoker_HostFilterAnswersTheCall_ReturnsItsResult()
    {
        await using var harness = new ProtocolHarness(
            afterProtocol: builder => builder.WithRequestFilters(filters => filters.AddCallToolFilter(
                _ => (_, _) => ValueTask.FromResult(ProtocolHarness.TextResult("from the filter")))));
        var claimed = await harness.AdmitAsync();

        var outcome = await harness.InvokeAsync(claimed);

        Assert.False(outcome.Failed);
        Assert.Equal("from the filter", TextOf(outcome));
        Assert.Equal(0, harness.ToolRuns);
    }

    [Fact]
    [Trait("Req", "PRO-052")]
    public async Task Invoker_HostFilterAnswersWithAnError_IsAFailedOutcome()
    {
        await using var harness = new ProtocolHarness(
            afterProtocol: builder => builder.WithRequestFilters(filters => filters.AddCallToolFilter(
                _ => (_, _) => throw new McpProtocolException("Not allowed", McpErrorCode.InvalidRequest))));
        var claimed = await harness.AdmitAsync();

        var outcome = await harness.InvokeAsync(claimed);

        Assert.True(outcome.Failed);
        Assert.Equal("Not allowed", Payload(outcome)["message"]!.GetValue<string>());
    }

    [Fact]
    [Trait("Req", "PRO-052")]
    public async Task Invoker_UnreadableRequest_Throws()
    {
        await using var harness = new ProtocolHarness();
        var claimed = await harness.AdmitAsync();

        await Assert.ThrowsAnyAsync<Exception>(
            () => harness.InvokeAsync(claimed with { Request = new byte[] { 1, 2, 3, 4 } }));

        Assert.Equal(0, harness.ToolRuns);
    }

    [Fact]
    [Trait("Req", "PRO-052")]
    [Trait("Req", "PRO-009")]
    public async Task Invoker_RequestOfAnotherKeyRing_Throws()
    {
        await using var first = new ProtocolHarness();
        await using var second = new ProtocolHarness();
        var claimed = await first.AdmitAsync();

        await Assert.ThrowsAnyAsync<Exception>(() => second.InvokeAsync(claimed));

        Assert.Equal(0, second.ToolRuns);
    }

    [Fact]
    [Trait("Req", "PRO-052")]
    public async Task Invoker_ToolCancelsItselfWithoutTheInvokersToken_IsAnErrorResult()
    {
        await using var harness = new ProtocolHarness();
        var claimed = await harness.AdmitAsync();
        harness.Tool = (_, _, _, _) => throw new OperationCanceledException();
        using var invoker = new CancellationTokenSource();

        var outcome = await harness.InvokeAsync(claimed, invokerToken: invoker.Token);

        Assert.False(outcome.Failed);
        Assert.True(Payload(outcome)["isError"]!.GetValue<bool>());
        Assert.Equal(1, harness.ToolRuns);
    }

    [Fact]
    [Trait("Req", "PRO-052")]
    public async Task Invoker_HostFilterCancelsWithoutTheInvokersToken_IsAnErrorResult()
    {
        // Added to the end of the list, so after the library's filters.
        await using var harness = new ProtocolHarness(
            services: services => services.PostConfigure<McpServerOptions>(
                options => options.Filters.Request.CallToolWithAlternateFilters.Add(
                    (_, _, _) => throw new OperationCanceledException())));
        var claimed = await harness.AdmitAsync();
        using var invoker = new CancellationTokenSource();

        var outcome = await harness.InvokeAsync(claimed, invokerToken: invoker.Token);

        Assert.False(outcome.Failed);
        Assert.True(Payload(outcome)["isError"]!.GetValue<bool>());
        Assert.Equal(0, harness.ToolRuns);
    }

    [Fact]
    [Trait("Req", "PRO-052")]
    [Trait("Req", "PRO-053")]
    public async Task Invoker_CancelledWhileAToolIgnoresIt_EndsOnlyAfterTheTool()
    {
        await using var harness = new ProtocolHarness();
        var claimed = await harness.AdmitAsync();
        using var cancel = new CancellationTokenSource();
        var started = Signal();
        var cancelled = Signal();
        var release = Signal();
        harness.Tool = async (_, _, _, cancellationToken) =>
        {
            await using var registration = cancellationToken.Register(() => cancelled.TrySetResult());
            started.SetResult();
            await release.Task;
            return ProtocolHarness.TextResult("late");
        };
        var run = harness.InvokeAsync(claimed, invokerToken: cancel.Token);
        await WaitAsync(started.Task);

        await cancel.CancelAsync();

        await WaitAsync(cancelled.Task);
        await Task.Delay(200, TestContext.Current.CancellationToken);
        Assert.False(run.IsCompleted);
        release.SetResult();
        try
        {
            _ = await run;
        }
        catch (OperationCanceledException)
        {
            // Once the token is cancelled the invoker may return or throw.
        }
    }

    [Fact]
    [Trait("Req", "PRO-053")]
    public async Task Invoker_TokenCancelled_CancelsTheToolsToken()
    {
        await using var harness = new ProtocolHarness();
        var claimed = await harness.AdmitAsync();
        using var cancel = new CancellationTokenSource();
        var started = Signal();
        var toolCancelled = false;
        harness.Tool = async (_, _, _, cancellationToken) =>
        {
            started.SetResult();
            try
            {
                await Task.Delay(ProtocolHarness.RealLimit, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                toolCancelled = true;
                throw;
            }

            return ProtocolHarness.TextResult("not cancelled");
        };
        var run = harness.InvokeAsync(claimed, invokerToken: cancel.Token);
        await WaitAsync(started.Task);

        await cancel.CancelAsync();
        try
        {
            await WaitAsync(run);
        }
        catch (OperationCanceledException)
        {
            // Once the token is cancelled the invoker may return or throw.
        }

        Assert.True(run.IsCompleted);
        Assert.True(toolCancelled);
    }

    [Fact]
    [Trait("Req", "PRO-054")]
    [Trait("Req", "PRO-056")]
    public async Task Input_Elicitation_IsPassedOnceAsPlainJsonAndItsAnswerReachesTheTool()
    {
        await using var harness = new ProtocolHarness();
        var claimed = await harness.AdmitAsync();
        harness.Tool = async (server, _, _, cancellationToken) =>
        {
            var answer = await server.ElicitAsync(Question(), cancellationToken);
            return ProtocolHarness.TextResult($"{answer.Action}:{answer.Content?["name"].GetString()}");
        };
        var input = new RecordingInput
        {
            OnRequest = (_, _) => Task.FromResult(Json("""{"action":"accept","content":{"name":"Ada"}}""")),
        };

        var outcome = await harness.InvokeAsync(claimed, input);

        Assert.Equal("accept:Ada", TextOf(outcome));
        var request = Assert.Single(input.Requests);
        Assert.NotEqual(Guid.Empty, request.Id);
        var json = JsonNode.Parse(Encoding.UTF8.GetString(request.Request))!;
        Assert.Equal("elicitation/create", json["method"]!.GetValue<string>());
        Assert.Equal("Name?", json["params"]!["message"]!.GetValue<string>());
    }

    [Fact]
    [Trait("Req", "PRO-054")]
    public async Task Input_TwoRequests_HaveTheirOwnIds()
    {
        await using var harness = new ProtocolHarness();
        var claimed = await harness.AdmitAsync();
        harness.Tool = async (server, _, _, cancellationToken) =>
        {
            _ = await server.ElicitAsync(Question(), cancellationToken);
            _ = await server.ElicitAsync(Question(), cancellationToken);
            return ProtocolHarness.TextResult("ok");
        };
        var input = new RecordingInput
        {
            OnRequest = (_, _) => Task.FromResult(Json("""{"action":"decline"}""")),
        };

        _ = await harness.InvokeAsync(claimed, input);

        Assert.Equal(2, input.Requests.Count);
        Assert.NotEqual(input.Requests[0].Id, input.Requests[1].Id);
    }

    [Theory]
    [Trait("Req", "PRO-054")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Input_ElicitationWithoutAnAnswer_ReturnsCancel(bool fails)
    {
        await using var harness = new ProtocolHarness();
        var claimed = await harness.AdmitAsync();
        harness.Tool = async (server, _, _, cancellationToken) =>
        {
            var answer = await server.ElicitAsync(Question(), cancellationToken);
            return ProtocolHarness.TextResult(answer.Action);
        };
        var input = new RecordingInput();
        if (fails)
        {
            input.OnRequest = (_, _) => Task.FromException<ReadOnlyMemory<byte>?>(new FakeDbException());
        }

        var outcome = await harness.InvokeAsync(claimed, input);

        Assert.Equal("cancel", TextOf(outcome));
        Assert.Single(input.Requests);
    }

    [Fact]
    [Trait("Req", "PRO-054")]
    public async Task Input_Sampling_IsAnswered()
    {
        await using var harness = new ProtocolHarness();
        var claimed = await harness.AdmitAsync();
        harness.Tool = async (server, _, _, cancellationToken) =>
        {
            var sample = await server.SampleAsync(Sampling(), cancellationToken);
            return ProtocolHarness.TextResult(sample.Model);
        };
        var input = new RecordingInput
        {
            OnRequest = (_, _) => Task.FromResult(Json(
                """{"role":"assistant","model":"model-x","content":{"type":"text","text":"hi"}}""")),
        };

        var outcome = await harness.InvokeAsync(claimed, input);

        Assert.Equal("model-x", TextOf(outcome));
        var json = JsonNode.Parse(Encoding.UTF8.GetString(Assert.Single(input.Requests).Request))!;
        Assert.Equal("sampling/createMessage", json["method"]!.GetValue<string>());
    }

    [Theory]
    [Trait("Req", "PRO-054")]
    [InlineData("sampling", false)]
    [InlineData("sampling", true)]
    [InlineData("roots", false)]
    [InlineData("roots", true)]
    public async Task Input_SamplingOrRootsWithoutAnAnswer_Throws(string kind, bool fails)
    {
        await using var harness = new ProtocolHarness();
        var claimed = await harness.AdmitAsync();
        harness.Tool = async (server, _, _, cancellationToken) =>
        {
            try
            {
                if (kind == "roots")
                {
                    _ = await server.RequestRootsAsync(new ListRootsRequestParams(), cancellationToken);
                }
                else
                {
                    _ = await server.SampleAsync(Sampling(), cancellationToken);
                }
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                return ProtocolHarness.TextResult("threw");
            }

            return ProtocolHarness.TextResult("returned");
        };
        var input = new RecordingInput();
        if (fails)
        {
            input.OnRequest = (_, _) => Task.FromException<ReadOnlyMemory<byte>?>(new FakeDbException());
        }

        var outcome = await harness.InvokeAsync(claimed, input);

        Assert.Equal("threw", TextOf(outcome));
        Assert.Single(input.Requests);
    }

    [Fact]
    [Trait("Req", "PRO-054")]
    public async Task Input_WaitCancelledByTheTool_EndsAsCancelled()
    {
        await using var harness = new ProtocolHarness();
        var claimed = await harness.AdmitAsync();
        using var wait = new CancellationTokenSource();
        var asked = Signal();
        var never = new TaskCompletionSource<ReadOnlyMemory<byte>?>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Tool = async (server, _, _, _) =>
        {
            try
            {
                var answer = await server.ElicitAsync(Question(), wait.Token);
                return ProtocolHarness.TextResult(answer.Action);
            }
            catch (OperationCanceledException)
            {
                return ProtocolHarness.TextResult("cancelled");
            }
        };
        var input = new RecordingInput
        {
            // As Execution does: the caller's token stops the caller waiting.
            OnRequest = (_, cancellationToken) =>
            {
                asked.TrySetResult();
                return never.Task.WaitAsync(cancellationToken);
            },
        };
        var run = harness.InvokeAsync(claimed, input);
        await WaitAsync(asked.Task);

        await wait.CancelAsync();
        await WaitAsync(run);

        Assert.Equal("cancelled", TextOf(await run));
        never.TrySetResult(null);
    }

    [Fact]
    [Trait("Req", "PRO-055")]
    public async Task Progress_WithAMessage_IsReportedAsAStatusMessage()
    {
        await using var harness = new ProtocolHarness();
        var claimed = await harness.AdmitAsync();
        var status = new RecordingProgress();
        harness.Tool = async (_, _, progress, _) =>
        {
            progress.Report(new ProgressNotificationValue { Progress = 1 });
            progress.Report(new ProgressNotificationValue { Progress = 2, Message = "Half done" });
            await ProtocolHarness.UntilAsync(() => status.Messages.Count > 0, "the status message");
            return ProtocolHarness.TextResult("ok");
        };

        _ = await harness.InvokeAsync(claimed, status: status);

        Assert.Equal(["Half done"], status.Messages);
    }

    [Fact]
    [Trait("Req", "PRO-057")]
    public async Task Replay_ToolAddedToSessionOptions_IsNotRunnable()
    {
        await using var harness = new ProtocolHarness();
        var claimed = await harness.AdmitAsync();
        var session = harness.Services
            .GetRequiredService<Microsoft.Extensions.Options.IOptionsFactory<McpServerOptions>>()
            .Create(Microsoft.Extensions.Options.Options.DefaultName);
        session.ToolCollection!.Remove(session.ToolCollection[ProtocolHarness.ToolName]);

        var outcome = await harness.InvokeAsync(claimed);

        Assert.Equal("done", TextOf(outcome));
    }

    private static CreateMessageRequestParams Sampling() => new()
    {
        Messages = [new SamplingMessage { Role = Role.User, Content = [new TextContentBlock { Text = "?" }] }],
        MaxTokens = 10,
    };
}
