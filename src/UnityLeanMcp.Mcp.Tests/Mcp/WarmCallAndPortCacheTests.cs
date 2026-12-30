using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol;
using Xunit;

namespace UnityLeanMcp.Mcp.Tests;

[Trait("Category", "Unit")]
public sealed class WarmCallAndPortCacheTests
{
    [Fact]
    public async Task WarmRefreshAsync_DoesNotSendPingOrCallEnsureUnityRunningAsync()
    {
        using var ctx = WarmTestContext.Create();

        var result = await ctx.Client.RefreshAsync(cancellationToken: CancellationToken.None);

        Assert.True(result.Success, result.Message);
        Assert.Equal(0, ctx.ProcessManager.EnsureRunningCalls);
        Assert.DoesNotContain(ctx.Transport.Commands, c => c == "PING");
        Assert.Single(ctx.Transport.Commands, c => c.StartsWith("REFRESH ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task WarmEvalAsync_EditMode_DoesNotSendPingOrCallEnsureUnityRunningAsync()
    {
        using var ctx = WarmTestContext.Create();

        var result = await ctx.Client.EvalAsync("return 42;", cancellationToken: CancellationToken.None);

        Assert.True(result.Success, result.Message);
        Assert.Equal(0, ctx.ProcessManager.EnsureRunningCalls);
        Assert.DoesNotContain(ctx.Transport.Commands, c => c == "PING");
        Assert.Equal(2, ctx.Transport.Commands.Count);
        Assert.StartsWith("REFRESH ", ctx.Transport.Commands[0], StringComparison.Ordinal);
        Assert.EndsWith(" SKIP_PLAYMODE", ctx.Transport.Commands[0], StringComparison.Ordinal);
        Assert.StartsWith("EVAL ", ctx.Transport.Commands[1], StringComparison.Ordinal);
    }

    [Fact]
    public async Task WarmRunTestsAsync_DoesNotSendPingOrCallEnsureUnityRunningAsync()
    {
        using var ctx = WarmTestContext.Create();

        var result = await ctx.Client.RunTestsAsync(
            testNames: null,
            groupNames: null,
            categoryNames: null,
            assemblyNames: null,
            mode: "editmode",
            cancellationToken: CancellationToken.None);

        Assert.True(result.Success, result.Message);
        Assert.Equal(0, ctx.ProcessManager.EnsureRunningCalls);
        Assert.DoesNotContain(ctx.Transport.Commands, c => c == "PING");
        Assert.Equal(2, ctx.Transport.Commands.Count);
        Assert.StartsWith("REFRESH ", ctx.Transport.Commands[0], StringComparison.Ordinal);
        Assert.StartsWith("RUN_TESTS ", ctx.Transport.Commands[1], StringComparison.Ordinal);
    }

    [Fact]
    public async Task ColdRefreshAsync_CallsEnsureUnityRunningAsyncLazilyAndCompletes()
    {
        using var ctx = WarmTestContext.Create(initiallyStarted: false);

        var result = await ctx.Client.RefreshAsync(cancellationToken: CancellationToken.None);

        Assert.True(result.Success, result.Message);
        Assert.Equal(1, ctx.ProcessManager.EnsureRunningCalls);
        Assert.Single(ctx.Transport.Commands, c => c.StartsWith("REFRESH ", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(typeof(FileNotFoundException), "Unity executable not found")]
    [InlineData(typeof(InvalidOperationException), "Failed to launch Unity")]
    public async Task ColdRefreshAsync_WhenEnsureUnityRunningAsyncThrows_ReturnsFailedResult(
        Type exceptionType,
        string expectedMessage)
    {
        using var ctx = WarmTestContext.Create(initiallyStarted: false);
        ctx.ProcessManager.EnsureRunningException = (Exception)Activator.CreateInstance(exceptionType, expectedMessage)!;

        var result = await ctx.Client.RefreshAsync(cancellationToken: CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal(expectedMessage, result.Message);
        Assert.Equal(1, ctx.ProcessManager.EnsureRunningCalls);
    }

    [Fact]
    public void ReadPortFile_CachesValidPortInMemory_UntilInvalidated()
    {
        string tempDir = CreateTempProjectDir();
        try
        {
            var pm = new UnityProcessManager(tempDir, NullLogger<UnityProcessManager>.Instance);
            File.WriteAllText(pm.PathResolver.PortFile, "45123");

            Assert.Equal(45123, pm.ReadPortFile());

            // Delete file on disk: cached port is still served without disk I/O.
            File.Delete(pm.PathResolver.PortFile);
            Assert.Equal(45123, pm.ReadPortFile());

            // Mismatched port invalidation does not clear the newer cached port.
            pm.InvalidatePortCache(9999);
            Assert.Equal(45123, pm.ReadPortFile());

            // Matching port invalidation clears the cache and forces a disk re-read.
            pm.InvalidatePortCache(45123);
            Assert.Equal(0, pm.ReadPortFile());

            File.WriteAllText(pm.PathResolver.PortFile, "45999");
            Assert.Equal(45999, pm.ReadPortFile());
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [Fact]
    public async Task ProbeSocketCommandAsync_WhenCachedPortFailsAndPortFileUpdated_InvalidatesAndRetriesNewPort()
    {
        string tempDir = CreateTempProjectDir();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var listener1 = new TcpListener(IPAddress.Loopback, 0);
        listener1.Start();
        int port1 = ((IPEndPoint)listener1.LocalEndpoint).Port;

        var listener2 = new TcpListener(IPAddress.Loopback, 0);
        listener2.Start();
        int port2 = ((IPEndPoint)listener2.LocalEndpoint).Port;

        Task server1 = RunEchoServerAsync(listener1, tempDir, "READY", cts.Token);
        Task server2 = RunEchoServerAsync(listener2, tempDir, "READY", cts.Token);

        try
        {
            var pm = new UnityProcessManager(tempDir, NullLogger<UnityProcessManager>.Instance);
            File.WriteAllText(pm.PathResolver.PortFile, port1.ToString());

            // Warm the cache on port1.
            Assert.Equal("READY", await pm.ProbeSocketCommandAsync("POLL_REFRESH", 2, cts.Token));
            Assert.Equal(port1, pm.ReadPortFile());

            // Stop server1 and switch PortFile to port2 (simulating Editor reload/restart on a new port).
            listener1.Stop();
            File.WriteAllText(pm.PathResolver.PortFile, port2.ToString());

            // Next probe must invalidate stale port1, re-read port2, and succeed immediately.
            string? response = await pm.ProbeSocketCommandAsync("POLL_REFRESH", 2, cts.Token);
            Assert.Equal("READY", response);
            Assert.Equal(port2, pm.ReadPortFile());
        }
        finally
        {
            cts.Cancel();
            listener1.Stop();
            listener2.Stop();
            try { await Task.WhenAll(server1, server2); } catch { }
            TryDeleteDir(tempDir);
        }
    }

    [Fact]
    public async Task ProbeSocketCommandAsync_WhenRecycledPortBelongsToWrongProject_InvalidatesAndRecovers()
    {
        string tempDir = CreateTempProjectDir();
        string otherProjectDir = CreateTempProjectDir();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var wrongProjectListener = new TcpListener(IPAddress.Loopback, 0);
        wrongProjectListener.Start();
        int wrongPort = ((IPEndPoint)wrongProjectListener.LocalEndpoint).Port;

        var rightProjectListener = new TcpListener(IPAddress.Loopback, 0);
        rightProjectListener.Start();
        int rightPort = ((IPEndPoint)rightProjectListener.LocalEndpoint).Port;

        Task wrongServer = RunEchoServerAsync(wrongProjectListener, otherProjectDir, "READY", cts.Token);
        Task rightServer = RunEchoServerAsync(rightProjectListener, tempDir, "READY", cts.Token);

        try
        {
            var pm = new UnityProcessManager(tempDir, NullLogger<UnityProcessManager>.Instance);
            File.WriteAllText(pm.PathResolver.PortFile, wrongPort.ToString());
            // Prime cache with wrongPort before PortFile is updated to rightPort.
            Assert.Equal(wrongPort, pm.ReadPortFile());
            File.WriteAllText(pm.PathResolver.PortFile, rightPort.ToString());

            // Command sent to wrongPort receives PROJECT_MISMATCH (treated as null transport miss),
            // invalidating cache and recovering on rightPort.
            string? response = await pm.ProbeSocketCommandAsync("POLL_REFRESH", 2, cts.Token);
            Assert.Equal("READY", response);
            Assert.Equal(rightPort, pm.ReadPortFile());
        }
        finally
        {
            cts.Cancel();
            wrongProjectListener.Stop();
            rightProjectListener.Stop();
            try { await Task.WhenAll(wrongServer, rightServer); } catch { }
            TryDeleteDir(tempDir);
            TryDeleteDir(otherProjectDir);
        }
    }

    [Fact]
    public async Task CancelOperationAsync_WhenCachedPortReturnsProjectMismatch_InvalidatesAndReachesRealEditor()
    {
        string tempDir = CreateTempProjectDir();
        string otherProjectDir = CreateTempProjectDir();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var wrongListener = new TcpListener(IPAddress.Loopback, 0);
        wrongListener.Start();
        int wrongPort = ((IPEndPoint)wrongListener.LocalEndpoint).Port;

        var rightListener = new TcpListener(IPAddress.Loopback, 0);
        rightListener.Start();
        int rightPort = ((IPEndPoint)rightListener.LocalEndpoint).Port;

        int rightCancelCount = 0;
        Task wrongServer = RunEchoServerAsync(wrongListener, otherProjectDir, "READY", cts.Token);
        Task rightServer = Task.Run(async () =>
        {
            while (!cts.Token.IsCancellationRequested)
            {
                TcpClient tcp;
                try { tcp = await rightListener.AcceptTcpClientAsync(cts.Token); }
                catch { break; }

                _ = Task.Run(async () =>
                {
                    using (tcp)
                    using (var stream = tcp.GetStream())
                    using (var reader = new StreamReader(stream, Encoding.UTF8))
                    using (var writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true })
                    {
                        string? raw = await reader.ReadLineAsync(cts.Token);
                        if (raw == null || !UnityLeanMcp.ProjectCommandEnvelope.TryDecode(raw, tempDir, out string cmd))
                        {
                            await writer.WriteLineAsync("PROJECT_MISMATCH".AsMemory(), cts.Token);
                            return;
                        }

                        if (cmd.StartsWith("CANCEL_OPERATION ", StringComparison.Ordinal))
                        {
                            Interlocked.Increment(ref rightCancelCount);
                            await writer.WriteLineAsync("CANCELLED".AsMemory(), cts.Token);
                        }
                    }
                }, cts.Token);
            }
        });

        try
        {
            var pm = new UnityProcessManager(tempDir, NullLogger<UnityProcessManager>.Instance);
            File.WriteAllText(pm.PathResolver.PortFile, wrongPort.ToString());
            Assert.Equal(wrongPort, pm.ReadPortFile());
            File.WriteAllText(pm.PathResolver.PortFile, rightPort.ToString());

            using var poller = new OperationPoller(pm, pm.PathResolver, new UnitySocketTransport());
            await poller.CancelOperationAsync("op-123", "eval", cts.Token);

            Assert.Equal(1, rightCancelCount);
            Assert.Equal(rightPort, pm.ReadPortFile());
        }
        finally
        {
            cts.Cancel();
            wrongListener.Stop();
            rightListener.Stop();
            try { await Task.WhenAll(wrongServer, rightServer); } catch { }
            TryDeleteDir(tempDir);
            TryDeleteDir(otherProjectDir);
        }
    }

    [Fact]
    public async Task SendCommandAsync_ClosedLoopbackPort_FailsFastWithConnectTimeout()
    {
        var tempListener = new TcpListener(IPAddress.Loopback, 0);
        tempListener.Start();
        int closedPort = ((IPEndPoint)tempListener.LocalEndpoint).Port;
        tempListener.Stop();

        var transport = new UnitySocketTransport();
        var sw = Stopwatch.StartNew();
        string? response = await transport.SendCommandAsync(closedPort, Path.GetTempPath(), "PING", timeoutSeconds: 10);
        sw.Stop();

        Assert.Null(response);
        Assert.True(sw.ElapsedMilliseconds < 800,
            $"Expected fast closed-port failure (<800ms), got {sw.ElapsedMilliseconds}ms.");
    }

    [Fact]
    public async Task IsSocketReadyAsync_WhenPortMissingOrStale_ShortCircuitsOrRetriesUpdatedPort()
    {
        string tempDir = CreateTempProjectDir();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int livePort = ((IPEndPoint)listener.LocalEndpoint).Port;
        Task server = RunEchoServerAsync(listener, tempDir, "PONG", cts.Token);

        try
        {
            var pm = new UnityProcessManager(tempDir, NullLogger<UnityProcessManager>.Instance);

            // Missing port file short-circuits cleanly without error.
            Assert.False(await pm.IsSocketReadyAsync(2, cts.Token));

            // Prime cache with an unused port, then point PortFile at the live server.
            var unusedListener = new TcpListener(IPAddress.Loopback, 0);
            unusedListener.Start();
            int deadPort = ((IPEndPoint)unusedListener.LocalEndpoint).Port;
            unusedListener.Stop();

            File.WriteAllText(pm.PathResolver.PortFile, deadPort.ToString());
            Assert.Equal(deadPort, pm.ReadPortFile());
            File.WriteAllText(pm.PathResolver.PortFile, livePort.ToString());

            Assert.True(await pm.IsSocketReadyAsync(2, cts.Token));
            Assert.Equal(livePort, pm.ReadPortFile());
        }
        finally
        {
            cts.Cancel();
            listener.Stop();
            try { await server; } catch { }
            TryDeleteDir(tempDir);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WaitForSocketReadinessAsync_ProbesPollRefreshDirectlyWithoutRedundantPing(bool withStartedProcess)
    {
        string tempDir = CreateTempProjectDir();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var receivedCommands = new ConcurrentQueue<string>();

        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;

        Task server = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                TcpClient tcp;
                try { tcp = await listener.AcceptTcpClientAsync(cts.Token); }
                catch { break; }

                _ = Task.Run(async () =>
                {
                    using (tcp)
                    using (var stream = tcp.GetStream())
                    using (var reader = new StreamReader(stream, Encoding.UTF8))
                    using (var writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true })
                    {
                        string? raw = await reader.ReadLineAsync(cts.Token);
                        if (raw == null || !UnityLeanMcp.ProjectCommandEnvelope.TryDecode(raw, tempDir, out string line))
                            return;

                        receivedCommands.Enqueue(line);
                        if (line == "POLL_REFRESH")
                        {
                            await writer.WriteLineAsync("READY".AsMemory(), cts.Token);
                        }
                        else if (line == "PING")
                        {
                            await writer.WriteLineAsync("PONG".AsMemory(), cts.Token);
                        }
                    }
                }, cts.Token);
            }
        });

        try
        {
            var pm = new UnityProcessManager(tempDir, NullLogger<UnityProcessManager>.Instance);
            File.WriteAllText(pm.PathResolver.PortFile, port.ToString());

            if (withStartedProcess)
            {
                using var current = Process.GetCurrentProcess();
                await pm.WaitForSocketReadinessAsync(current, cts.Token);
            }
            else
            {
                await pm.WaitForSocketReadinessAsync(null, cts.Token);
            }

            string[] commands = receivedCommands.ToArray();
            Assert.Single(commands);
            Assert.Equal("POLL_REFRESH", commands[0]);
        }
        finally
        {
            cts.Cancel();
            listener.Stop();
            try { await server; } catch { }
            TryDeleteDir(tempDir);
        }
    }

    private static Task RunEchoServerAsync(TcpListener listener, string expectedProjectRoot, string reply, CancellationToken ct) =>
        Task.Run(async () =>
        {
            while (!ct.IsCancellationRequested)
            {
                TcpClient tcp;
                try { tcp = await listener.AcceptTcpClientAsync(ct); }
                catch { break; }

                _ = Task.Run(async () =>
                {
                    using (tcp)
                    using (var stream = tcp.GetStream())
                    using (var reader = new StreamReader(stream, Encoding.UTF8))
                    using (var writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true })
                    {
                        string? raw = await reader.ReadLineAsync(ct);
                        if (raw == null || !UnityLeanMcp.ProjectCommandEnvelope.TryDecode(raw, expectedProjectRoot, out _))
                        {
                            await writer.WriteLineAsync("PROJECT_MISMATCH".AsMemory(), ct);
                            return;
                        }

                        await writer.WriteLineAsync(reply.AsMemory(), ct);
                    }
                }, ct);
            }
        });

    private static string CreateTempProjectDir()
    {
        string dir = Path.Combine(Path.GetTempPath(), "unity_warm_cache_test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(dir, "Temp"));
        return dir;
    }

    private static void TryDeleteDir(string dir)
    {
        try { Directory.Delete(dir, recursive: true); } catch { }
    }

    private sealed class WarmTestContext : IDisposable
    {
        private readonly string _root;
        public CountingEnsureProcessManager ProcessManager { get; }
        public WarmRecordingTransport Transport { get; }
        public UnityClient Client { get; }

        private WarmTestContext(bool initiallyStarted)
        {
            _root = CreateTempProjectDir();
            var resolver = new UnityPathResolver(_root);
            ProcessManager = new CountingEnsureProcessManager(resolver, initiallyStarted);
            Transport = new WarmRecordingTransport(resolver);
            Client = new UnityClient(ProcessManager, resolver, NullLogger<UnityClient>.Instance, Transport);
        }

        public static WarmTestContext Create(bool initiallyStarted = true) => new(initiallyStarted);

        public void Dispose() => TryDeleteDir(_root);
    }

    private sealed class CountingEnsureProcessManager : IUnityProcessManager
    {
        private bool _started;

        public CountingEnsureProcessManager(IUnityPathResolver pathResolver, bool initiallyStarted)
        {
            PathResolver = pathResolver;
            _started = initiallyStarted;
        }

        public int EnsureRunningCalls { get; private set; }
        public Exception? EnsureRunningException { get; set; }

        public IUnityPathResolver PathResolver { get; }
        public IUnityExecutableLocator ExecutableLocator => throw new NotSupportedException();
        public bool IsUnityRunning(out int? processId) { processId = _started ? 4242 : null; return _started; }
        public string GetUnityMode(int? pid = null) => "Batchmode";
        public int ReadPortFile() => _started ? 12345 : 0;
        public void InvalidatePortCache(int failedPort = 0) { }
        public Task<bool> StopUnityAsync(bool force = false, CancellationToken cancellationToken = default) => Task.FromResult(true);
        public void PurgeOperationState() { }

        public Task EnsureUnityRunningAsync(IProgress<ProgressNotificationValue>? progress = null, CancellationToken cancellationToken = default)
        {
            EnsureRunningCalls++;
            if (EnsureRunningException != null)
            {
                throw EnsureRunningException;
            }
            _started = true;
            return Task.CompletedTask;
        }
    }

    private sealed class WarmRecordingTransport : IUnitySocketTransport
    {
        private readonly IUnityPathResolver _resolver;
        public List<string> Commands { get; } = new();

        public WarmRecordingTransport(IUnityPathResolver resolver) => _resolver = resolver;

        public Task<string?> SendCommandAsync(
            int port,
            string projectRoot,
            string command,
            int timeoutSeconds = 10,
            CancellationToken cancellationToken = default)
        {
            Commands.Add(command);

            if (command == "POLL_REFRESH")
            {
                return Task.FromResult<string?>("READY");
            }

            if (command.StartsWith("REFRESH ", StringComparison.Ordinal))
            {
                string opId = command.Split(' ', StringSplitOptions.RemoveEmptyEntries)[1];
                File.WriteAllText(
                    _resolver.GetResultFilePath(UnityOperationKind.Refresh, opId),
                    JsonSerializer.Serialize(new UnityRefreshResult { OperationId = opId, Success = true }));
                return Task.FromResult<string?>("REFRESHING");
            }

            if (command.StartsWith("EVAL ", StringComparison.Ordinal))
            {
                string opId = command.Split(' ', 3)[1];
                File.WriteAllText(
                    _resolver.GetResultFilePath(UnityOperationKind.Eval, opId),
                    JsonSerializer.Serialize(new UnityEvalResult { OperationId = opId, Success = true, Payload = "42" }));
                return Task.FromResult<string?>("RUNNING");
            }

            if (command.StartsWith("RUN_TESTS ", StringComparison.Ordinal))
            {
                string opId = command.Split(' ', 3)[1];
                File.WriteAllText(
                    _resolver.GetResultFilePath(UnityOperationKind.Test, opId),
                    JsonSerializer.Serialize(new UnityTestRunResult { RunId = opId, Success = true, ResultState = "Passed", PassCount = 1 }));
                return Task.FromResult<string?>("RUNNING");
            }

            throw new InvalidOperationException($"Unexpected command: {command}");
        }

        public Task<bool> IsSocketReadyAsync(
            int port,
            string projectRoot,
            int timeoutSeconds = 2,
            CancellationToken cancellationToken = default)
        {
            Commands.Add("PING");
            return Task.FromResult(true);
        }
    }
}
