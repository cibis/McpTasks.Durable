using System.Text;
using System.Text.Json.Nodes;
using McpTasks.Durable.Hosting.Contracts;
using McpTasks.Durable.Storage.Contracts;
using McpTasks.Durable.Tests.Fakes;

namespace McpTasks.Durable.Tests.Protocol;

/// <summary>
/// Answers of <c>tasks/update</c> against the outstanding requests the statements give (PRO-034).
/// Every value a client sends here that could be repeated in a message starts with "zq7" or is
/// 987654.
/// </summary>
public sealed class AnswerValidationTests
{
    private const string Schema =
        """
        {"type":"object",
         "properties":{
           "name":{"type":"string","minLength":2,"maxLength":4},
           "mail":{"type":"string","format":"email"},
           "age":{"type":"integer","minimum":18,"maximum":99},
           "score":{"type":"number","minimum":0.5,"maximum":2.5},
           "agree":{"type":"boolean"},
           "color":{"type":"string","enum":["red","green"]},
           "size":{"type":"string","oneOf":[{"const":"s","title":"Small"},{"const":"l","title":"Large"}]},
           "tags":{"type":"array","minItems":1,"maxItems":2,"items":{"type":"string","enum":["a","b","c"]}},
           "days":{"type":"array","items":{"anyOf":[{"const":"mo","title":"Monday"},{"const":"tu","title":"Tuesday"}]}}
         },
         "required":["name","age"]}
        """;

    private static readonly string _form = Elicitation(
        $$"""{"mode":"form","message":"Who?","requestedSchema":{{Schema}}}""");

    private static readonly string _formWithoutMode = Elicitation(
        $$"""{"message":"Who?","requestedSchema":{{Schema}}}""");

    private static readonly string _formOfAnotherMode = Elicitation(
        $$"""{"mode":"other","message":"Who?","requestedSchema":{{Schema}}}""");

    private static readonly string _formWithNothingRequired = Elicitation(
        """{"mode":"form","message":"?","requestedSchema":{"type":"object","properties":{}}}""");

    private static readonly string _formWithoutSchema = Elicitation("""{"mode":"form","message":"?"}""");

    private static readonly string _url = Elicitation(
        """{"mode":"url","message":"Sign in","url":"https://example.com/in","elicitationId":"e1","requestedSchema":{"type":"object","properties":{"name":{"type":"string"}},"required":["name"]}}""");

    private const string Sampling =
        """{"method":"sampling/createMessage","params":{"messages":[{"role":"user","content":{"type":"text","text":"hi"}}],"maxTokens":10}}""";

    private const string Roots = """{"method":"roots/list","params":{}}""";

    private static string Elicitation(string parameters) =>
        $$"""{"method":"elicitation/create","params":{{parameters}}}""";

    /// <summary>An accepted answer to the form, valid except for what the test changes.</summary>
    private static string Accept(string property, string value)
    {
        var content = new JsonObject { ["name"] = "Ada", ["age"] = 30 };
        content[property] = JsonNode.Parse(value);
        return new JsonObject { ["action"] = "accept", ["content"] = content }.ToJsonString();
    }

