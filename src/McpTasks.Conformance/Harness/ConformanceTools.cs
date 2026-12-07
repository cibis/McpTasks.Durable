using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace McpTasks.Conformance.Harness;

/// <summary>The tools the suite adds to every instance. Each takes a <c>key</c> that names the run.</summary>
internal sealed class ConformanceTools(ToolProbe probe, string instance)
{
    public const string Echo = "conformance_echo";
    public const string Block = "conformance_block";
    public const string Stubborn = "conformance_stubborn";
    public const string Fail = "conformance_fail";
    public const string ProtocolError = "conformance_protocol_error";
    public const string Ask = "conformance_ask";
    public const string AskTwice = "conformance_ask_twice";
    public const string Progress = "conformance_progress";
    public const string Large = "conformance_large";
    public const string LargeProtocolError = "conformance_large_protocol_error";
    public const string Sample = "conformance_sample";
    public const string Roots = "conformance_roots";

    /// <summary>What <see cref="Large"/> and <see cref="LargeProtocolError"/> repeat above the limit.</summary>
    public const char LargeFiller = 'x';

    public const string FailureDetail = "conformance-tool-secret-detail";
    public const string ProtocolErrorMessage = "The conformance tool rejects the call.";
    public const McpErrorCode ProtocolErrorCode = McpErrorCode.InvalidParams;

    public IEnumerable<McpServerTool> Create() =>
    [
        Tool(Echo, RunEcho),
        Tool(Block, RunBlockAsync),
        Tool(Stubborn, RunStubbornAsync),
        Tool(Fail, RunFail),
        Tool(ProtocolError, RunProtocolError),
        Tool(Ask, RunAskAsync),
        Tool(AskTwice, RunAskTwiceAsync),
        Tool(Progress, RunProgressAsync),
        Tool(Large, RunLarge),
        Tool(LargeProtocolError, RunLargeProtocolError),
        Tool(Sample, RunSampleAsync),
        Tool(Roots, RunRootsAsync),
    ];

    private static McpServerTool Tool(string name, Delegate method) =>
        McpServerTool.Create(method, new McpServerToolCreateOptions { Name = name });

    private string RunEcho(string key, CancellationToken cancellationToken)
    {
        var run = probe.Start(key, instance, cancellationToken);
        run.Exit();
        return $"echo:{key}";
    }

    private async Task<string> RunBlockAsync(string key, CancellationToken cancellationToken)
    {
        var run = probe.Start(key, instance, cancellationToken);
        try
        {
            await probe.Released(key).WaitAsync(cancellationToken);
            return $"released:{key}";
        }
        finally
        {
            run.Exit();
        }
    }

    // Ignores its token: it ends only when the test releases it.
    private async Task<string> RunStubbornAsync(string key, CancellationToken cancellationToken)
    {
        var run = probe.Start(key, instance, cancellationToken);
        try
        {
            await probe.Released(key);
            return $"released:{key}";
        }
        finally
        {
            run.Exit();
        }
    }

    private string RunFail(string key, CancellationToken cancellationToken)
    {
        probe.Start(key, instance, cancellationToken).Exit();
        throw new InvalidOperationException(FailureDetail);
    }

    private string RunProtocolError(string key, CancellationToken cancellationToken)
    {
        probe.Start(key, instance, cancellationToken).Exit();
        throw new McpProtocolException(ProtocolErrorMessage, ProtocolErrorCode);
    }

    // hold: wait for the test after the answer. passToken: false leaves the wait to the server alone.
    private async Task<string> RunAskAsync(
        McpServer server, string key, CancellationToken cancellationToken, bool hold = false, bool passToken = true)
    {
        var run = probe.Start(key, instance, cancellationToken);
        try
        {
            var answer = await AskForAsync(server, run, key, passToken ? cancellationToken : CancellationToken.None);
            if (hold)
            {
                await probe.Released(key).WaitAsync(cancellationToken);
            }

            return $"answer:{answer}";
        }
        finally
        {
            run.Exit();
        }
    }

    // Two input requests outstanding at the same time, named "<key>/first" and "<key>/second".
    private async Task<string> RunAskTwiceAsync(McpServer server, string key, CancellationToken cancellationToken)
    {
        var run = probe.Start(key, instance, cancellationToken);
        try
        {
            var first = AskForAsync(server, run, $"{key}/first", cancellationToken);
            var second = AskForAsync(server, run, $"{key}/second", cancellationToken);
            var answers = await Task.WhenAll(first, second);
            return $"answers:{answers[0]},{answers[1]}";
        }
        finally
        {
            run.Exit();
        }
    }

    private async Task<string> RunProgressAsync(
        string key, IProgress<ProgressNotificationValue> progress, CancellationToken cancellationToken)
    {
        var run = probe.Start(key, instance, cancellationToken);
        try
        {
            progress.Report(new ProgressNotificationValue { Progress = 1, Message = $"progress:{key}" });
            await probe.Released(key).WaitAsync(cancellationToken);
            return $"released:{key}";
        }
        finally
        {
            run.Exit();
        }
    }

    // Above the 1 MiB ceiling of a stored result (EXE-032).
    private string RunLarge(string key, CancellationToken cancellationToken)
    {
        probe.Start(key, instance, cancellationToken).Exit();
        return new string(LargeFiller, (1024 * 1024) + 1024);
    }

    // A JSON-RPC error whose object is above the same ceiling.
    private string RunLargeProtocolError(string key, CancellationToken cancellationToken)
    {
        probe.Start(key, instance, cancellationToken).Exit();
        throw new McpProtocolException(new string(LargeFiller, (1024 * 1024) + 1024), ProtocolErrorCode);
    }

    // MCP 2026-07-28 deprecates sampling and roots; McpTasks still has to check their answers (PRO-034).
#pragma warning disable MCP9005
    private async Task<string> RunSampleAsync(McpServer server, string key, CancellationToken cancellationToken)
    {
        var run = probe.Start(key, instance, cancellationToken);
        try
        {
            var request = new CreateMessageRequestParams
            {
                MaxTokens = 16,
                Messages = [new SamplingMessage { Role = Role.User, Content = [new TextContentBlock { Text = key }] }],
            };
            var result = await server.SampleAsync(request, cancellationToken);
            var answer = result.Content.OfType<TextContentBlock>().First().Text;
            run.Answered(answer);
            return $"sample:{answer}";
        }
        finally
        {
            run.Exit();
        }
    }

    private async Task<string> RunRootsAsync(McpServer server, string key, CancellationToken cancellationToken)
    {
        var run = probe.Start(key, instance, cancellationToken);
        try
        {
            var result = await server.RequestRootsAsync(new ListRootsRequestParams(), cancellationToken);
            var answer = result.Roots[0].Uri;
            run.Answered(answer);
            return $"root:{answer}";
        }
        finally
        {
            run.Exit();
        }
    }
#pragma warning restore MCP9005

    private static async Task<string> AskForAsync(
        McpServer server, ToolRun run, string name, CancellationToken cancellationToken)
    {
        var request = new ElicitRequestParams
        {
            Message = name,
            RequestedSchema = new ElicitRequestParams.RequestSchema
            {
                Properties = { ["value"] = new ElicitRequestParams.StringSchema() },
                Required = ["value"],
            },
        };

        var result = await server.ElicitAsync(request, cancellationToken);
        var answer = result.Action;
        if (result.Content is { } content && content.TryGetValue("value", out var value))
        {
            answer = value.GetString() ?? answer;
        }

        run.Answered(answer);
        return answer;
    }
}
