using System.Text.Json;
using System.Text.Json.Nodes;
using McpTasks.Durable.Hosting.Contracts;
using McpTasks.Durable.Storage.Contracts;

namespace McpTasks.Durable.Protocol.Replay;

/// <summary>
/// The stored request: the parameters of the call and the owner, as JSON. Protected with the
/// <see cref="IMcpTaskRequestProtector"/> when one is in use, plain UTF-8 JSON otherwise.
/// </summary>
/// <remarks>PRO-009, PRO-052, PRO-071</remarks>
internal sealed class RequestCipher(IServiceProvider services)
{
    /// <summary>The stored <c>tool_version</c> of a request protected by the protector.</summary>
    public const string ProtectedFormat = "1";

    /// <summary>The stored <c>tool_version</c> of a request stored as plain UTF-8 JSON.</summary>
    public const string PlainFormat = "2";

    // Resolved on first use; null when no protector is in use (the service is optional).
    private readonly Lazy<IMcpTaskRequestProtector?> _protector =
        new(() => services.GetService(typeof(IMcpTaskRequestProtector)) as IMcpTaskRequestProtector);

    /// <summary>The format this instance writes and accepts.</summary>
    public string Format => _protector.Value is null ? PlainFormat : ProtectedFormat;

    public async ValueTask<byte[]> EncryptAsync(McpTaskOwner owner, JsonObject call, CancellationToken cancellationToken)
    {
        var stored = new JsonObject
        {
            ["issuer"] = owner.Issuer,
            ["subject"] = owner.Subject,
            ["params"] = call.DeepClone(),
        };
        var plain = JsonSerializer.SerializeToUtf8Bytes<JsonNode>(stored);
        return _protector.Value is { } protector
            ? await protector.ProtectAsync(plain, cancellationToken).ConfigureAwait(false)
            : plain;
    }

    /// <exception cref="InvalidOperationException">The request is in a format this instance is not configured for, or does not hold a call.</exception>
    /// <exception cref="System.Security.Cryptography.CryptographicException">The request cannot be decrypted.</exception>
    public async ValueTask<StoredCall> DecryptAsync(ClaimedTask task, CancellationToken cancellationToken)
    {
        var protector = _protector.Value;
        var expected = protector is null ? PlainFormat : ProtectedFormat;
        if (task.ToolVersion != expected)
        {
            var configured = protector is null
                ? $"no request protector (it stores and reads format '{PlainFormat}', plain JSON)"
                : $"a request protector (it stores and reads format '{ProtectedFormat}', protected)";
            throw new InvalidOperationException(
                $"The stored request has format '{task.ToolVersion}', but this instance is configured with {configured}. "
                + "Drain the queue before switching request protection on or off.");
        }

        var bytes = protector is null
            ? task.Request.ToArray()
            : await protector.UnprotectAsync(task.Request, cancellationToken).ConfigureAwait(false);

        var stored = JsonNode.Parse(bytes);
        if (stored is JsonObject request
            && request["issuer"] is JsonValue issuer
            && request["subject"] is JsonValue subject
            && request["params"] is JsonObject call)
        {
            request.Remove("params");
            return new StoredCall(new McpTaskOwner(issuer.GetValue<string>(), subject.GetValue<string>()), call);
        }

        throw new InvalidOperationException("The stored request does not hold a call and its owner.");
    }
}