    public static TheoryData<string, string> Fitting()
    {
        var data = new TheoryData<string, string>
        {
            { "form", """{"action":"accept","content":{"name":"Ada","age":30}}""" },
            { "form", """{"action":"decline"}""" },
            { "form", """{"action":"cancel"}""" },
            { "form", """{"action":"decline","content":null}""" },
            { "form", """{"action":"cancel","content":{}}""" },
            // The schema is kept only by an accepted answer.
            { "form", """{"action":"decline","content":{"age":"zq7text"}}""" },
            { "formWithoutMode", """{"action":"accept","content":{"name":"Ada","age":30}}""" },
            { "nothingRequired", """{"action":"accept"}""" },
            { "nothingRequired", """{"action":"accept","content":{}}""" },
            { "nothingRequired", """{"action":"accept","content":{"extra":["a","b"]}}""" },
            { "noSchema", """{"action":"accept","content":{}}""" },
            { "url", """{"action":"accept"}""" },
            { "url", """{"action":"accept","content":{}}""" },
            { "url", """{"action":"decline"}""" },
            { "form", Accept("name", "\"ab\"") },
            { "form", Accept("name", "\"abcd\"") },
            // Lengths count code points, not UTF-16 units.
            { "form", Accept("name", "\"\U0001F600\U0001F600\U0001F600\U0001F600\"") },
            { "form", Accept("mail", "\"not-an-address\"") },
            { "form", Accept("age", "18") },
            { "form", Accept("age", "99") },
            { "form", Accept("age", "30.0") },
            { "form", Accept("score", "0.5") },
            { "form", Accept("score", "2.5") },
            { "form", Accept("score", "2") },
            { "form", Accept("agree", "false") },
            { "form", Accept("color", "\"green\"") },
            { "form", Accept("size", "\"l\"") },
            { "form", Accept("tags", """["a"]""") },
            { "form", Accept("tags", """["b","c"]""") },
            { "form", Accept("days", """["mo","tu"]""") },
            { "form", Accept("days", "[]") },
            { "form", Accept("unlisted", "\"x\"") },
            { "form", Accept("unlisted", "1.5") },
            { "form", Accept("unlisted", "true") },
            { "form", Accept("unlisted", """["x"]""") },
            { "sampling", """{"role":"assistant","model":"m","content":{"type":"text","text":"yes"}}""" },
            { "sampling", """{"role":"user","model":"m","content":{"type":"text","text":"yes"},"stopReason":"endTurn"}""" },
            { "sampling", """{"role":"assistant","model":"m","content":[{"type":"text","text":"a"},{"type":"text","text":"b"}]}""" },
            { "sampling", """{"role":"assistant","model":"m","content":{"type":"image","data":"aGk=","mimeType":"image/png"}}""" },
            { "roots", """{"roots":[]}""" },
            { "roots", """{"roots":[{"uri":"file:///a"},{"uri":"file:///b","name":"b"}]}""" },
        };
        return data;
    }

