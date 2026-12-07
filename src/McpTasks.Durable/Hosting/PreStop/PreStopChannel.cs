using System.IO.Pipes;
using System.Net.Sockets;
using McpTasks.Durable.Hosting.Contracts;
using Microsoft.Extensions.Hosting;

namespace McpTasks.Durable.Hosting.PreStop;

/// <summary>
/// The local endpoint between <c>prestop</c> and the running server, and its internal protocol: the
/// client sends <see cref="DrainRequest"/>, the server starts the drain and answers
/// <see cref="Acknowledgement"/>. On Windows a named pipe; elsewhere .NET implements the same
/// streams over a Unix domain socket when the name is a full path. Both ends accept only the current
/// user.
/// </summary>
/// <remarks>HST-033, HST-037</remarks>
internal static class PreStopChannel
{
    public const byte DrainRequest = 1;

    public const byte Acknowledgement = 2;

    private const PipeOptions Options = PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly;

    /// <summary>The configured pipe name or socket path, or the one derived from the application name.</summary>
    public static string ResolveEndpoint(DurableTasksOptions options, IHostEnvironment environment)
    {
        if (!string.IsNullOrWhiteSpace(options.PreStopEndpoint))
        {
            // A relative socket path must not depend on how the stream class treats it.
            return OperatingSystem.IsWindows()
                ? options.PreStopEndpoint
                : Path.GetFullPath(options.PreStopEndpoint);
        }

        var name = $"mcptasks-{environment.ApplicationName}";

        return OperatingSystem.IsWindows() ? name : Path.Combine(Path.GetTempPath(), name + ".sock");
    }

    /// <summary>Starts listening. Throws when the endpoint cannot be opened or is in use.</summary>
    public static async Task<NamedPipeServerStream> ListenAsync(string endpoint, CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindows())
        {
            // The server stream removes whatever is at the path, also a live server's socket.
            await EnsureSocketPathIsFreeAsync(endpoint, cancellationToken).ConfigureAwait(false);
        }

        // One instance: on Windows a second server on the same name fails here.
        var server = new NamedPipeServerStream(
            endpoint,
            PipeDirection.InOut,
            maxNumberOfServerInstances: 1,
            PipeTransmissionMode.Byte,
            Options);

        if (!OperatingSystem.IsWindows())
        {
            // The stream rejects other users on accept; the file mode, which would follow the umask,
            // keeps them from connecting at all.
            try
            {
                File.SetUnixFileMode(endpoint, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
            catch
            {
                await server.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }

        return server;
    }

    /// <summary>Asks the server to start its drain and returns once it has acknowledged.</summary>
    public static async Task RequestDrainAsync(string endpoint, CancellationToken cancellationToken)
    {
        var client = new NamedPipeClientStream(".", endpoint, PipeDirection.InOut, Options);
        await using (client.ConfigureAwait(false))
        {
            await client.ConnectAsync(cancellationToken).ConfigureAwait(false);

            var message = new[] { DrainRequest };
            await client.WriteAsync(message, cancellationToken).ConfigureAwait(false);
            await client.FlushAsync(cancellationToken).ConfigureAwait(false);

            await client.ReadExactlyAsync(message, cancellationToken).ConfigureAwait(false);
            if (message[0] != Acknowledgement)
            {
                throw new InvalidDataException("The server did not acknowledge the drain request.");
            }
        }
    }

    private static async Task EnsureSocketPathIsFreeAsync(string path, CancellationToken cancellationToken)
    {
        var file = new FileInfo(path);
        if (!file.Exists)
        {
            return;
        }

        // A socket file is empty. Never remove a file with content.
        if (file.Length > 0)
        {
            throw new IOException($"'{path}' exists and is not a socket.");
        }

        using var probe = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            await probe.ConnectAsync(new UnixDomainSocketEndPoint(path), cancellationToken).ConfigureAwait(false);
        }
        catch (SocketException exception) when (exception.SocketErrorCode == SocketError.ConnectionRefused)
        {
            // Left over: nothing listens.
            File.Delete(path);
            return;
        }

        throw new IOException($"Another server already listens on '{path}'.");
    }
}
