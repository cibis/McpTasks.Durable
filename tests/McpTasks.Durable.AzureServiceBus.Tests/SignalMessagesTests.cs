using Azure.Messaging.ServiceBus;
using McpTasks.Durable.Hosting.Contracts;

namespace McpTasks.Durable.AzureServiceBus.Tests;

/// <summary>SBR-006 and SBR-017: the message formats of the broker (unit tests, no Azure).</summary>
public sealed class SignalMessagesTests
{
    private static readonly TimeSpan _ttl = TimeSpan.FromMinutes(10);
    private static readonly DateTimeOffset _expires = new(2026, 12, 19, 10, 30, 15, 123, TimeSpan.FromHours(2));

    private static ServiceBusReceivedMessage Received(IDictionary<string, object> properties, string subject = "Signals") =>
        ServiceBusModelFactory.ServiceBusReceivedMessage(
            body: BinaryData.Empty, messageId: "m", subject: subject, properties: properties);

    private static ServiceBusReceivedMessage Received(ServiceBusMessage message) =>
        Received(message.ApplicationProperties.ToDictionary(p => p.Key, p => p.Value), message.Subject);

    private static ServiceBusReceivedMessage LeaderReceived(string entries) =>
        Received(new Dictionary<string, object> { [SignalMessages.SignalsProperty] = entries });

    private static string Entries(ServiceBusMessage message) =>
        (string)message.ApplicationProperties[SignalMessages.SignalsProperty];

    // SBR-017: encode

    [Fact]
    [Trait("Req", "SBR-017")]
    public void ToLeaderMessages_NoSignals_GivesNoMessages()
    {
        Assert.Empty(SignalMessages.ToLeaderMessages([], _ttl));
    }

    [Fact]
    [Trait("Req", "SBR-017")]
    [Trait("Req", "SBR-006")]
    [Trait("Req", "SBR-010")]
    public void ToLeaderMessages_OneSignal_HasTheLeaderSessionSubjectTtlEmptyBodyAndOnlyTheSignalsProperty()
    {
        var signal = new McpTaskSignal(McpTaskSignalKind.TaskQueued, Guid.NewGuid(), null, "tool", _expires);

        var message = Assert.Single(SignalMessages.ToLeaderMessages([signal], _ttl));

        Assert.Equal("leader", message.SessionId);
        Assert.Equal("Signals", message.Subject);
        Assert.Equal(_ttl, message.TimeToLive);
        Assert.True(message.Body.ToMemory().IsEmpty);
        var property = Assert.Single(message.ApplicationProperties);
        Assert.Equal("mcptasks.signals", property.Key);
        Assert.IsType<string>(property.Value);
    }

    [Fact]
    [Trait("Req", "SBR-017")]
    public void ToLeaderMessages_FullEntry_HasFiveFieldsSeparatedByPipe()
    {
        var taskId = Guid.NewGuid();
        var requestId = Guid.NewGuid();
        var signal = new McpTaskSignal(McpTaskSignalKind.TaskQueued, taskId, requestId, "my tool", _expires);

        var message = Assert.Single(SignalMessages.ToLeaderMessages([signal], _ttl));

        Assert.Equal($"TaskQueued|{taskId:D}|{requestId:D}|my%20tool|{_expires:O}", Entries(message));
    }

    [Fact]
    [Trait("Req", "SBR-017")]
    public void ToLeaderMessages_AbsentOptionalFields_AreEmptyFields()
    {
        var taskId = Guid.NewGuid();
        var signal = new McpTaskSignal(McpTaskSignalKind.InstanceRegistered, taskId);

        var message = Assert.Single(SignalMessages.ToLeaderMessages([signal], _ttl));

        Assert.Equal($"InstanceRegistered|{taskId:D}|||", Entries(message));
    }

