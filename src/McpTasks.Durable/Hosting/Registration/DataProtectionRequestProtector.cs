using McpTasks.Durable.Hosting.Contracts;
using Microsoft.AspNetCore.DataProtection;

namespace McpTasks.Durable.Hosting.Registration;

/// <summary>The protector behind <c>UseDataProtection()</c>: ASP.NET Core Data Protection.</summary>
/// <remarks>HST-041</remarks>
internal sealed class DataProtectionRequestProtector(IDataProtectionProvider dataProtection) : IMcpTaskRequestProtector
{
    /// <summary>The purpose string; unchanged so that already stored requests stay readable.</summary>
    public const string Purpose = "McpTasks.Durable.TaskRequest";

    private readonly IDataProtector _protector = dataProtection.CreateProtector(Purpose);

    public ValueTask<byte[]> ProtectAsync(ReadOnlyMemory<byte> plain, CancellationToken cancellationToken) =>
        ValueTask.FromResult(_protector.Protect(plain.ToArray()));

    public ValueTask<byte[]> UnprotectAsync(ReadOnlyMemory<byte> stored, CancellationToken cancellationToken) =>
        ValueTask.FromResult(_protector.Unprotect(stored.ToArray()));
}
