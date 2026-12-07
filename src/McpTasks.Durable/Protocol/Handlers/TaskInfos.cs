using System.Text.Json;
using System.Text.Json.Nodes;
using McpTasks.Durable.Hosting.Contracts;
using McpTasks.Durable.Protocol.Pipeline;
using McpTasks.Durable.Protocol.Polling;
using McpTasks.Durable.Storage.Contracts;
using ModelContextProtocol;
using ModelContextProtocol.Extensions.Tasks;
using ModelContextProtocol.Protocol;

namespace McpTasks.Durable.Protocol.Handlers;

/// <summary>The status mapping of the wire contract: a task as read, as the SDK reports it.</summary>
/// <remarks>PRO-002, PRO-023, PRO-024, PRO-025, PRO-026</remarks>
internal static class TaskInfos
{
    public static McpTaskInfo From(Guid taskId, TaskSnapshot task, PollIntervals pollIntervals)
    {
        var info = new McpTaskInfo(
            TaskIds.ToWire(taskId),
            McpTaskStatus.Working,
            task.CreatedAt,
            task.LastUpdatedAt,
            task.Ttl);

        return task switch
        {
            ActiveTaskSnapshot active => Active(taskId, info, active, pollIntervals),
            FinishedTaskSnapshot finished => Finished(info, finished.Row),
            _ => throw new InvalidOperationException($"Unknown task snapshot: {task.GetType().Name}."),
        };
    }

    private static McpTaskInfo Active(
        Guid taskId,
        McpTaskInfo info,
        ActiveTaskSnapshot task,
        PollIntervals pollIntervals) =>
        task.Row.Status switch
        {
            ActiveTaskStatus.Queued => info with
            {
                StatusMessage = "Queued",
                PollIntervalMs = pollIntervals.Queued(taskId),
            },
            ActiveTaskStatus.Working => info with
            {
                StatusMessage = task.Row.StatusMessage,
                PollIntervalMs = pollIntervals.Running(task.RunningTime ?? TimeSpan.Zero),
            },
            ActiveTaskStatus.InputRequired => info with
            {
                Status = McpTaskStatus.InputRequired,
                StatusMessage = task.Row.StatusMessage,
                PollIntervalMs = pollIntervals.Waiting(),
                InputRequests = task.InputRequests.ToDictionary(
                    static request => TaskIds.ToWire(request.RequestId),
                    static request => JsonSerializer.Deserialize<InputRequest>(
                            request.Request.Span, McpJsonUtilities.DefaultOptions)
                        ?? throw new InvalidOperationException("A stored input request is null."),
                    StringComparer.Ordinal),
            },
            _ => throw new InvalidOperationException($"Unknown task status: {task.Row.Status}."),
        };

    private static McpTaskInfo Finished(McpTaskInfo info, FinishedTaskRow row)
    {
        info = info with { StatusMessage = row.StatusMessage };
        return row.Status switch
        {
            TaskTerminalStatus.Completed => info with
            {
                Status = McpTaskStatus.Completed,
                Result = row.Result is { } result ? Parse(result) : null,
            },
            TaskTerminalStatus.Failed => info with
            {
                Status = McpTaskStatus.Failed,
                Error = row.Result is { } error ? Parse(error) : BuildError(row),
            },
            TaskTerminalStatus.Cancelled => info with { Status = McpTaskStatus.Cancelled },
            _ => throw new InvalidOperationException($"Unknown terminal status: {row.Status}."),
        };
    }

    private static JsonElement Parse(ReadOnlyMemory<byte> json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    /// <summary>The error of a failed task that stored none. It carries no exception details.</summary>
    /// <remarks>PRO-026</remarks>
    private static JsonElement BuildError(FinishedTaskRow row)
    {
        var data = new JsonObject();
        if (StoredValues.From(row.TerminalReason) is { } reason)
        {
            data["reason"] = reason;
        }

        return JsonSerializer.SerializeToElement(
            new JsonObject
            {
                ["code"] = (int)McpErrorCode.InternalError,
                ["message"] = row.StatusMessage ?? Describe(row.TerminalReason),
                ["data"] = data,
            },
            McpJsonUtilities.DefaultOptions);
    }

    private static string Describe(TaskTerminalReason reason) => reason switch
    {
        TaskTerminalReason.ToolError => "The tool failed.",
        TaskTerminalReason.InstanceDead => "The instance running the task stopped responding.",
        TaskTerminalReason.Drained => "The instance shut down before the task finished.",
        TaskTerminalReason.Fenced => "The instance running the task lost contact with the database.",
        TaskTerminalReason.Ttl => "The task passed its time to live.",
        TaskTerminalReason.InputTimeout => "No answer to an input request arrived in time.",
        _ => "The task failed.",
    };
}
