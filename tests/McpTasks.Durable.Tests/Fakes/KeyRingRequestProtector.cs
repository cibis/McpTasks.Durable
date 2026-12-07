using McpTasks.Durable.Hosting.Contracts;
using Microsoft.AspNetCore.DataProtection;

namespace McpTasks.Durable.Tests.Fakes;

/// <summary>
/// A request protector on a Data Protection key ring, for the protocol tests that run without Hosting
/// (Hosting's own one is internal to it). Same purpose string as HST-041.
/// </summary>
internal sealed class KeyRingRequestProtector(IDataProtectionProvider provider) : IMcpTaskRequestProtector
{
    private readonly IDataProtector _protector = provider.CreateProtector("McpTasks.Durable.TaskRequest");

    public ValueTask<byte[]> ProtectAsync(ReadOnlyMemory<byte> plain, CancellationToken cancellationToken) =>
        ValueTask.FromResult(_protector.Protect(plain.ToArray()));

    public ValueTask<byte[]> UnprotectAsync(ReadOnlyMemory<byte> stored, CancellationToken cancellationToken) =>
        ValueTask.FromResult(_protector.Unprotect(stored.ToArray()));
}

/// <summary>A protector that records its calls and reverses the bytes, to prove it is the one called.</summary>
internal sealed class RecordingRequestProtector : IMcpTaskRequestProtector
{
    public int Protected { get; private set; }

    public int Unprotected { get; private set; }

    public ValueTask<byte[]> ProtectAsync(ReadOnlyMemory<byte> plain, CancellationToken cancellationToken)
    {
        Protected++;
        var bytes = plain.ToArray();
        Array.Reverse(bytes);
        return ValueTask.FromResult(bytes);
    }

    public ValueTask<byte[]> UnprotectAsync(ReadOnlyMemory<byte> stored, CancellationToken cancellationToken)
    {
        Unprotected++;
        var bytes = stored.ToArray();
        Array.Reverse(bytes);
        return ValueTask.FromResult(bytes);
    }
}
