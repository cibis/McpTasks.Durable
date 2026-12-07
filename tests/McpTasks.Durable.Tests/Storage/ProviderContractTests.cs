using McpTasks.Durable.Hosting.Contracts;
using McpTasks.Durable.Storage.Contracts;

namespace McpTasks.Durable.Tests.Storage;

public sealed class ProviderContractTests
{
    [Fact]
    [Trait("Req", "STO-030")]
    public void Dialect_Members_AreExactlyTheThirteenStatements()
    {
        var members = typeof(ITaskDialect).GetMembers().Select(m => m.Name).Order(StringComparer.Ordinal);

        string[] expected =
        [
            nameof(ITaskDialect.ClaimAsync),                   // claim
            nameof(ITaskDialect.ClaimDeliveryAsync),           // delivery claim
            nameof(ITaskDialect.DeleteDeadInstancesAsync),     // reaper delete-instance-rows
            nameof(ITaskDialect.EnqueueAsync),                 // enqueue
            nameof(ITaskDialect.ExpireTasksAsync),             // reaper TTL
            nameof(ITaskDialect.HeartbeatAsync),               // heartbeat
            nameof(ITaskDialect.MarkDeadInstancesAsync),       // reaper mark-dead
            nameof(ITaskDialect.MoveAsync),                    // move
            nameof(ITaskDialect.PollInstanceAsync),            // instance-loop poll
            nameof(ITaskDialect.ReadAdmissionStatisticsAsync), // admission statistics
            nameof(ITaskDialect.ReadAsync),                    // read
            nameof(ITaskDialect.SweepOrphanedTasksAsync),      // reaper sweep
            nameof(ITaskDialect.WriteAnswerAsync),             // answer write
        ];
        Assert.Equal(expected.Order(StringComparer.Ordinal), members);
    }

    [Fact]
    [Trait("Req", "STO-032")]
    public void ConnectionPlanes_AllMembers_AreOneDataAndThreeControl()
    {
        var planes = Enum.GetNames<ConnectionPlane>().Order(StringComparer.Ordinal);

        Assert.Equal(["Data", "Heartbeat", "InstanceLoop", "Leader"], planes);
    }

    [Theory]
    [Trait("Req", "STO-032")]
    [InlineData(nameof(ConnectionPlane.Data), 5)]
    [InlineData(nameof(ConnectionPlane.Heartbeat), 2)]
    [InlineData(nameof(ConnectionPlane.InstanceLoop), 2)]
    [InlineData(nameof(ConnectionPlane.Leader), 2)]
    public void StatementTimeout_EachPlaneWithDefaultOptions_IsTheSpecifiedValue(string plane, int seconds)
    {
        var timeout = StatementTimeouts.For(Enum.Parse<ConnectionPlane>(plane), new DurableTasksOptions());

        Assert.Equal(TimeSpan.FromSeconds(seconds), timeout);
    }

    [Theory]
    [Trait("Req", "STO-032")]
    [InlineData(nameof(ConnectionPlane.Data), 11)]
    [InlineData(nameof(ConnectionPlane.Heartbeat), 7)]
    [InlineData(nameof(ConnectionPlane.InstanceLoop), 7)]
    [InlineData(nameof(ConnectionPlane.Leader), 7)]
    public void StatementTimeout_ConfiguredOptions_AreUsed(string plane, int seconds)
    {
        var options = new DurableTasksOptions
        {
            DataStatementTimeout = TimeSpan.FromSeconds(11),
            ControlStatementTimeout = TimeSpan.FromSeconds(7),
        };

        var timeout = StatementTimeouts.For(Enum.Parse<ConnectionPlane>(plane), options);

        Assert.Equal(TimeSpan.FromSeconds(seconds), timeout);
    }
}
