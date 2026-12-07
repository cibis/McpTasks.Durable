using System.Security.Cryptography;

namespace McpTasks.Durable.Storage.Contracts;

/// <summary>Creates the random identifiers of tasks and instances.</summary>
/// <remarks>STO-005</remarks>
internal static class StorageIds
{
    /// <summary>
    /// A new <c>task_id</c>: 128 bits from the cryptographic random generator. Not
    /// <see cref="Guid.NewGuid"/>, which fixes six bits for the UUID version and variant.
    /// </summary>
    /// <remarks>STO-005</remarks>
    public static Guid NewTaskId()
    {
        Span<byte> bytes = stackalloc byte[16];
        RandomNumberGenerator.Fill(bytes);
        return new Guid(bytes, bigEndian: true);
    }

    /// <summary>
    /// A new random (version 4) <c>instance_id</c>. Called once per registration: at process start,
    /// and again when a fenced instance registers anew. Never persisted for reuse.
    /// </summary>
    /// <remarks>STO-005</remarks>
    public static Guid NewInstanceId() => Guid.NewGuid();
}
