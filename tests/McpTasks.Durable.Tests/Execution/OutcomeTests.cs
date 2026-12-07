using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using McpTasks.Durable.Execution.Contracts;
using McpTasks.Durable.Hosting.Contracts;
using McpTasks.Durable.Storage.Contracts;
using Microsoft.Extensions.Logging;

namespace McpTasks.Durable.Tests.Execution;

public sealed class OutcomeTests
{
    private const int _mebibyte = 1024 * 1024;

    /// <summary>Repeated through every oversized payload, so that any part of it can be recognised.</summary>
    private const string _marker = "qj7v";

    [Theory]
    [Trait("Req", "EXE-031")]
    [InlineData("""{"content":[]}""")]
    [InlineData("""{"content":[],"isError":true}""")]
    public async Task ToolReturns_AResult_MovesAsCompletedWithThoseBytes(string json)
    {
        await using var harness = new ExecutionHarness();
        var result = System.Text.Encoding.UTF8.GetBytes(json);
        var run = await harness.StartRunningAsync();

        run.Return(result);
        var move = await harness.MoveOfAsync(run.Task.TaskId);

        Assert.Equal(TaskTerminalStatus.Completed, move.Status);
        Assert.Equal(TaskTerminalReason.None, move.Reason);
        Assert.NotNull(move.Result);
        Assert.Equal(result, move.Result.Value.ToArray());
    }

    [Fact]
    [Trait("Req", "EXE-031")]
    public async Task ToolEnds_InAJsonRpcError_MovesAsFailedToolErrorWithTheErrorBytes()
    {
        await using var harness = new ExecutionHarness();
        var error = """{"code":-32602,"message":"bad"}"""u8.ToArray();
        var run = await harness.StartRunningAsync();

        run.Return(new ToolOutcome(error, Failed: true));
        var move = await harness.MoveOfAsync(run.Task.TaskId);

        Assert.Equal(TaskTerminalStatus.Failed, move.Status);
        Assert.Equal(TaskTerminalReason.ToolError, move.Reason);
        Assert.NotNull(move.Result);
        Assert.Equal(error, move.Result.Value.ToArray());
    }