    [Fact]
    [Trait("Req", "SBR-017")]
    public void ToLeaderMessages_SeveralSignals_AreJoinedByLineFeedInOrder()
    {
        var a = new McpTaskSignal(McpTaskSignalKind.TaskQueued, Guid.NewGuid(), null, "a", _expires);
        var b = new McpTaskSignal(McpTaskSignalKind.InstanceRegistered, Guid.NewGuid());
        var c = new McpTaskSignal(McpTaskSignalKind.Ended, Guid.NewGuid());

        var message = Assert.Single(SignalMessages.ToLeaderMessages([a, b, c], _ttl));

        var lines = Entries(message).Split('\n');
        Assert.Equal(3, lines.Length);
        Assert.StartsWith("TaskQueued|" + a.TaskId.ToString("D"), lines[0]);
        Assert.StartsWith("InstanceRegistered|" + b.TaskId.ToString("D"), lines[1]);
        Assert.StartsWith("Ended|" + c.TaskId.ToString("D"), lines[2]);
        Assert.All(lines, l => Assert.Equal(5, l.Split('|').Length));
    }

    [Fact]
    [Trait("Req", "SBR-017")]
    public void ToLeaderMessages_HundredNormalSignals_AreOneMessage()
    {
        var signals = Enumerable.Range(0, 100)
            .Select(i => new McpTaskSignal(McpTaskSignalKind.TaskQueued, Guid.NewGuid(), null, "tool-" + i, _expires))
            .ToArray();

        var message = Assert.Single(SignalMessages.ToLeaderMessages(signals, _ttl));

        Assert.Equal(100, Entries(message).Split('\n').Length);
    }

    [Fact]
    [Trait("Req", "SBR-017")]
    public void ToLeaderMessages_ListOverTheSizeLimit_IsSplitInOrderAndNoSignalIsSplitOrLost()
    {
        var signals = Enumerable.Range(0, 400)
            .Select(i => new McpTaskSignal(
                McpTaskSignalKind.TaskQueued, Guid.NewGuid(), Guid.NewGuid(), new string('x', 80) + i, _expires))
            .ToArray();

        var messages = SignalMessages.ToLeaderMessages(signals, _ttl);

        Assert.True(messages.Count > 1);
        Assert.All(messages, m =>
        {
            Assert.InRange(Entries(m).Length, 1, SignalMessages.MaxMessageChars);
            Assert.Equal("leader", m.SessionId);
        });
        var decoded = messages.SelectMany(m => SignalMessages.ToSignals(Received(m))!).ToArray();
        Assert.Equal(signals, decoded);
    }

    [Fact]
    [Trait("Req", "SBR-017")]
    public void ToLeaderMessages_SingleHugeEntry_IsNeverSplit()
    {
        var huge = new McpTaskSignal(McpTaskSignalKind.TaskQueued, Guid.NewGuid(), null, new string('y', 40_000), _expires);
        var small = new McpTaskSignal(McpTaskSignalKind.Ended, Guid.NewGuid());

        var messages = SignalMessages.ToLeaderMessages([small, huge, small], _ttl);

        var decoded = messages.SelectMany(m => SignalMessages.ToSignals(Received(m))!).ToArray();
        Assert.Equal([small, huge, small], decoded);
    }

    // SBR-017: decode

    [Theory]
    [InlineData(McpTaskSignalKind.Cancelled)]
    [InlineData(McpTaskSignalKind.Answered)]
    [InlineData(McpTaskSignalKind.Ended)]
    [InlineData(McpTaskSignalKind.InstanceRegistered)]
    [InlineData(McpTaskSignalKind.TaskQueued)]
    [Trait("Req", "SBR-017")]
    public void RoundTrip_EveryKindWithAllFields_GivesTheSignalBack(McpTaskSignalKind kind)
    {
        var signal = new McpTaskSignal(kind, Guid.NewGuid(), Guid.NewGuid(), "tool", _expires);

        var message = Assert.Single(SignalMessages.ToLeaderMessages([signal], _ttl));

        Assert.Equal([signal], SignalMessages.ToSignals(Received(message)));
    }

    [Fact]
    [Trait("Req", "SBR-017")]
    public void RoundTrip_AbsentFields_StayNull()
    {
        var signal = new McpTaskSignal(McpTaskSignalKind.Cancelled, Guid.NewGuid());

        var message = Assert.Single(SignalMessages.ToLeaderMessages([signal], _ttl));

        Assert.Equal([signal], SignalMessages.ToSignals(Received(message)));
    }

