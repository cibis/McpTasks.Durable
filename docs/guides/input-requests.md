# Tools that ask for input

A tool can ask the client a question while its task runs (elicitation), and in the same way ask for a
model sample or the client's roots. This guide covers the tool side and the client side. It is the same
on every database. Requirements: PRO-034, PRO-058.

## Tools that ask for input

A tool gets only the input the client declared support for on the `tools/call` that created the task
(PRO-058): `elicitation` with the request's mode, `form` or `url` (an empty `elicitation` object
means `form` only); `sampling`, plus `sampling.tools` for a request with tools; `roots`. Otherwise
`ElicitAsync` (or the sampling or roots call) throws `InvalidOperationException`, as outside a task,
and a tool that does not catch it ends `completed` with `isError: true`.

A tool that can do without the input should check `server.ClientCapabilities` before asking, or catch
that exception. For a form elicitation:

```csharp
var elicitation = server.ClientCapabilities?.Elicitation;
var canAsk = elicitation is not null && (elicitation.Form is not null || elicitation.Url is null);
```

A client that declared support can still give no answer: handle a reply that is not accepted.

### A complete example

The tool asks one question. The task waits, on whichever instance holds it, until the client answers,
declines or cancels, or until the input timeout ends the task (`input_timeout`):

```csharp
[McpServerTool(Name = "ask")]
public async Task<string> AskAsync(
    string question, McpServer server, CancellationToken cancellationToken)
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

    // Accepted: reply.Content holds the fields of the schema.
    // Declined or cancelled: reply.Action is "decline" or "cancel" and there is no content.
    return reply.IsAccepted && reply.Content?.TryGetValue("answer", out var value) == true
        ? $"answer: {value}"
        : $"no answer ({reply.Action})";
}
```

What the tool receives:

| The client sends | `reply.IsAccepted` | `reply.Action` | `reply.Content` | The tool above returns |
|---|---|---|---|---|
| `{"action":"accept","content":{"answer":"blue"}}` | `true` | `accept` | `answer` = `blue` | `answer: blue` |
| `{"action":"decline"}` | `false` | `decline` | none | `no answer (decline)` |
| `{"action":"cancel"}` | `false` | `cancel` | none | `no answer (cancel)` |

The sample server has this tool as `ask` (`samples/McpTasks.Sample.Server`).

A task waiting for an answer counts as busy in the sample's optional busy marker (REF-048), so a
deployment that scales to zero stays up while the task waits.

## Answering input requests

For client authors (PRO-034). While a task waits for input, its status is `input_required` and
`tasks/get` carries the open requests. An answer sent with `tasks/update` to an outstanding request must
fit it:

- an elicitation: a result with a known `action` and, for an accepted form, `content` that keeps the
  `requestedSchema` (except `format`);
- sampling or roots: a result of that kind.

If any answer of a call does not fit, the call fails with `-32602`, nothing of it is stored and the
questions stay open: send the corrected answers again. A client that cannot or will not answer an
elicitation sends `{"action":"decline"}` or `{"action":"cancel"}`. For sampling and roots MCP defines
no such answer: cancel the task, or leave it to the input timeout.