    public static TheoryData<string, string> NotFitting()
    {
        var data = new TheoryData<string, string>();
        foreach (var kind in new[] { "form", "url", "sampling", "roots" })
        {
            foreach (var answer in new[] { "null", "\"zq7answer\"", "987654", "true", "[]" })
            {
                data.Add(kind, answer);
            }
        }

        data.Add("form", "{}");
        data.Add("form", """{"content":{"name":"Ada","age":30}}""");
        data.Add("form", """{"action":"zq7action"}""");
        data.Add("form", """{"action":987654}""");
        data.Add("form", """{"action":null}""");
        data.Add("url", """{"action":"zq7action"}""");
        data.Add("form", """{"action":"decline","content":"zq7content"}""");
        data.Add("form", """{"action":"cancel","content":["zq7content"]}""");
        data.Add("form", """{"action":"accept","content":987654}""");
        data.Add("url", """{"action":"accept","content":"zq7content"}""");

        // Readable as an ElicitResult.
        data.Add("form", """{"action":"decline","_meta":987654}""");

        // Required properties.
        data.Add("form", """{"action":"accept"}""");
        data.Add("form", """{"action":"accept","content":null}""");
        data.Add("form", """{"action":"accept","content":{}}""");
        data.Add("form", """{"action":"accept","content":{"name":"zq7"}}""");
        data.Add("formWithoutMode", """{"action":"accept","content":{"age":30}}""");
        data.Add("formOfAnotherMode", """{"action":"accept","content":{"age":30}}""");

        // Kinds of values, listed in the schema or not.
        data.Add("form", Accept("unlisted", """{"a":"zq7inner"}"""));
        data.Add("form", Accept("unlisted", "null"));
        data.Add("form", Accept("unlisted", "[987654]"));
        data.Add("form", Accept("unlisted", """["zq7a",true]"""));
        data.Add("nothingRequired", """{"action":"accept","content":{"extra":{"a":"zq7inner"}}}""");

        // Types.
        data.Add("form", Accept("name", "987654"));
        data.Add("form", Accept("name", "null"));
        data.Add("form", Accept("age", "\"zq7age\""));
        data.Add("form", Accept("age", "30.5"));
        data.Add("form", Accept("score", "\"zq7score\""));
        data.Add("form", Accept("agree", "\"zq7true\""));
        data.Add("form", Accept("agree", "987654"));
        data.Add("form", Accept("tags", "\"a\""));
        data.Add("form", Accept("color", "true"));

        // Limits.
        data.Add("form", Accept("name", "\"a\""));
        data.Add("form", Accept("name", "\"zq7ab\""));
        data.Add("form", Accept("name", "\"\U0001F600\""));
        data.Add("form", Accept("name", "\"\U0001F600\U0001F600\U0001F600\U0001F600\U0001F600\""));
        data.Add("form", Accept("age", "17"));
        data.Add("form", Accept("age", "987654"));
        data.Add("form", Accept("score", "0.4"));
        data.Add("form", Accept("score", "2.6"));
        data.Add("form", Accept("tags", "[]"));
        data.Add("form", Accept("tags", """["a","b","c"]"""));

        // Choices.
        data.Add("form", Accept("color", "\"zq7blue\""));
        data.Add("form", Accept("size", "\"zq7m\""));
        data.Add("form", Accept("size", "\"Large\""));
        data.Add("form", Accept("tags", """["zq7d"]"""));
        data.Add("form", Accept("days", """["mo","zq7we"]"""));

        // Sampling.
        data.Add("sampling", "{}");
        data.Add("sampling", """{"model":"m","content":{"type":"text","text":"x"}}""");
        data.Add("sampling", """{"role":"zq7system","model":"m","content":{"type":"text","text":"x"}}""");
        data.Add("sampling", """{"role":"assistant","content":{"type":"text","text":"x"}}""");
        data.Add("sampling", """{"role":"assistant","model":987654,"content":{"type":"text","text":"x"}}""");
        data.Add("sampling", """{"role":"assistant","model":"m"}""");
        data.Add("sampling", """{"role":"assistant","model":"m","content":null}""");
        data.Add("sampling", """{"role":"assistant","model":"m","content":"zq7content"}""");
        data.Add("sampling", """{"role":"assistant","model":"m","content":{"text":"zq7text"}}""");
        data.Add("sampling", """{"role":"assistant","model":"m","content":{"type":"zq7type"}}""");
        data.Add("sampling", """{"role":"assistant","model":"m","content":["zq7content"]}""");
        data.Add("sampling", """{"role":"assistant","model":"m","content":{"type":"text","text":"x"},"stopReason":987654}""");
        data.Add("sampling", """{"action":"decline"}""");

        // Roots.
        data.Add("roots", "{}");
        data.Add("roots", """{"roots":null}""");
        data.Add("roots", """{"roots":{"uri":"file:///zq7"}}""");
        data.Add("roots", """{"roots":["zq7root"]}""");
        data.Add("roots", """{"roots":[{}]}""");
        data.Add("roots", """{"roots":[{"uri":987654}]}""");
        data.Add("roots", """{"roots":[{"uri":"file:///a"},{"name":"zq7name"}]}""");
        data.Add("roots", """{"roots":[{"uri":"file:///a","name":987654}]}""");
        return data;
    }