    [Theory]
    [InlineData("a|b")]
    [InlineData("a\nb")]
    [InlineData("a\r\nb|c||d")]
    [InlineData("|")]
    [InlineData("ä ö %7C 100%")]
    [InlineData("tool with spaces")]
    [Trait("Req", "SBR-017")]
    public void RoundTrip_ToolNameWithSeparatorsOrNewlines_IsPercentEncodedAndRestored(string toolName)
    {
        var signal = new McpTaskSignal(McpTaskSignalKind.TaskQueued, Guid.NewGuid(), null, toolName, _expires);
        var other = new McpTaskSignal(McpTaskSignalKind.Ended, Guid.NewGuid());

        var message = Assert.Single(SignalMessages.ToLeaderMessages([signal, other], _ttl));

        var lines = Entries(message).Split('\n');
        Assert.Equal(2, lines.Length);
        Assert.All(lines, l => Assert.Equal(5, l.Split('|').Length));
        Assert.Equal([signal, other], SignalMessages.ToSignals(Received(message)));
    }

    [Fact]
    [Trait("Req", "SBR-017")]
    public void RoundTrip_ToolNameIsEncodedWithEscapeDataString()
    {
        var signal = new McpTaskSignal(McpTaskSignalKind.TaskQueued, Guid.NewGuid(), null, "a|b\nc", _expires);

        var message = Assert.Single(SignalMessages.ToLeaderMessages([signal], _ttl));

        Assert.Equal(Uri.EscapeDataString("a|b\nc"), Entries(message).Split('|')[3]);
    }

    [Fact]
    [Trait("Req", "SBR-017")]
    public void RoundTrip_ExpiresAtKeepsItsOffset()
    {
        var signal = new McpTaskSignal(McpTaskSignalKind.TaskQueued, Guid.NewGuid(), null, "t", _expires);

        var message = Assert.Single(SignalMessages.ToLeaderMessages([signal], _ttl));
        var back = Assert.Single(SignalMessages.ToSignals(Received(message))!);

        Assert.Equal(_expires.Offset, back.ExpiresAt!.Value.Offset);
        Assert.Equal(_expires.Ticks, back.ExpiresAt.Value.Ticks);
    }

    // SBR-017: the old single-signal format

    [Fact]
    [Trait("Req", "SBR-017")]
    [Trait("Req", "SBR-006")]
    public void ToSignals_OldSingleSignalFormat_IsReadAsAListOfOne()
    {
        var signal = new McpTaskSignal(McpTaskSignalKind.Answered, Guid.NewGuid(), Guid.NewGuid(), "tool", _expires);
        var old = SignalMessages.ToMessage(Guid.NewGuid(), signal, TimeSpan.FromSeconds(90));

        Assert.Equal([signal], SignalMessages.ToSignals(Received(old)));
        Assert.Equal(signal, SignalMessages.ToSignal(Received(old)));
    }

    [Fact]
    [Trait("Req", "SBR-017")]
    public void ToSignals_OldFormatWrittenByHand_IsRead()
    {
        var taskId = Guid.NewGuid();
        var properties = new Dictionary<string, object>
        {
            ["mcptasks.kind"] = "Cancelled",
            ["mcptasks.taskId"] = taskId.ToString("D"),
        };

        var signals = SignalMessages.ToSignals(Received(properties, "Cancelled"));

        Assert.Equal([new McpTaskSignal(McpTaskSignalKind.Cancelled, taskId)], signals);
    }

    [Fact]
    [Trait("Req", "SBR-017")]
    public void ToSignals_OldFormatWithUnparsableProperties_IsMalformed()
    {
        var properties = new Dictionary<string, object>
        {
            ["mcptasks.kind"] = "Cancelled",
            ["mcptasks.taskId"] = "not-a-guid",
        };

        Assert.Null(SignalMessages.ToSignals(Received(properties, "Cancelled")));
    }

    [Fact]
    [Trait("Req", "SBR-017")]
    public void ToSignals_NoPropertiesAtAll_IsNotOurs()
    {
        Assert.Null(SignalMessages.ToSignals(Received(new Dictionary<string, object>())));
    }

