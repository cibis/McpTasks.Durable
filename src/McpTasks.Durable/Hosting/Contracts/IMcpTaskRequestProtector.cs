namespace McpTasks.Durable.Hosting.Contracts;

/// <summary>
/// Protects the stored request of a task (tool name, arguments, owner) before it is written and
/// unprotects it when it is read. Optional: without one, requests are stored as plain JSON. A host
/// uses the ready-made one with <see cref="DurableTasksOptions.UseDataProtection"/>, or registers its own
/// (for example one that calls a key vault); a registered one wins over the option, whether it is
/// registered before or after <c>WithDurableTasks</c>.
/// </summary>
/// <remarks>
/// Every instance of the deployment must be able to unprotect what any instance protected. When an
/// instance has a protector it also refuses requests stored in the plain format, so
/// <see cref="UnprotectAsync"/> is what guarantees that only the library wrote the request.
/// HST-040, HST-041.
/// </remarks>
public interface IMcpTaskRequestProtector
{
    /// <summary>Protects <paramref name="plain"/> for storage.</summary>
    /// <param name="plain">The request as UTF-8 JSON.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The bytes to store.</returns>
    /// <remarks>HST-040</remarks>
    public ValueTask<byte[]> ProtectAsync(ReadOnlyMemory<byte> plain, CancellationToken cancellationToken);

    /// <summary>Reverses <see cref="ProtectAsync"/>.</summary>
    /// <param name="stored">The stored bytes.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The request as UTF-8 JSON.</returns>
    /// <exception cref="System.Security.Cryptography.CryptographicException">
    /// Throw (or any exception) when <paramref name="stored"/> is not authentic: modified, or not
    /// protected by this deployment. Never return data that failed authentication.
    /// </exception>
    /// <remarks>HST-040</remarks>
    public ValueTask<byte[]> UnprotectAsync(ReadOnlyMemory<byte> stored, CancellationToken cancellationToken);
}
