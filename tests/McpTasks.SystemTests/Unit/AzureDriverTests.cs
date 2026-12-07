using McpTasks.SystemTests.Infrastructure;
using Xunit;

namespace McpTasks.SystemTests.Unit;

/// <summary>
/// The Azure driver without Azure or Docker: the exact <c>az</c> command lines (through a fake process runner),
/// the target selection and its skip reasons. Tagged <c>Category=Unit</c>, not <c>System</c>, so that
/// <c>--filter-not-trait "Category=System"</c> and <c>--filter-trait "Category=Unit"</c> select them.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Req", "CLD-025")]
public sealed class AzureDriverTests
{
    private const string Password = "Hunter2-secret!";
    private const string Connection =
        $"Server=tcp:srv.database.windows.net,1433;Database=system;User Id=admin;Password={Password};Encrypt=True";

    private static readonly string[] Scenarios = ["CH-03", "CH-04", "CH-06", "CH-15", "LT-L2", "LT-L3"];

    private static AzureSettings Settings() =>
        new("rg-run", "ca-run", new Uri("https://ca-run.example.io"), Connection);

    private static AzureCli Cli(FakeRunner runner, List<string> log) => new(Settings(), runner, log.Add);

    [Fact]
    public async Task ReplicaList_ListsNamesOfTheApp()
    {
        var runner = new FakeRunner(_ => new CommandResult(0, "r1\nr2\n", string.Empty));
        var replicas = await Cli(runner, []).ReplicasAsync(TestContext.Current.CancellationToken);

        Assert.Equal(["r1", "r2"], replicas);
        Assert.Equal(
            "containerapp replica list -g rg-run -n ca-run --query [].name -o tsv",
            Assert.Single(runner.Calls));
    }

    [Fact]
    public async Task RevisionRestart_RestartsTheLatestRevision()
    {
        var runner = new FakeRunner(a => new CommandResult(0, a.Contains("show") ? "ca-run--abc\n" : string.Empty, string.Empty));
        await Cli(runner, []).RestartRevisionAsync(TestContext.Current.CancellationToken);

        Assert.Equal(
            [
                "containerapp show -g rg-run -n ca-run --query properties.latestRevisionName -o tsv",
                "containerapp revision restart -g rg-run -n ca-run --revision ca-run--abc",
            ],
            runner.Calls);
    }

    [Fact]
    public async Task Scale_SetsMinimumAndMaximumToTheSameCount()
    {
        var runner = new FakeRunner(_ => new CommandResult(0, string.Empty, string.Empty));
        await Cli(runner, []).ScaleAsync(6, TestContext.Current.CancellationToken);

        Assert.Equal(
            "containerapp update -g rg-run -n ca-run --min-replicas 6 --max-replicas 6 -o none",
            Assert.Single(runner.Calls));
    }

    [Fact]
    public async Task Update_WithSettings_SetsAndRemovesEnvironmentVariables()
    {
        var runner = new FakeRunner(_ => new CommandResult(0, string.Empty, string.Empty));
        await Cli(runner, []).UpdateAsync(
            1,
            new Dictionary<string, string> { ["Tasks__MaxConcurrentTasks"] = "10", ["Tasks__AdmissionMaxWait"] = "12:00:00" },
            ["Tasks__Old"],
            TestContext.Current.CancellationToken);

        Assert.Equal(
            "containerapp update -g rg-run -n ca-run --min-replicas 1 --max-replicas 1 " +
            "--set-env-vars Tasks__MaxConcurrentTasks=10 Tasks__AdmissionMaxWait=12:00:00 --remove-env-vars Tasks__Old -o none",
            Assert.Single(runner.Calls));
    }

    [Fact]
    public async Task StopOneReplica_ScalesInByOne()
    {
        var runner = new FakeRunner(a => new CommandResult(0, a.Contains("list") ? "r1\nr2\nr3\n" : string.Empty, string.Empty));
        var remaining = await Cli(runner, []).StopOneReplicaAsync(TestContext.Current.CancellationToken);

        Assert.Equal(2, remaining);
        Assert.Equal(
            "containerapp update -g rg-run -n ca-run --min-replicas 2 --max-replicas 2 -o none",
            runner.Calls[^1]);
    }

