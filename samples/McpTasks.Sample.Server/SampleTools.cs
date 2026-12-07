using System.ComponentModel;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace McpTasks.Sample.Server;

/// <summary>
/// The tools the system tests drive. Each logs its start and end with the instance name and the
/// caller's <c>marker</c>, so that a test can tell where and how often a call ran.
/// </summary>
/// <remarks>REF-002</remarks>
[McpServerToolType]
internal sealed class SampleTools(SampleInstance instance, ILogger<SampleTools> logger)
{
    private const int BigResultLength = 1_100_000;
    private const int MaxWorkSeconds = 600;
    private const int WorkStepSeconds = 5;

    [McpServerTool(Name = "sleep")]
    [Description("Waits for the given number of seconds and reports progress once a second.")]
    public async Task<string> SleepAsync(
        [Description("How long to wait, in seconds.")] int seconds,
        IProgress<ProgressNotificationValue> progress,
        CancellationToken cancellationToken,
        [Description("Any text; repeated in logs and in the result.")] string marker = "")
    {
        logger.ToolStarted("sleep", marker, instance.Name);
        var outcome = "failed";
        try
        {
            for (var second = 1; second <= seconds; second++)
            {
                await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);
                logger.ToolTick("sleep", marker, instance.Name, second);
                progress.Report(new ProgressNotificationValue
                {
                    Progress = second,
                    Total = seconds,
                    Message = $"running on {instance.Name}: {second}/{seconds} s",
                });
            }

            outcome = "completed";
            return $"slept {seconds} s on {instance.Name}; marker={marker}";
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            outcome = "cancelled";
            throw;
        }
        finally
        {
            logger.ToolEnded("sleep", marker, instance.Name, outcome);
        }
    }

    [McpServerTool(Name = "work")]
    [Description("Works for a random whole number of seconds between minSeconds and maxSeconds, reporting every 5 seconds.")]
    public async Task<string> WorkAsync(
        IProgress<ProgressNotificationValue> progress,
        CancellationToken cancellationToken,
        [Description("Any text; repeated in logs, status messages and the result.")] string marker = "",
        [Description("Shortest run, in seconds (1 to maxSeconds).")] int minSeconds = 60,
        [Description("Longest run, in seconds (at most 600).")] int maxSeconds = 120)
    {
        logger.ToolStarted("work", marker, instance.Name);
        var outcome = "failed";
        try
        {
            if (minSeconds < 1 || minSeconds > maxSeconds || maxSeconds > MaxWorkSeconds)
            {
                throw new McpException(
                    $"work needs 1 <= minSeconds <= maxSeconds <= {MaxWorkSeconds}; got minSeconds={minSeconds}, maxSeconds={maxSeconds}.");
            }

            var label = string.IsNullOrEmpty(marker) ? "none" : marker;
            var planned = Random.Shared.Next(minSeconds, maxSeconds + 1);
            var started = DateTime.UtcNow;
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var elapsed = 0;
            while (elapsed < planned)
            {
                var step = Math.Min(WorkStepSeconds, planned - elapsed);
                await Task.Delay(TimeSpan.FromSeconds(step), cancellationToken);
                elapsed += step;
                logger.ToolTick("work", marker, instance.Name, elapsed);
                progress.Report(new ProgressNotificationValue
                {
                    Progress = elapsed,
                    Total = planned,
                    Message = $"{label}: {elapsed}/{planned} s on {instance.Name}",
                });
            }

            var ended = DateTime.UtcNow;
            var ran = (int)Math.Round(clock.Elapsed.TotalSeconds);
            outcome = "completed";
            return $"work {label} finished on {instance.Name}: planned {planned} s, ran {ran} s, "
                + $"started {started:O}, ended {ended:O}";
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            outcome = "cancelled";
            throw;
        }
        finally
        {
            logger.ToolEnded("work", marker, instance.Name, outcome);
        }
    }

    [McpServerTool(Name = "ask")]
    [Description("Asks the client one question and returns the answer.")]
    public async Task<string> AskAsync(
        [Description("The question.")] string question,
        McpServer server,
        CancellationToken cancellationToken,
        [Description("Any text; repeated in logs and in the result.")] string marker = "")
    {
        logger.ToolStarted("ask", marker, instance.Name);
        var outcome = "failed";
        try
        {
            var reply = await server.ElicitAsync(
                new ElicitRequestParams
                {
                    Message = question,
                    RequestedSchema = new ElicitRequestParams.RequestSchema
                    {
                        Properties =
                        {
                            ["answer"] = new ElicitRequestParams.StringSchema(),
                        },
                    },
                },
                cancellationToken);

            var answer = reply.IsAccepted && reply.Content?.TryGetValue("answer", out var value) == true
                ? value.ToString()
                : null;
            outcome = "completed";
            return answer is null
                ? $"no answer ({reply.Action}) on {instance.Name}; marker={marker}"
                : $"answer '{answer}' received on {instance.Name}; marker={marker}";
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            outcome = "cancelled";
            throw;
        }
        finally
        {
            logger.ToolEnded("ask", marker, instance.Name, outcome);
        }
    }

    [McpServerTool(Name = "fail")]
    [Description("Throws an exception.")]
    public string Fail([Description("Any text; repeated in logs.")] string marker = "")
    {
        logger.ToolStarted("fail", marker, instance.Name);
        logger.ToolEnded("fail", marker, instance.Name, "failed");
        throw new McpException($"fail was asked to fail on {instance.Name}; marker={marker}");
    }

    [McpServerTool(Name = "big")]
    [Description("Returns a result larger than 1 MiB, which a task cannot store.")]
    public string Big([Description("Any text; repeated in logs.")] string marker = "")
    {
        logger.ToolStarted("big", marker, instance.Name);
        logger.ToolEnded("big", marker, instance.Name, "completed");
        return new string('x', BigResultLength);
    }
}
