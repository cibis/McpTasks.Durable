using Microsoft.AspNetCore.DataProtection.Repositories;

namespace McpTasks.Sample.Authenticated;

/// <summary>The Data Protection key ring in the task database, whichever database that is.</summary>
/// <remarks>REF-024, REF-040</remarks>
internal interface IKeyRingStore : IXmlRepository
{
    /// <summary>Creates the key store and lets the application use it. Safe to repeat.</summary>
    public Task CreateStoreAsync(CancellationToken cancellationToken);
}
