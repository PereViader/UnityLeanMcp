using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace UnityLeanMcp.Mcp;

public interface IUnitySocketTransport
{
    Task<string?> SendCommandAsync(int port, string projectRoot, string command, int timeoutSeconds = 10, CancellationToken cancellationToken = default);
    Task<bool> IsSocketReadyAsync(int port, string projectRoot, int timeoutSeconds = 2, CancellationToken cancellationToken = default);
}

public class UnitySocketTransport : IUnitySocketTransport
{
    private static readonly UTF8Encoding s_Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private readonly ILogger? _logger;

    public UnitySocketTransport(ILogger? logger = null)
    {
        _logger = logger;
    }

    public virtual Task<string?> SendCommandAsync(int port, string projectRoot, string command, int timeoutSeconds = 10, CancellationToken cancellationToken = default)
    {
        TimeSpan timeout = timeoutSeconds > 0 ? TimeSpan.FromSeconds(timeoutSeconds) : TimeSpan.Zero;
        return SendCommandWithTimeoutAsync(port, projectRoot, command, timeout, cancellationToken);
    }

    internal async Task<string?> SendCommandWithTimeoutAsync(int port, string projectRoot, string command, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        if (port <= 0 || port > 65535)
        {
            return null;
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (timeout > TimeSpan.Zero)
        {
            cts.CancelAfter(timeout);
        }

        try
        {
            using var client = new TcpClient { NoDelay = true };
            await client.ConnectAsync(IPAddress.Loopback, port, cts.Token);

            using var stream = client.GetStream();
            using var reader = new StreamReader(stream, Encoding.UTF8);
            using var writer = new StreamWriter(stream, s_Utf8NoBom) { AutoFlush = true };

            await writer.WriteLineAsync(UnityLeanMcp.ProjectCommandEnvelope.Encode(projectRoot, command).AsMemory(), cts.Token);
            string? line = await reader.ReadLineAsync(cts.Token);
            return line?.Trim();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger?.LogTrace(ex, "Socket command failed on port {Port}: {Command}", port, command);
            return null;
        }
    }

    public virtual async Task<bool> IsSocketReadyAsync(int port, string projectRoot, int timeoutSeconds = 2, CancellationToken cancellationToken = default)
    {
        string? response = await SendCommandAsync(port, projectRoot, "PING", timeoutSeconds, cancellationToken);
        return response == "PONG";
    }

    internal static async Task<string?> SendCommandWithCachedPortAsync(
        IUnityProcessManager processManager,
        IUnitySocketTransport socketTransport,
        string projectRoot,
        string command,
        int timeoutSeconds,
        CancellationToken cancellationToken)
    {
        int port = processManager.ReadPortFile();
        if (port <= 0 || port > 65535)
        {
            return null;
        }

        string? response;
        try
        {
            response = await socketTransport.SendCommandAsync(port, projectRoot, command, timeoutSeconds, cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or SocketException)
        {
            processManager.InvalidatePortCache(port);
            throw;
        }

        if (response != null)
        {
            return response;
        }

        processManager.InvalidatePortCache(port);
        int refreshedPort = processManager.ReadPortFile();
        if (refreshedPort <= 0 || refreshedPort > 65535 || refreshedPort == port)
        {
            if (refreshedPort > 0)
            {
                processManager.InvalidatePortCache(refreshedPort);
            }
            return null;
        }

        try
        {
            response = await socketTransport.SendCommandAsync(refreshedPort, projectRoot, command, timeoutSeconds, cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or SocketException)
        {
            processManager.InvalidatePortCache(refreshedPort);
            throw;
        }

        if (response == null)
        {
            processManager.InvalidatePortCache(refreshedPort);
        }

        return response;
    }
}