    private static string RequestOf(string kind) => kind switch
    {
        "form" => _form,
        "formWithoutMode" => _formWithoutMode,
        "formOfAnotherMode" => _formOfAnotherMode,
        "nothingRequired" => _formWithNothingRequired,
        "noSchema" => _formWithoutSchema,
        "url" => _url,
        "sampling" => Sampling,
        "roots" => Roots,
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    /// <summary>The statements give these as the outstanding requests of every task.</summary>
    private static void Outstanding(ProtocolHarness harness, params (Guid Id, string Request)[] requests) =>
        harness.Statements.OnReadOutstandingInputRequests = _ =>
            [.. requests.Select(r => new OutstandingInputRequest(r.Id, Encoding.UTF8.GetBytes(r.Request)))];

    private static void AssertRejected(McpReply reply, Guid requestId)
    {
        Assert.Equal(-32602, reply.Code);
        var prefix = $"Invalid answer to input request '{requestId:N}': ";
        Assert.StartsWith(prefix, reply.Message, StringComparison.Ordinal);
        var fault = reply.Message[prefix.Length..];
        Assert.NotEmpty(fault);
        Assert.DoesNotContain("zq7", fault, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("987654", fault, StringComparison.Ordinal);
        Assert.Null(reply.Data);
    }

    private static void AssertNothingWrittenOrDelivered(ProtocolHarness harness)
    {
        Assert.Empty(harness.Log.Of(Calls.WriteAnswer));
        Assert.Empty(harness.Log.Of(Calls.TryDeliverAnswer));
    }

    [Theory]
    [Trait("Req", "PRO-034")]
    [MemberData(nameof(Fitting))]
    public async Task Answer_ThatFitsItsRequest_IsWritten(string kind, string answer)
    {
        await using var harness = new ProtocolHarness();
        var taskId = Guid.NewGuid();
        var requestId = Guid.NewGuid();
        Snapshots.PutWaiting(harness, taskId, requestId);
        Outstanding(harness, (requestId, RequestOf(kind)));

        var reply = await harness.UpdateAsync(
            taskId.ToString("N"), new JsonObject { [requestId.ToString("N")] = JsonNode.Parse(answer) });

        _ = reply.Success;
        Assert.Equal(requestId, Assert.Single(harness.Log.Of(Calls.WriteAnswer)).Argument<Guid>(1));
        Assert.Equal(requestId, Assert.Single(harness.Log.Of(Calls.TryDeliverAnswer)).Argument<Guid>(1));
    }

    [Theory]
    [Trait("Req", "PRO-034")]
    [MemberData(nameof(NotFitting))]
    public async Task Answer_ThatDoesNotFitItsRequest_IsRejectedAndNotWritten(string kind, string answer)
    {
        await using var harness = new ProtocolHarness();
        var taskId = Guid.NewGuid();
        var requestId = Guid.NewGuid();
        Snapshots.PutWaiting(harness, taskId, requestId);
        Outstanding(harness, (requestId, RequestOf(kind)));

        var reply = await harness.UpdateAsync(
            taskId.ToString("N"), new JsonObject { [requestId.ToString("N")] = JsonNode.Parse(answer) });

        AssertRejected(reply, requestId);
        AssertNothingWrittenOrDelivered(harness);
    }

    [Theory]
    [Trait("Req", "PRO-034")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Update_OneOfSeveralAnswersDoesNotFit_WritesAndDeliversNone(bool badFirst)
    {
        await using var harness = new ProtocolHarness();
        var taskId = Guid.NewGuid();
        var good = Guid.NewGuid();
        var bad = Guid.NewGuid();
        Snapshots.PutWaiting(harness, taskId, good, bad);
        Outstanding(harness, (good, Roots), (bad, Roots));
        var answers = new JsonObject();
        foreach (var id in badFirst ? new[] { bad, good } : [good, bad])
        {
            answers[id.ToString("N")] = JsonNode.Parse(id == good ? """{"roots":[]}""" : """{"roots":987654}""");
        }

        answers[Guid.NewGuid().ToString("N")] = new JsonObject { ["roots"] = new JsonArray() };

        var reply = await harness.UpdateAsync(taskId.ToString("N"), answers);

        AssertRejected(reply, bad);
        AssertNothingWrittenOrDelivered(harness);
    }

    [Theory]
    [Trait("Req", "PRO-034")]
    [InlineData("Working")]
    [InlineData("InputRequired")]
    public async Task Update_RequestsToCheck_AreReadFromTheStatementsForTheOwner(string status)
    {
        await using var harness = new ProtocolHarness();
        var taskId = Guid.NewGuid();
        var requestId = Guid.NewGuid();
        // The reader's snapshot shows no request.
        Snapshots.Put(harness, taskId, Enum.Parse<ActiveTaskStatus>(status));
        Outstanding(harness, (requestId, Roots));

        var reply = await harness.UpdateAsync(
            taskId.ToString("N"), new JsonObject { [requestId.ToString("N")] = new JsonObject() });

        AssertRejected(reply, requestId);
        AssertNothingWrittenOrDelivered(harness);
        var read = Assert.Single(harness.Log.Of(Calls.ReadOutstandingInputRequests));
        Assert.Equal(ConnectionPlane.Data, read.Argument<FakeDbConnection>(0).Plane);
        Assert.Equal(taskId, read.Argument<Guid>(1));
        Assert.Equal(FakeOwnerResolver.Default.Issuer, read.Argument<string>(2));
        Assert.Equal(FakeOwnerResolver.Default.Subject, read.Argument<string>(3));
    }

    [Fact]
    [Trait("Req", "PRO-034")]
    [Trait("Req", "PRO-032")]
    public async Task Update_AnswerToAnAnsweredRequest_IsNotCheckedAndStillHandedOn()
    {
        await using var harness = new ProtocolHarness();
        var taskId = Guid.NewGuid();
        var answered = Guid.NewGuid();
        // The reader still shows the request; the statements no longer do.
        Snapshots.PutWaiting(harness, taskId, answered);
        harness.Provider.OnWriteAnswer = _ => AnswerWriteOutcome.AlreadyAnswered;

        var reply = await harness.UpdateAsync(
            taskId.ToString("N"), new JsonObject { [answered.ToString("N")] = 987654 });

        _ = reply.Success;
        Assert.Equal(answered, Assert.Single(harness.Log.Of(Calls.WriteAnswer)).Argument<Guid>(1));
        Assert.Equal(answered, Assert.Single(harness.Log.Of(Calls.TryDeliverAnswer)).Argument<Guid>(1));
    }

    [Theory]
    [Trait("Req", "PRO-034")]
    [Trait("Req", "PRO-032")]
    [InlineData("987654")]
    [InlineData("""{"zq7":true}""")]
    [InlineData("null")]
    public async Task Update_AnswerUnderAKeyThatIsNotOutstanding_IsAcknowledgedAndTheOthersWritten(string answer)
    {
        await using var harness = new ProtocolHarness();
        var taskId = Guid.NewGuid();
        var requestId = Guid.NewGuid();
        var unknown = Guid.NewGuid();
        Snapshots.PutWaiting(harness, taskId, requestId);
        Outstanding(harness, (requestId, Roots));
        harness.Provider.OnWriteAnswer = id =>
            id == requestId ? AnswerWriteOutcome.Written : AnswerWriteOutcome.TaskNotActive;

        var reply = await harness.UpdateAsync(
            taskId.ToString("N"),
            new JsonObject
            {
                [unknown.ToString("N")] = JsonNode.Parse(answer),
                ["not-a-request"] = JsonNode.Parse(answer),
                [requestId.ToString("N")] = new JsonObject { ["roots"] = new JsonArray() },
            });

        _ = reply.Success;
        Assert.Contains(harness.Log.Of(Calls.WriteAnswer), c => c.Argument<Guid>(1) == requestId);
        Assert.Equal(requestId, Assert.Single(harness.Log.Of(Calls.TryDeliverAnswer)).Argument<Guid>(1));
        if (answer == "null")
        {
            // A null for a key that is not outstanding is skipped.
            Assert.Single(harness.Log.Of(Calls.WriteAnswer));
        }
    }

    [Fact]
    [Trait("Req", "PRO-034")]
    [Trait("Req", "PRO-030")]
    public async Task Update_FinishedTask_IsAcknowledgedWithoutReadingTheRequests()
    {
        await using var harness = new ProtocolHarness();
        var taskId = Guid.NewGuid();
        var requestId = Guid.NewGuid();
        Snapshots.PutFinished(harness, taskId, TaskTerminalStatus.Cancelled);
        Outstanding(harness, (requestId, Roots));
        harness.Provider.OnWriteAnswer = _ => AnswerWriteOutcome.TaskNotActive;

        var reply = await harness.UpdateAsync(
            taskId.ToString("N"), new JsonObject { [requestId.ToString("N")] = 987654 });

        _ = reply.Success;
        Assert.Empty(harness.Log.Of(Calls.ReadOutstandingInputRequests));
        Assert.Empty(harness.Log.Of(Calls.TryDeliverAnswer));
    }

    [Fact]
    [Trait("Req", "PRO-034")]
    [Trait("Req", "PRO-030")]
    public async Task Update_TaskOfAnotherOwner_IsUnknownWithoutReadingTheRequests()
    {
        await using var harness = new ProtocolHarness();
        var taskId = Guid.NewGuid();
        var requestId = Guid.NewGuid();
        Snapshots.PutWaiting(harness, taskId, requestId);
        Outstanding(harness, (requestId, Roots));
        harness.Owners.OnResolve = _ => new("https://issuer.example", "mallory");

        var reply = await harness.UpdateAsync(
            taskId.ToString("N"), new JsonObject { [requestId.ToString("N")] = 987654 });

        Assert.Equal(-32602, reply.Code);
        Assert.Equal($"Unknown task: '{taskId:N}'", reply.Message);
        Assert.Empty(harness.Log.Of(Calls.ReadOutstandingInputRequests));
        AssertNothingWrittenOrDelivered(harness);
    }
}