    // SBR-017: malformed

    public static TheoryData<string> MalformedEntries() => new()
    {
        "",
        "TaskQueued|" + Guid.NewGuid().ToString("D") + "||",
        "TaskQueued|" + Guid.NewGuid().ToString("D") + "||||",
        "Unknown|" + Guid.NewGuid().ToString("D") + "|||",
        "TaskQueued|not-a-guid|||",
        "TaskQueued||||",
        "TaskQueued|" + Guid.NewGuid().ToString("D") + "|not-a-guid||",
        "TaskQueued|" + Guid.NewGuid().ToString("D") + "|||not-a-time",
        "taskqueued|" + Guid.NewGuid().ToString("D") + "|||x",
        "just text",
    };

    [Theory]
    [MemberData(nameof(MalformedEntries))]
    [Trait("Req", "SBR-017")]
    public void ToSignals_MalformedEntry_IsMalformedAsAWholeAndDoesNotThrow(string entries)
    {
        Assert.Null(SignalMessages.ToSignals(LeaderReceived(entries)));
    }

    [Fact]
    [Trait("Req", "SBR-017")]
    public void ToSignals_OneBadEntryAmongGoodOnes_MakesTheWholeMessageMalformed()
    {
        var good = new McpTaskSignal(McpTaskSignalKind.Ended, Guid.NewGuid());
        var goodMessage = Assert.Single(SignalMessages.ToLeaderMessages([good, good], _ttl));
        var entries = Entries(goodMessage) + "\nTaskQueued|bad|||";

        Assert.Null(SignalMessages.ToSignals(LeaderReceived(entries)));
    }

    [Fact]
    [Trait("Req", "SBR-017")]
    public void ToSignals_SignalsPropertyIsNotAString_IsMalformed()
    {
        var properties = new Dictionary<string, object> { [SignalMessages.SignalsProperty] = 42 };

        Assert.Null(SignalMessages.ToSignals(Received(properties)));
    }

    // SBR-006: the single-signal format keeps its shape

    [Fact]
    [Trait("Req", "SBR-006")]
    [Trait("Req", "SBR-004")]
    public void ToMessage_Signal_HasEmptyBodyKindAsSubjectAndTheSignalProperties()
    {
        var instance = Guid.NewGuid();
        var signal = new McpTaskSignal(McpTaskSignalKind.TaskQueued, Guid.NewGuid(), Guid.NewGuid(), "tool", _expires);

        var message = SignalMessages.ToMessage(instance, signal, TimeSpan.FromSeconds(90));

        Assert.Equal(instance.ToString("D"), message.SessionId);
        Assert.Equal("TaskQueued", message.Subject);
        Assert.Equal(TimeSpan.FromSeconds(90), message.TimeToLive);
        Assert.True(message.Body.ToMemory().IsEmpty);
        Assert.Equal("TaskQueued", message.ApplicationProperties["mcptasks.kind"]);
        Assert.Equal(signal.TaskId.ToString("D"), message.ApplicationProperties["mcptasks.taskId"]);
        Assert.Equal(signal.RequestId!.Value.ToString("D"), message.ApplicationProperties["mcptasks.requestId"]);
        Assert.Equal("tool", message.ApplicationProperties["mcptasks.toolName"]);
        Assert.Equal(_expires.ToString("O"), message.ApplicationProperties["mcptasks.expiresAt"]);
        Assert.False(message.ApplicationProperties.ContainsKey(SignalMessages.SignalsProperty));
    }

    [Fact]
    [Trait("Req", "SBR-006")]
    public void ToMessage_SignalWithoutOptionalFields_OmitsThem()
    {
        var signal = new McpTaskSignal(McpTaskSignalKind.Cancelled, Guid.NewGuid());

        var message = SignalMessages.ToMessage(Guid.NewGuid(), signal, TimeSpan.FromSeconds(90));

        Assert.False(message.ApplicationProperties.ContainsKey("mcptasks.requestId"));
        Assert.False(message.ApplicationProperties.ContainsKey("mcptasks.toolName"));
        Assert.False(message.ApplicationProperties.ContainsKey("mcptasks.expiresAt"));
    }
}
