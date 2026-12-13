namespace McpTasks.AuthenticatedSample.Tests.Infrastructure;

/// <summary>
/// A running authenticated sample a test class talks to over HTTP: its address, the issuer whose tokens it
/// accepts, and the tail of its output for failure messages (empty for an in-process instance).
/// </summary>
public sealed record SampleTarget(Uri BaseUri, LocalIssuer Issuer, Func<string> Tail);
