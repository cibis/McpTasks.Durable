using Azure.Core;
using Azure.Identity;

namespace McpTasks.Durable.SqlServer.Tests.Database;

/// <summary>
/// The <c>az login</c> identity, shared by every host of the process: <see cref="AzureCliCredential"/>
/// caches nothing and runs <c>az account get-access-token</c> for every token, so a token is kept per
/// scope set until 5 minutes before it expires, and callers that ask at the same time share one fetch.
/// </summary>
public sealed class CachedAzureCliCredential : TokenCredential
{
    private static readonly TimeSpan Margin = TimeSpan.FromMinutes(5);

    private readonly AzureCliCredential _inner = new();

    private readonly Lock _gate = new();

    private readonly Dictionary<string, Task<AccessToken>> _tokens = new(StringComparer.Ordinal);

    public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
        GetTokenAsync(requestContext, cancellationToken).AsTask().GetAwaiter().GetResult();

    public override async ValueTask<AccessToken> GetTokenAsync(
        TokenRequestContext requestContext, CancellationToken cancellationToken)
    {
        var key = string.Join(' ', requestContext.Scopes) + "|" + requestContext.TenantId;
        Task<AccessToken> fetch;
        lock (_gate)
        {
            if (!_tokens.TryGetValue(key, out fetch!) || !Usable(fetch))
            {
                // Not tied to one caller's token: other callers may be waiting for the same fetch.
                fetch = _inner.GetTokenAsync(requestContext, CancellationToken.None).AsTask();
                _tokens[key] = fetch;
            }
        }

        return await fetch.WaitAsync(cancellationToken);
    }

    /// <summary>A fetch still running, or a token that lives longer than the margin.</summary>
    private static bool Usable(Task<AccessToken> fetch) =>
        !fetch.IsCompleted
        || (fetch.IsCompletedSuccessfully && fetch.Result.ExpiresOn - Margin > DateTimeOffset.UtcNow);
}
