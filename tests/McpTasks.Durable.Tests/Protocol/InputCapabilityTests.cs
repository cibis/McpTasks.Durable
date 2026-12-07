using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using McpTasks.Durable.Execution.Contracts;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace McpTasks.Durable.Tests.Protocol;

#pragma warning disable MCP9005 // Sampling and roots are deprecated in the SDK and still part of PRO-058.

/// <summary>Input requests need a capability the client declared on the call (PRO-058).</summary>
public sealed class InputCapabilityTests
{
    private static readonly Dictionary<string, string> _answers = new()
    {
        ["form"] = """{"action":"accept"}""",
        ["no mode"] = """{"action":"accept"}""",
        ["url"] = """{"action":"accept"}""",
        ["sampling"] = """{"role":"assistant","model":"m","content":{"type":"text","text":"hi"}}""",
        ["sampling with tools"] = """{"role":"assistant","model":"m","content":{"type":"text","text":"hi"}}""",
        ["sampling with tool choice"] = """{"role":"assistant","model":"m","content":{"type":"text","text":"hi"}}""",
        ["roots"] = """{"roots":[]}""",
    };

    /// <summary>The request metadata of a call that declares tasks and these capabilities only.</summary>
    private static JsonObject MetaDeclaring(string capabilities)
    {
        var declared = JsonNode.Parse(capabilities)!.AsObject();
        declared["extensions"] = new JsonObject { [McpTestConnection.TasksExtension] = new JsonObject() };
        var meta = McpTestConnection.Meta();
        meta[MetaKeys.ClientCapabilities] = declared;
        return meta;
    }

    private static async Task AskAsync(McpServer server, string kind, CancellationToken cancellationToken)
    {
        switch (kind)
        {
            case "form":
                _ = await server.ElicitAsync(
                    new ElicitRequestParams { Mode = "form", Message = "Name?", RequestedSchema = new() },
                    cancellationToken);
                break;
            case "no mode":
                // The SDK refuses a null mode, so a request without one is one that never sets it.
                _ = await server.ElicitAsync(
                    new ElicitRequestParams { Message = "Name?", RequestedSchema = new() },
                    cancellationToken);
                break;
            case "url":
                _ = await server.ElicitAsync(
                    new ElicitRequestParams
                    {
                        Mode = "url",
                        Message = "Sign in",
                        Url = "https://example.test/sign-in",
                        ElicitationId = "sign-in",
                    },
                    cancellationToken);
                break;
            case "roots":
                _ = await server.RequestRootsAsync(new ListRootsRequestParams(), cancellationToken);
                break;
            case "another method":
                _ = await server.SendRequestAsync(
                    new JsonRpcRequest { Method = "custom/ask", Params = new JsonObject() }, cancellationToken);
                break;
            default:
                var request = new CreateMessageRequestParams
                {
                    Messages =
                    [
                        new SamplingMessage { Role = Role.User, Content = [new TextContentBlock { Text = "?" }] },
                    ],
                    MaxTokens = 10,
                };
                if (kind == "sampling with tools")
                {
                    request.Tools =
                    [
                        new Tool
                        {
                            Name = "lookup",
                            InputSchema = JsonDocument.Parse("""{"type":"object"}""").RootElement,
                        },
                    ];
                }
                else if (kind == "sampling with tool choice")
                {
                    request.ToolChoice = new ToolChoice { Mode = "auto" };
                }

                _ = await server.SampleAsync(request, cancellationToken);
                break;
        }
    }

    private static ToolBody Asking(string kind) => async (server, _, _, cancellationToken) =>
    {
        try
        {
            await AskAsync(server, kind, cancellationToken);
            return ProtocolHarness.TextResult("answered");
        }
        catch (InvalidOperationException)
        {
            return ProtocolHarness.TextResult("refused");
        }
    };

    private static RecordingInput Answering(string kind) => new()
    {
        OnRequest = (_, _) => Task.FromResult<ReadOnlyMemory<byte>?>(
            Encoding.UTF8.GetBytes(_answers.GetValueOrDefault(kind, "{}"))),
    };

    private static JsonObject Payload(ToolOutcome outcome) =>
        JsonNode.Parse(Encoding.UTF8.GetString(outcome.Payload.Span))!.AsObject();

    private static string TextOf(ToolOutcome outcome) =>
        Payload(outcome)["content"]![0]!["text"]!.GetValue<string>();

    [Theory]
    [Trait("Req", "PRO-058")]
    [Trait("Req", "PRO-054")]
    // Elicitation: an empty object declares the form mode only.
    [InlineData("form", """{"elicitation":{}}""")]
    [InlineData("no mode", """{"elicitation":{}}""")]
    [InlineData("form", """{"elicitation":{"form":{}}}""")]
    [InlineData("no mode", """{"elicitation":{"form":{}}}""")]
    [InlineData("url", """{"elicitation":{"url":{}}}""")]
    [InlineData("form", """{"elicitation":{"form":{},"url":{}}}""")]
    [InlineData("url", """{"elicitation":{"form":{},"url":{}}}""")]
    [InlineData("sampling", """{"sampling":{}}""")]
    [InlineData("sampling", """{"sampling":{"tools":{}}}""")]
    [InlineData("sampling with tools", """{"sampling":{"tools":{}}}""")]
    [InlineData("sampling with tool choice", """{"sampling":{"tools":{}}}""")]
    [InlineData("roots", """{"roots":{}}""")]
    public async Task Input_WithTheDeclaredCapability_IsPassedOn(string kind, string capabilities)
    {
        await using var harness = new ProtocolHarness();
        var claimed = await harness.AdmitAsync(meta: MetaDeclaring(capabilities));
        harness.Tool = Asking(kind);
        var input = Answering(kind);

        var outcome = await harness.InvokeAsync(claimed, input);

        Assert.Equal("answered", TextOf(outcome));
        Assert.Single(input.Requests);
    }