    [Theory]
    [Trait("Req", "EXE-031")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Invoker_Throws_MovesAsFailedToolErrorWithNoResult(bool beforeItsFirstAwait)
    {
        await using var harness = new ExecutionHarness();
        if (beforeItsFirstAwait)
        {
            harness.Invoker.OnInvoke = static _ => throw new InvalidDataException("broken");
        }

        var task = harness.Start();
        var run = await harness.RunOfAsync(task.TaskId);
        run.Throw(new InvalidDataException("broken"));
        var move = await harness.MoveOfAsync(task.TaskId);

        Assert.Equal(TaskTerminalStatus.Failed, move.Status);
        Assert.Equal(TaskTerminalReason.ToolError, move.Reason);
        Assert.Null(move.Result);
    }

    [Fact]
    [Trait("Req", "EXE-031")]
    public async Task Invoker_ThrowsCancellationWhileItsTokenIsNotCancelled_MovesAsFailedToolError()
    {
        await using var harness = new ExecutionHarness();
        var run = await harness.StartRunningAsync();

        run.Throw(new OperationCanceledException("a timeout of the tool's own"));
        var move = await harness.MoveOfAsync(run.Task.TaskId);

        Assert.Equal(TaskTerminalStatus.Failed, move.Status);
        Assert.Equal(TaskTerminalReason.ToolError, move.Reason);
        Assert.Null(move.Result);
    }

    [Fact]
    [Trait("Req", "EXE-031")]
    public async Task Invoker_Throws_StatusMessageCarriesNoExceptionDetails()
    {
        await using var harness = new ExecutionHarness();
        var run = await harness.StartRunningAsync();

        run.Throw(new InvalidDataException(
            "Password=hunter2 refused", new FormatException("inner-secret")));
        var move = await harness.MoveOfAsync(run.Task.TaskId);

        var messages = harness.Statements.StatusWrites.Select(w => w.StatusMessage)
            .Append(move.StatusMessage)
            .OfType<string>();
        Assert.All(messages, message =>
        {
            Assert.DoesNotContain("hunter2", message, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("inner-secret", message, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("InvalidData", message, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("FormatException", message, StringComparison.OrdinalIgnoreCase);
        });
    }

    [Theory]
    [Trait("Req", "EXE-031")]
    [InlineData("result")]
    [InlineData("error")]
    [InlineData("throws")]
    [InlineData("cancellation")]
    public async Task Invoker_EndsAfterItsTokenWasCancelled_NothingIsMoved(string ending)
    {
        await using var harness = new ExecutionHarness();
        var run = await harness.StartRunningAsync();
        harness.Registry.Cancel(run.Task.TaskId);

        switch (ending)
        {
            case "result":
                run.Return("done"u8.ToArray());
                break;
            case "error":
                run.Return(new ToolOutcome("error"u8.ToArray(), Failed: true));
                break;
            case "throws":
                run.Throw(new InvalidDataException("broken"));
                break;
            default:
                run.Throw(new OperationCanceledException(run.Token));
                break;
        }

        await harness.EndedAsync(run.Task.TaskId);

        Assert.Empty(harness.Moves);
    }

    [Fact]
    [Trait("Req", "EXE-032")]
    [Trait("Req", "STO-035")]
    public async Task Result_ExactlyOneMebibyte_MovesAsCompletedWithAllOfIt()
    {
        await using var harness = new ExecutionHarness();

        var move = await EndAsync(harness, new ToolOutcome(ExecutionHarness.Bytes(_mebibyte)));

        Assert.Equal(TaskTerminalStatus.Completed, move.Status);
        Assert.Equal(_mebibyte, move.Result?.Length);
    }

    [Fact]
    [Trait("Req", "EXE-032")]
    [Trait("Req", "STO-035")]
    public async Task Result_OneByteOverOneMebibyte_CompletesWithAToolErrorThatNamesTheLimit()
    {
        await using var harness = new ExecutionHarness();
        var payload = ToolResultOf(_mebibyte + 1, isError: false);

        var move = await EndAsync(harness, new ToolOutcome(payload));

        AssertReplaced(move, payload, _mebibyte);
    }

    [Fact]
    [Trait("Req", "EXE-032")]
    [Trait("Req", "STO-035")]
    public async Task Result_OverOneMebibyteWithALargerOption_IsStillNotStored()
    {
        await using var harness = new ExecutionHarness(o => o.MaxResultBytes = 4 * _mebibyte);
        var payload = ToolResultOf(_mebibyte + 1, isError: false);

        var move = await EndAsync(harness, new ToolOutcome(payload));

        AssertReplaced(move, payload, _mebibyte);
    }

    [Fact]
    [Trait("Req", "EXE-032")]
    public async Task Result_ExactlyTheLoweredLimit_IsStored()
    {
        await using var harness = new ExecutionHarness(o => o.MaxResultBytes = 100);

        var move = await EndAsync(harness, new ToolOutcome(ExecutionHarness.Bytes(100)));

        Assert.Equal(TaskTerminalStatus.Completed, move.Status);
        Assert.Equal(100, move.Result?.Length);
    }

    [Theory]
    [Trait("Req", "EXE-032")]
    [Trait("Req", "STO-035")]
    [InlineData(100, 101, false)]
    [InlineData(100, 101, true)]
    // The replacement is longer than this limit and is stored all the same.
    [InlineData(1, 200, false)]
    [InlineData(2000, 2001, true)]
    public async Task Result_OverTheLoweredLimit_CompletesWithAToolErrorThatNamesThatLimit(
        int limit, int length, bool isError)
    {
        await using var harness = new ExecutionHarness(o => o.MaxResultBytes = limit);
        var payload = ToolResultOf(length, isError);

        var move = await EndAsync(harness, new ToolOutcome(payload));

        AssertReplaced(move, payload, limit);
    }

    [Theory]
    [Trait("Req", "EXE-032")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Result_OverTheLimit_LogsOneWarningAndNothingOfTheResult(bool isError)
    {
        await using var harness = new ExecutionHarness(o => o.MaxResultBytes = 1000);
        var task = new ClaimedTask(StorageIds.NewTaskId(), "request"u8.ToArray(), "big-report-tool", "1");
        harness.Executor.Start(task);
        var run = await harness.RunOfAsync(task.TaskId);

        run.Return(new ToolOutcome(ToolResultOf(1234, isError)));
        await harness.MoveOfAsync(task.TaskId);

        var warning = Assert.Single(
            harness.Logs.Entries,
            e => e.Level == LogLevel.Warning && e.Message.Contains("big-report-tool", StringComparison.Ordinal));
        Assert.True(
            warning.Message.Contains(task.TaskId.ToString("N"), StringComparison.OrdinalIgnoreCase)
                || warning.Message.Contains(task.TaskId.ToString("D"), StringComparison.OrdinalIgnoreCase),
            warning.Message);
        var numbers = WithoutDigitGroups(warning.Message
            .Replace(task.TaskId.ToString("D"), string.Empty, StringComparison.OrdinalIgnoreCase)
            .Replace(task.TaskId.ToString("N"), string.Empty, StringComparison.OrdinalIgnoreCase));
        Assert.Matches(@"(?<!\d)1234(?!\d)", numbers);
        Assert.Matches(@"(?<!\d)1000(?!\d)", numbers);
        Assert.All(harness.Logs.Entries, entry =>
        {
            Assert.DoesNotContain(_marker, entry.Message, StringComparison.Ordinal);
            Assert.DoesNotContain(_marker, entry.Exception?.ToString() ?? string.Empty, StringComparison.Ordinal);
        });
    }

    [Theory]
    [Trait("Req", "EXE-032")]
    [Trait("Req", "EXE-035")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Result_OverTheLimit_IsCountedAndGivenToTheCallbackAsCompleted(bool isError)
    {
        await using var harness = new ExecutionHarness(o => o.MaxResultBytes = 100);

        await EndAsync(harness, new ToolOutcome(ToolResultOf(101, isError)));
        await harness.WaitForAsync(() => harness.Callback.Contexts.Count == 1, "the terminal callback");

        Assert.Equal((TaskTerminalStatus.Completed, TaskTerminalReason.None), Assert.Single(harness.Metrics.Terminals));
        var context = Assert.Single(harness.Callback.Contexts);
        Assert.Equal(TaskTerminalStatus.Completed, context.Status);
        Assert.Equal(TaskTerminalReason.None, context.Reason);
    }

    [Fact]
    [Trait("Req", "EXE-032")]
    public async Task ErrorObject_ExactlyTheLimit_IsStored()
    {
        await using var harness = new ExecutionHarness(o => o.MaxResultBytes = 100);

        var move = await EndAsync(harness, new ToolOutcome(ExecutionHarness.Bytes(100), Failed: true));

        Assert.Equal(TaskTerminalStatus.Failed, move.Status);
        Assert.Equal(100, move.Result?.Length);
    }

    [Theory]
    [Trait("Req", "EXE-032")]
    [Trait("Req", "STO-035")]
    [InlineData(100, 101)]
    [InlineData(4 * _mebibyte, _mebibyte + 1)]
    public async Task ErrorObject_OverTheLimit_IsDropped(int option, int length)
    {
        await using var harness = new ExecutionHarness(o => o.MaxResultBytes = option);

        var move = await EndAsync(harness, new ToolOutcome(ExecutionHarness.Bytes(length), Failed: true));

        Assert.Equal(TaskTerminalStatus.Failed, move.Status);
        Assert.Equal(TaskTerminalReason.ToolError, move.Reason);
        Assert.Null(move.Result);
    }

    private static async Task<MoveRequest> EndAsync(
        ExecutionHarness harness,
        ToolOutcome outcome)
    {
        var run = await harness.StartRunningAsync();
        run.Return(outcome);
        return await harness.MoveOfAsync(run.Task.TaskId);
    }

    /// <summary>A tool result of exactly this many bytes where the length allows its frame.</summary>
    private static byte[] ToolResultOf(int length, bool isError)
    {
        var head = "{\"content\":[{\"type\":\"text\",\"text\":\"";
        var tail = "\"}]" + (isError ? ",\"isError\":true" : string.Empty) + "}";
        var filler = Math.Max(_marker.Length, length - head.Length - tail.Length);
        var text = string.Concat(Enumerable.Repeat(_marker, (filler / _marker.Length) + 1))[..filler];
        var framed = head + text + tail;

        // Under the frame's own length only the length counts: Execution does not read the payload.
        return System.Text.Encoding.UTF8.GetBytes(
            framed.Length == length ? framed : string.Concat(Enumerable.Repeat(_marker, (length / _marker.Length) + 1))[..length]);
    }

    private static string WithoutDigitGroups(string text) =>
        Regex.Replace(text, "(?<=\\d)[,_   ](?=\\d{3}(?!\\d))", string.Empty);

    private static void AssertReplaced(MoveRequest move, byte[] payload, int limit)
    {
        Assert.Equal(TaskTerminalStatus.Completed, move.Status);
        Assert.Equal(TaskTerminalReason.None, move.Reason);
        Assert.Null(move.StatusMessage);
        Assert.NotNull(move.Result);
        var stored = move.Result.Value.ToArray();
        Assert.NotEqual(payload, stored);
        var json = System.Text.Encoding.UTF8.GetString(stored);
        Assert.DoesNotContain(_marker, json, StringComparison.Ordinal);
        var result = JsonNode.Parse(json)!.AsObject();
        Assert.Equal("complete", result["resultType"]!.GetValue<string>());
        Assert.True(result["isError"]!.GetValue<bool>());
        var content = Assert.Single(result["content"]!.AsArray())!;
        Assert.Equal("text", content["type"]!.GetValue<string>());
        var text = content["text"]!.GetValue<string>();
        Assert.Contains("link", text, StringComparison.OrdinalIgnoreCase);
        Assert.Matches($@"(?<!\d){limit}(?!\d)", WithoutDigitGroups(text));
    }
}