    [Fact]
    public async Task StopOneReplica_WithASingleReplica_Refuses()
    {
        var runner = new FakeRunner(_ => new CommandResult(0, "r1\n", string.Empty));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Cli(runner, []).StopOneReplicaAsync(TestContext.Current.CancellationToken));
        Assert.Single(runner.Calls);
    }

    [Fact]
    public async Task Commands_UseTheAzureExecutableWithoutShell()
    {
        var runner = new FakeRunner(_ => new CommandResult(0, string.Empty, string.Empty));
        await Cli(runner, []).ScaleAsync(1, TestContext.Current.CancellationToken);

        Assert.Equal(AzureCli.Executable, runner.Executables.Single());
    }

    [Fact]
    public void Resolve_Windows_FindsAzCmdAsFullPathInPath()
    {
        var empty = Directory.CreateTempSubdirectory();
        var withAz = Directory.CreateTempSubdirectory();
        try
        {
            File.WriteAllText(Path.Combine(withAz.FullName, "az.cmd"), "@echo off");
            var path = string.Join(Path.PathSeparator, empty.FullName, withAz.FullName);

            var resolved = AzureCli.Resolve(windows: true, path);

            Assert.Equal(Path.Combine(withAz.FullName, "az.cmd"), resolved);
            Assert.True(Path.IsPathRooted(resolved));
        }
        finally
        {
            empty.Delete(true);
            withAz.Delete(true);
        }
    }

    [Fact]
    public void Resolve_Windows_FallsBackToTheBareNameWhenNotFound()
    {
        var empty = Directory.CreateTempSubdirectory();
        try
        {
            Assert.Equal("az.cmd", AzureCli.Resolve(windows: true, empty.FullName));
            Assert.Equal("az.cmd", AzureCli.Resolve(windows: true, null));
        }
        finally
        {
            empty.Delete(true);
        }
    }

    [Fact]
    public void Resolve_NotWindows_IsAz()
    {
        Assert.Equal("az", AzureCli.Resolve(windows: false, "/usr/bin"));
    }

    [Fact]
    public async Task Failure_EmptyStderr_ShowsFirstLineOfStdout()
    {
        var runner = new FakeRunner(_ => new CommandResult(1, "Failed to load python executable.\nmore\n", string.Empty));

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => Cli(runner, []).ReplicasAsync(TestContext.Current.CancellationToken));

        Assert.EndsWith("exited 1: Failed to load python executable.", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ScenarioGate_SecondEntryWaitsUntilTheFirstIsDisposed()
    {
        var token = TestContext.Current.CancellationToken;
        using var semaphore = new SemaphoreSlim(1, 1);
        var first = await AzureScenarioGate.EnterAsync(semaphore, token);

        var second = AzureScenarioGate.EnterAsync(semaphore, token);
        Assert.False(second.IsCompleted);

        first.Dispose();
        first.Dispose();
        var entered = await second;
        Assert.Equal(0, semaphore.CurrentCount);

        entered.Dispose();
        Assert.Equal(1, semaphore.CurrentCount);
    }

    [Fact]
    public async Task Failure_QuotesTheCommandButNeverTheConnectionString()
    {
        var log = new List<string>();
        var runner = new FakeRunner(_ => new CommandResult(1, string.Empty, $"bad request near {Connection} and {Password}"));
        var cli = Cli(runner, log);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => cli.ReplicasAsync(TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => cli.UpdateAsync(1, new Dictionary<string, string>(), [], TestContext.Current.CancellationToken));

        var everything = string.Join('\n', exception.Message, string.Join('\n', log), string.Join('\n', runner.Calls));
        Assert.DoesNotContain(Password, everything, StringComparison.Ordinal);
        Assert.DoesNotContain("User Id=admin", everything, StringComparison.Ordinal);
        Assert.Contains("***", exception.Message, StringComparison.Ordinal);
        Assert.Contains("containerapp replica list", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Commands_NeverCarryTheConnectionString()
    {
        var log = new List<string>();
        var runner = new FakeRunner(a => new CommandResult(0, a.Contains("list") ? "r1\nr2\n" : "rev\n", string.Empty));
        var cli = Cli(runner, log);

        await cli.ReplicasAsync(TestContext.Current.CancellationToken);
        await cli.RestartRevisionAsync(TestContext.Current.CancellationToken);
        await cli.ScaleAsync(2, TestContext.Current.CancellationToken);
        await cli.StopOneReplicaAsync(TestContext.Current.CancellationToken);

        var everything = string.Join('\n', runner.Calls) + string.Join('\n', log);
        Assert.DoesNotContain(Password, everything, StringComparison.Ordinal);
        Assert.DoesNotContain("srv.database.windows.net", everything, StringComparison.Ordinal);
        Assert.NotEmpty(log);
    }

    [Fact]
    public void Settings_ToString_NeverShowsTheConnectionString()
    {
        var text = Settings().ToString();

        Assert.DoesNotContain(Password, text, StringComparison.Ordinal);
        Assert.DoesNotContain("admin", text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("compose")]
    [InlineData("Compose")]
    public void Target_UnsetOrCompose_IsCompose(string? value)
    {
        var target = SystemTarget.From(name => name == SystemTarget.TargetVariable ? value : null);

        Assert.IsType<ComposeTarget>(target);
        Assert.Null(target.SkipReason("CH-04", "postgres"));
        Assert.Null(target.SkipReason("LT-L2", "sqlserver"));
    }

    [Fact]
    public void Target_Azure_ReadsTheEnvironmentContract()
    {
        var target = Assert.IsType<AzureTarget>(SystemTarget.From(AzureEnvironment()));

        Assert.Equal("rg-run", target.Settings.ResourceGroup);
        Assert.Equal("ca-run", target.Settings.AppName);
        Assert.Equal(new Uri("https://ca-run.example.io"), target.Settings.BaseUrl);
        Assert.Equal(Connection, target.Settings.Connection);
    }

    [Fact]
    public void Target_AzureWithMissingVariables_NamesThemAndNoValues()
    {
        var environment = AzureEnvironment();
        var exception = Assert.Throws<InvalidOperationException>(() => SystemTarget.From(
            name => name is AzureSettings.AppNameVariable or AzureSettings.ConnectionVariable ? null : environment(name)));

        Assert.Contains(AzureSettings.AppNameVariable, exception.Message, StringComparison.Ordinal);
        Assert.Contains(AzureSettings.ConnectionVariable, exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(AzureSettings.ResourceGroupVariable, exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(Password, exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("http://ca-run.example.io")]
    [InlineData("not a url")]
    public void Target_AzureWithABaseUrlThatIsNotHttps_Fails(string url)
    {
        var environment = AzureEnvironment();
        Assert.Throws<InvalidOperationException>(
            () => SystemTarget.From(name => name == AzureSettings.BaseUrlVariable ? url : environment(name)));
    }

    [Fact]
    public void Target_AnythingElse_Fails()
    {
        Assert.Throws<InvalidOperationException>(
            () => SystemTarget.From(name => name == SystemTarget.TargetVariable ? "kind" : null));
    }

    [Fact]
    public void Target_AzureNameWithShellCharacters_Fails()
    {
        var environment = AzureEnvironment();
        Assert.Throws<InvalidOperationException>(
            () => SystemTarget.From(name => name == AzureSettings.AppNameVariable ? "app; rm -rf" : environment(name)));
    }

    [Theory]
    [InlineData("CH-03", "ReplicaKill")]
    [InlineData("CH-04", "ReplicaPause")]
    [InlineData("CH-04", "StatementLog")]
    [InlineData("CH-06", "DatabaseOutage")]
    [InlineData("CH-06", "ReplicaMetrics")]
    [InlineData("LT-L2", "DatabaseCpuLimit")]
    [InlineData("LT-L2", "DatabaseLoad")]
    [InlineData("LT-L2", "ReplicaMetrics")]
    public void Azure_ScenarioWithoutADriverCapability_IsSkippedNamingIt(string scenario, string capability)
    {
        var target = new AzureTarget(Settings());

        var reason = target.SkipReason(scenario, "sqlserver");

        Assert.NotNull(reason);
        Assert.Contains(scenario, reason, StringComparison.Ordinal);
        Assert.Contains($"{capability} (", reason, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("CH-03")]
    [InlineData("CH-04")]
    [InlineData("CH-06")]
    [InlineData("CH-15")]
    [InlineData("LT-L2")]
    [InlineData("LT-L3")]
    public void Azure_PostgresVariants_AreSkippedBecauseAzureRunsSqlServerOnly(string scenario)
    {
        var reason = new AzureTarget(Settings()).SkipReason(scenario, "postgres");

        Assert.NotNull(reason);
        Assert.Contains("SQL Server variants only", reason, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("CH-03")]
    [InlineData("CH-04")]
    [InlineData("CH-06")]
    public void Azure_ScenarioThatNeedsServerLogs_IsSkippedWithTheReason(string scenario)
    {
        var reason = new AzureTarget(Settings()).SkipReason(scenario, "sqlserver");

        Assert.Contains("ServerLogs (", reason, StringComparison.Ordinal);
        Assert.Contains("the task database is the only evidence", reason, StringComparison.Ordinal);
    }

    [Fact]
    public void Azure_NoDoubleClaim_RunsOnSqlServer()
    {
        Assert.Null(new AzureTarget(Settings()).SkipReason("CH-15", "sqlserver"));
    }

    [Fact]
    public void Azure_BacklogPolling_RunsOnSqlServer()
    {
        Assert.Null(new AzureTarget(Settings()).SkipReason("LT-L3", "sqlserver"));
    }

    [Fact]
    public void Azure_SkipReasons_NeverHoldTheConnectionString()
    {
        var target = new AzureTarget(Settings());
        var reasons = Scenarios
            .Select(s => target.SkipReason(s, "sqlserver"));

        Assert.DoesNotContain(reasons, r => r is not null && r.Contains(Password, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(new[] { "app1" }, 1)]
    [InlineData(new[] { "app1", "app2" }, 2)]
    [InlineData(new[] { "db", "migrate", "toxiproxy", "app1", "app2" }, 2)]
    [InlineData(new[] { "--scale", "app-extra=4", "db", "migrate", "toxiproxy", "app1", "app2", "app-extra" }, 6)]
    [InlineData(new[] { "app2" }, 2)]
    [InlineData(new[] { "db" }, 0)]
    public void Up_MapsComposeServicesToReplicas(string[] arguments, int replicas) =>
        Assert.Equal(replicas, AzureDeployment.ReplicasFor(arguments));

    [Fact]
    public void ReplicaMap_NamesReplicasInTheOrderTheyAppear()
    {
        var map = new ReplicaMap();

        map.Update(["x1"]);
        var both = map.Update(["x1", "y2"]);
        var four = map.Update(["x1", "y2", "z3", "w4"]);

        Assert.Equal("app1", both["x1"]);
        Assert.Equal("app2", both["y2"]);
        Assert.Equal("x1", map.ReplicaOf("app1"));
        Assert.Equal("y2", map.ReplicaOf("app2"));
        Assert.Equal("app-extra-1", four["w4"]);
        Assert.Equal("app-extra-2", four["z3"]);
    }

    [Fact]
    public void ReplicaMap_ReplacementOfAGoneReplica_TakesItsName()
    {
        var map = new ReplicaMap();
        map.Update(["a", "b"]);

        var after = map.Update(["b", "c"]);

        Assert.Equal("app2", after["b"]);
        Assert.Equal("app1", after["c"]);
        Assert.Null(map.ReplicaOf("app3"));
    }

    private static AzureCli CliWithPauses(FakeRunner runner, List<string> log, List<TimeSpan> pauses) =>
        new(Settings(), runner, log.Add, (span, _) =>
        {
            pauses.Add(span);
            return Task.CompletedTask;
        });

    [Fact]
    public async Task ReadOnlyCommand_TransientNetworkError_IsRetriedWithPausesAndLogged()
    {
        var log = new List<string>();
        var pauses = new List<TimeSpan>();
        var runner = new FakeRunner(_ => runnerCalls++ < 2
            ? new CommandResult(1, string.Empty, $"('Connection aborted.', ConnectionResetError(10054)) {Password}")
            : new CommandResult(0, "r1\n", string.Empty));
        runnerCalls = 0;

        var replicas = await CliWithPauses(runner, log, pauses).ReplicasAsync(TestContext.Current.CancellationToken);

        Assert.Equal(["r1"], replicas);
        Assert.Equal(3, runner.Calls.Count);
        Assert.Equal([TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5)], pauses);
        Assert.Equal(2, log.Count(l => l.Contains("retry", StringComparison.Ordinal)));
        Assert.DoesNotContain(Password, string.Join('\n', log), StringComparison.Ordinal);
    }

    private int runnerCalls;

    [Fact]
    public async Task ReadOnlyCommand_NetworkErrorOnEveryAttempt_FailsAfterThreeAttempts()
    {
        var pauses = new List<TimeSpan>();
        var runner = new FakeRunner(_ => new CommandResult(1, string.Empty, "ServiceUnavailable"));

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => CliWithPauses(runner, [], pauses).ReplicasAsync(TestContext.Current.CancellationToken));

        Assert.Equal(3, runner.Calls.Count);
        Assert.Equal(2, pauses.Count);
    }

    [Fact]
    public async Task ReadOnlyCommand_OtherError_IsNotRetried()
    {
        var pauses = new List<TimeSpan>();
        var runner = new FakeRunner(_ => new CommandResult(1, string.Empty, "ResourceNotFound"));

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => CliWithPauses(runner, [], pauses).ReplicasAsync(TestContext.Current.CancellationToken));

        Assert.Single(runner.Calls);
        Assert.Empty(pauses);
    }

    [Fact]
    public async Task ChangingCommands_NetworkError_AreNeverRetried()
    {
        var pauses = new List<TimeSpan>();
        var runner = new FakeRunner(_ => new CommandResult(1, string.Empty, "Connection aborted"));
        var cli = CliWithPauses(runner, [], pauses);

        await Assert.ThrowsAsync<InvalidOperationException>(() => cli.ScaleAsync(2, TestContext.Current.CancellationToken));

        Assert.Single(runner.Calls);
        Assert.Empty(pauses);
    }

    [Fact]
    public async Task WaitForReplicas_OldReplicasDraining_WaitsUntilOnlyTheCurrentOneIsLeft()
    {
        var polls = 0;
        var pauses = new List<TimeSpan>();
        var runner = new FakeRunner(a =>
        {
            if (a.Contains("latestRevisionName", StringComparison.Ordinal))
            {
                return new CommandResult(0, "ca-run--0000002\n", string.Empty);
            }

            return new CommandResult(0, polls++ == 0 ? "ca-run--0000001-aaa-x\nca-run--0000002-bbb-y\n" : "ca-run--0000002-bbb-y\n", string.Empty);
        });
        var log = new List<string>();

        var replicas = await CliWithPauses(runner, log, pauses).WaitForReplicasAsync(
            1, TimeSpan.FromMinutes(8), TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        Assert.Equal(["ca-run--0000002-bbb-y"], replicas);
        Assert.Equal([TimeSpan.FromSeconds(5)], pauses);
        Assert.Contains(log, l => l.Contains("ca-run--0000001-aaa-x", StringComparison.Ordinal));
    }

    [Fact]
    public async Task WaitForReplicas_OnlyAnOldRevisionReplica_DoesNotCount()
    {
        var runner = new FakeRunner(a => a.Contains("latestRevisionName", StringComparison.Ordinal)
            ? new CommandResult(0, "ca-run--0000002\n", string.Empty)
            : new CommandResult(0, "ca-run--0000001-aaa-x\n", string.Empty));

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => CliWithPauses(runner, [], []).WaitForReplicasAsync(
            1, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));

        Assert.Contains("ca-run--0000001-aaa-x", exception.Message, StringComparison.Ordinal);
        Assert.Contains("ca-run--0000002", exception.Message, StringComparison.Ordinal);
    }

    private static Func<string, string?> AzureEnvironment() => name => name switch
    {
        SystemTarget.TargetVariable => "azure",
        AzureSettings.ResourceGroupVariable => "rg-run",
        AzureSettings.AppNameVariable => "ca-run",
        AzureSettings.BaseUrlVariable => "https://ca-run.example.io",
        AzureSettings.ConnectionVariable => Connection,
        _ => null,
    };

    /// <summary>Records the arguments of each command, as one line, and answers with the given function.</summary>
    private sealed class FakeRunner(Func<string, CommandResult> answer) : IProcessRunner
    {
        public List<string> Calls { get; } = [];

        public List<string> Executables { get; } = [];

        public Task<CommandResult> RunAsync(
            string fileName, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellationToken)
        {
            var line = string.Join(' ', arguments);
            Executables.Add(fileName);
            Calls.Add(line);
            return Task.FromResult(answer(line));
        }
    }
}