    [Theory]
    [Trait("Req", "PRO-058")]
    [InlineData("form", "{}")]
    [InlineData("no mode", "{}")]
    [InlineData("url", "{}")]
    [InlineData("form", """{"sampling":{},"roots":{}}""")]
    [InlineData("url", """{"elicitation":{}}""")]
    [InlineData("url", """{"elicitation":{"form":{}}}""")]
    [InlineData("form", """{"elicitation":{"url":{}}}""")]
    [InlineData("no mode", """{"elicitation":{"url":{}}}""")]
    [InlineData("sampling", "{}")]
    [InlineData("sampling", """{"elicitation":{},"roots":{}}""")]
    [InlineData("sampling with tools", "{}")]
    [InlineData("sampling with tools", """{"sampling":{}}""")]
    [InlineData("sampling with tool choice", """{"sampling":{}}""")]
    [InlineData("roots", "{}")]
    [InlineData("roots", """{"elicitation":{},"sampling":{"tools":{}}}""")]
    [InlineData("another method", """{"elicitation":{"form":{},"url":{}},"sampling":{"tools":{}},"roots":{}}""")]
    public async Task Input_WithoutTheDeclaredCapability_ThrowsAndStoresNothing(string kind, string capabilities)
    {
        await using var harness = new ProtocolHarness();
        var claimed = await harness.AdmitAsync(meta: MetaDeclaring(capabilities));
        harness.Tool = Asking(kind);
        var input = Answering(kind);

        var outcome = await harness.InvokeAsync(claimed, input);

        Assert.Equal("refused", TextOf(outcome));
        Assert.Empty(input.Requests);
    }

    [Theory]
    [Trait("Req", "PRO-058")]
    [InlineData("form")]
    [InlineData("url")]
    [InlineData("sampling")]
    [InlineData("roots")]
    public async Task Input_RefusedAndNotCaught_EndsAsAnErrorResult(string kind)
    {
        await using var harness = new ProtocolHarness();
        var claimed = await harness.AdmitAsync(meta: MetaDeclaring("{}"));
        harness.Tool = async (server, _, _, cancellationToken) =>
        {
            await AskAsync(server, kind, cancellationToken);
            return ProtocolHarness.TextResult("answered");
        };
        var input = Answering(kind);

        var outcome = await harness.InvokeAsync(claimed, input);

        Assert.False(outcome.Failed);
        Assert.True(Payload(outcome)["isError"]!.GetValue<bool>());
        Assert.Empty(input.Requests);
    }

    [Theory]
    [Trait("Req", "PRO-058")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Input_CapabilitiesDeclaredOnTasksUpdate_ChangeNothing(bool duringTheRun)
    {
        await using var harness = new ProtocolHarness();
        var claimed = await harness.AdmitAsync(meta: MetaDeclaring("{}"));

        // The harness's tasks/update declares form elicitation, sampling and roots.
        async Task UpdateAsync() => _ = (await harness.UpdateAsync(
            claimed.TaskId.ToString("N"), new JsonObject())).Success;

        var asking = Asking("form");
        harness.Tool = async (server, context, progress, cancellationToken) =>
        {
            if (duringTheRun)
            {
                await UpdateAsync();
            }

            return await asking(server, context, progress, cancellationToken);
        };
        if (!duringTheRun)
        {
            await UpdateAsync();
        }

        var input = Answering("form");

        var outcome = await harness.InvokeAsync(claimed, input);

        Assert.Equal("refused", TextOf(outcome));
        Assert.Empty(input.Requests);
    }

    [Theory]
    [Trait("Req", "PRO-058")]
    [InlineData("{}", false, false, false)]
    [InlineData("""{"elicitation":{"url":{}}}""", true, false, false)]
    [InlineData("""{"sampling":{}}""", false, true, false)]
    [InlineData("""{"roots":{}}""", false, false, true)]
    public async Task Replay_ClientCapabilities_AreThoseDeclaredOnTheCall(
        string capabilities, bool elicitation, bool sampling, bool roots)
    {
        await using var harness = new ProtocolHarness();
        var claimed = await harness.AdmitAsync(meta: MetaDeclaring(capabilities));
        (bool, bool, bool)? seen = null;
        harness.Tool = (server, _, _, _) =>
        {
            var declared = server.ClientCapabilities;
            seen = (declared?.Elicitation is not null, declared?.Sampling is not null, declared?.Roots is not null);
            return Task.FromResult(ProtocolHarness.TextResult("ok"));
        };

        _ = await harness.InvokeAsync(claimed);

        Assert.Equal((elicitation, sampling, roots), seen);
    }
}
