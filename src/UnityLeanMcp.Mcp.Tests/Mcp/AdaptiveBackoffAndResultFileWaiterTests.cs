using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol;
using Xunit;

namespace UnityLeanMcp.Mcp.Tests;

[Trait("Category", "Unit")]
public sealed class AdaptiveBackoffAndResultFileWaiterTests : IDisposable
{
    private readonly string _tempDir;

    public AdaptiveBackoffAndResultFileWaiterTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "unity_lean_mcp_waiter_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    [Theory]
    [InlineData(0, 500, 10)]
    [InlineData(1, 500, 25)]
    [InlineData(2, 500, 50)]
    [InlineData(3, 500, 100)]
    [InlineData(4, 500, 250)]
    [InlineData(5, 500, 500)]
    [InlineData(99, 500, 500)]
    [InlineData(3, 40, 40)]
    [InlineData(0, 0, 0)]
    public void AdaptiveBackoff_CalculatesExpectedDelays(int iteration, int maxIntervalMs, int expected)
    {
        Assert.Equal(expected, AdaptiveBackoff.CalculateDelayMs(iteration, maxIntervalMs));
    }

    [Fact]
    public async Task ResultFileWaiter_WakesPromptlyOnAtomicRename()
    {
        string target = Path.Combine(_tempDir, "unity_test_abc.json");
        string staging = Path.Combine(_tempDir, "unity_test_abc.tmp");

        using var pool = new ResultFileWatcherPool();
        using var waiter = pool.CreateWaiter(target);
        waiter.ConsumeSignal();

        var sw = Stopwatch.StartNew();
        Task waitTask = waiter.WaitAsync(5000, CancellationToken.None);

        await File.WriteAllTextAsync(staging, "{}");
        File.Move(staging, target, overwrite: true);

        await waitTask.WaitAsync(TimeSpan.FromSeconds(2));
        sw.Stop();

        Assert.True(sw.ElapsedMilliseconds < 2000, $"Expected prompt wake-up, took {sw.ElapsedMilliseconds} ms.");
    }

    [Fact]
    public async Task ResultFileWaiter_IgnoresUnrelatedFilesAndHonorsCancellation()
    {
        string target = Path.Combine(_tempDir, "unity_test_target.json");
        using var pool = new ResultFileWatcherPool();
        using var waiter = pool.CreateWaiter(target);
        waiter.ConsumeSignal();

        using var cts = new CancellationTokenSource(120);
        Task waitTask = waiter.WaitAsync(5000, cts.Token);

        await File.WriteAllTextAsync(Path.Combine(_tempDir, "unrelated.json"), "{}");

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waitTask);
    }

    [Fact]
    public async Task ResultFileWaiter_FallsBackWhenDirectoryMissing()
    {
        string target = Path.Combine(_tempDir, "missing", "unity_test_missing.json");
        using var pool = new ResultFileWatcherPool();
        using var waiter = pool.CreateWaiter(target);

        Assert.False(waiter.IsWatching);

        var sw = Stopwatch.StartNew();
        await waiter.WaitAsync(30, CancellationToken.None);
        sw.Stop();

        Assert.True(sw.ElapsedMilliseconds >= 15);
    }

    [Fact]
    public async Task ResultFileWatcherPool_SharesSingleWatcherAcrossSequentialAndConcurrentWaiters()
    {
        using var pool = new ResultFileWatcherPool();

        string targetA = Path.Combine(_tempDir, "unity_eval_a.json");
        string stagingA = Path.Combine(_tempDir, "unity_eval_a.tmp");
        string targetB = Path.Combine(_tempDir, "unity_eval_b.json");
        string stagingB = Path.Combine(_tempDir, "unity_eval_b.tmp");

        using (var waiterA = pool.CreateWaiter(targetA))
        using (var waiterB = pool.CreateWaiter(targetB))
        {
            Assert.True(waiterA.IsWatching);
            Assert.True(waiterB.IsWatching);
            Assert.Equal(1, pool.CreatedWatcherCount);
            Assert.Equal(1, pool.ActiveWatcherCount);

            waiterA.ConsumeSignal();
            waiterB.ConsumeSignal();

            Task waitA = waiterA.WaitAsync(5000, CancellationToken.None);
            using var ctsB = new CancellationTokenSource(120);
            Task waitB = waiterB.WaitAsync(5000, ctsB.Token);

            await File.WriteAllTextAsync(stagingA, "{}");
            File.Move(stagingA, targetA, overwrite: true);

            await waitA.WaitAsync(TimeSpan.FromSeconds(2));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waitB);
        }

        // Sequential reuse of the same shared watcher
        using (var waiterB2 = pool.CreateWaiter(targetB))
        {
            Assert.True(waiterB2.IsWatching);
            Assert.Equal(1, pool.CreatedWatcherCount);
            Assert.Equal(1, pool.ActiveWatcherCount);

            waiterB2.ConsumeSignal();
            Task waitB2 = waiterB2.WaitAsync(5000, CancellationToken.None);

            await File.WriteAllTextAsync(stagingB, "{}");
            File.Move(stagingB, targetB, overwrite: true);

            await waitB2.WaitAsync(TimeSpan.FromSeconds(2));
        }
    }

    [Fact]
    public async Task ResultFileWatcherPool_InvalidateAndRecreate_RecoversWithNewWatcher()
    {
        string subDir = Path.Combine(_tempDir, "sub_temp");
        Directory.CreateDirectory(subDir);
        string target1 = Path.Combine(subDir, "unity_refresh_1.json");
        string target2 = Path.Combine(subDir, "unity_refresh_2.json");
        string staging2 = Path.Combine(subDir, "unity_refresh_2.tmp");

        using var pool = new ResultFileWatcherPool();
        using (var w1 = pool.CreateWaiter(target1))
        {
            Assert.True(w1.IsWatching);
            Assert.Equal(1, pool.CreatedWatcherCount);
        }

        pool.InvalidateForFilePath(target1);
        Assert.Equal(0, pool.ActiveWatcherCount);

        Directory.Delete(subDir, recursive: true);
        Directory.CreateDirectory(subDir);

        using (var w2 = pool.CreateWaiter(target2))
        {
            Assert.True(w2.IsWatching);
            Assert.Equal(2, pool.CreatedWatcherCount);
            Assert.Equal(1, pool.ActiveWatcherCount);

            w2.ConsumeSignal();
            Task waitTask = w2.WaitAsync(5000, CancellationToken.None);

            await File.WriteAllTextAsync(staging2, "{}");
            File.Move(staging2, target2, overwrite: true);

            await waitTask.WaitAsync(TimeSpan.FromSeconds(2));
        }
    }

    [Fact]
    public async Task OperationPoller_AlreadyCompletedResult_ConsumesWithoutCreatingWatcherOrPollingSocket()
    {
        var pathResolver = new UnityPathResolver(_tempDir);
        string opId = "op_preexisting_" + Guid.NewGuid().ToString("N");
        string resultFile = pathResolver.GetResultFilePath(UnityOperationKind.Refresh, opId);
        Directory.CreateDirectory(Path.GetDirectoryName(resultFile)!);
        await File.WriteAllTextAsync(resultFile, $"{{\"operationId\":\"{opId}\",\"success\":true,\"message\":\"Already done\"}}");

        var pm = new StubProcessManager(pathResolver);
        var transport = new CountingStubTransport(_ => "COMPILING");
        using var poller = new OperationPoller(pm, pathResolver, transport, NullLogger.Instance);

        var spec = new OperationPollingSpec<UnityRefreshResult>
        {
            OperationId = opId,
            ResultFilePath = resultFile,
            IsMatch = r => r.OperationId == opId,
            PollCommand = $"POLL_REFRESH {opId}",
            PollIntervalMs = 500
        };

        var result = await poller.PollOperationUntilTerminalAsync(spec, CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal("Already done", result.Message);
        Assert.Equal(0, transport.CallCount);
        Assert.Equal(0, poller.WatcherPool.CreatedWatcherCount);
        Assert.False(File.Exists(resultFile));
    }

    [Fact]
    public async Task OperationPoller_FastOperationWithActiveWatcher_CompletesWithZeroSocketPollsAndReusesWatcher()
    {
        var pathResolver = new UnityPathResolver(_tempDir);
        Directory.CreateDirectory(Path.Combine(_tempDir, "Temp"));

        var pm = new StubProcessManager(pathResolver);
        var transport = new CountingStubTransport(_ => "RUNNING");
        using var poller = new OperationPoller(pm, pathResolver, transport, NullLogger.Instance);

        for (int i = 0; i < 3; i++)
        {
            string opId = $"op_fast_{i}_" + Guid.NewGuid().ToString("N");
            string resultFile = pathResolver.GetResultFilePath(UnityOperationKind.Eval, opId);
            string stagingFile = resultFile + ".tmp";
            string payload = $"{{\"operationId\":\"{opId}\",\"success\":true,\"message\":\"fast {i}\"}}";

            var spec = new OperationPollingSpec<UnityEvalResult>
            {
                OperationId = opId,
                ResultFilePath = resultFile,
                IsMatch = r => r.OperationId == opId,
                PollCommand = $"POLL_EVAL {opId}",
                PollIntervalMs = 500
            };

            Task<UnityEvalResult> pollTask = poller.PollOperationUntilTerminalAsync(spec, CancellationToken.None);

            // Publish promptly via atomic rename well within the 10ms initial watcher window
            await File.WriteAllTextAsync(stagingFile, payload);
            File.Move(stagingFile, resultFile, overwrite: true);

            var result = await pollTask.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(result.Success);
            Assert.Equal($"fast {i}", result.Message);
        }

        Assert.Equal(0, transport.CallCount);
        Assert.Equal(1, poller.WatcherPool.CreatedWatcherCount);
    }

    [Fact]
    public async Task OperationPoller_WhenWatcherUnavailable_PollsSocketImmediately()
    {
        string missingRoot = Path.Combine(_tempDir, "missing_project_" + Guid.NewGuid().ToString("N"));
        var pathResolver = new UnityPathResolver(missingRoot);
        var pm = new StubProcessManager(pathResolver);
        var transport = new CountingStubTransport(_ => "ERROR: immediate failure");
        using var poller = new OperationPoller(pm, pathResolver, transport, NullLogger.Instance);

        var spec = new OperationPollingSpec<UnityOperationResult>
        {
            OperationId = "op_fallback_1",
            ResultFilePath = Path.Combine(missingRoot, "Temp", "unity_eval_op_fallback_1.json"),
            IsMatch = r => r.OperationId == "op_fallback_1",
            PollCommand = "POLL_EVAL op_fallback_1",
            PollIntervalMs = 500
        };

        var result = await poller.PollOperationUntilTerminalAsync(spec, CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal("immediate failure", result.Message);
        Assert.Equal(1, transport.CallCount);
        Assert.Equal(0, poller.WatcherPool.CreatedWatcherCount);
    }

    [Fact]
    public async Task OperationPoller_NonTerminalPollTicks_DoNotRecheckResultFileInResolveTerminalState()
    {
        var pathResolver = new UnityPathResolver(_tempDir);
        Directory.CreateDirectory(Path.Combine(_tempDir, "Temp"));

        string opId = "op_nontick_" + Guid.NewGuid().ToString("N");
        string resultFile = pathResolver.GetResultFilePath(UnityOperationKind.Refresh, opId);
        // Seed a non-matching JSON file so every TryConsumeTerminalResult invokes IsMatch.
        await File.WriteAllTextAsync(resultFile, "{\"operationId\":\"different_op\",\"success\":true}");

        int isMatchCalls = 0;
        int polls = 0;
        var pm = new StubProcessManager(pathResolver);
        var transport = new CountingStubTransport(_ =>
        {
            int count = Interlocked.Increment(ref polls);
            if (count >= 3)
            {
                File.WriteAllText(resultFile, $"{{\"operationId\":\"{opId}\",\"success\":true,\"message\":\"done\"}}");
                return "SUCCESS";
            }
            return "COMPILING";
        });
        using var poller = new OperationPoller(pm, pathResolver, transport, NullLogger.Instance);

        var spec = new OperationPollingSpec<UnityRefreshResult>
        {
            OperationId = opId,
            ResultFilePath = resultFile,
            IsMatch = r =>
            {
                Interlocked.Increment(ref isMatchCalls);
                return r.OperationId == opId;
            },
            PollCommand = $"POLL_REFRESH {opId}",
            PollIntervalMs = 10
        };

        var result = await poller.PollOperationUntilTerminalAsync(spec, CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal(3, polls);
        // Expected IsMatch calls:
        //   1 (pre-waiter fast check)
        // + 1 (iteration 0 pre-wait check)
        // + 1 (iteration 0 post-wait check)
        // + 0 (poll 1 COMPILING -> no redundant check in ResolveTerminalStateAsync)
        // + 1 (iteration 1 check)
        // + 0 (poll 2 COMPILING -> no redundant check in ResolveTerminalStateAsync)
        // + 1 (iteration 2 check)
        // + 1 (poll 3 SUCCESS -> checks durable result file and matches)
        // Total = 6 (before optimization, polls 1 and 2 each added an extra check -> 8)
        Assert.True(isMatchCalls <= 6, $"Expected no redundant TryConsumeTerminalResult on non-terminal ticks, saw {isMatchCalls} IsMatch calls.");
    }

    [Fact]
    public async Task OperationPoller_WhenSocketReturnsError_StillPrefersDurableResultFile()
    {
        var pathResolver = new UnityPathResolver(_tempDir);
        Directory.CreateDirectory(Path.Combine(_tempDir, "Temp"));

        string opId = "op_durable_wins_" + Guid.NewGuid().ToString("N");
        string resultFile = pathResolver.GetResultFilePath(UnityOperationKind.Eval, opId);

        var pm = new StubProcessManager(pathResolver);
        var transport = new CountingStubTransport(_ =>
        {
            File.WriteAllText(resultFile, $"{{\"operationId\":\"{opId}\",\"success\":true,\"message\":\"durable payload\"}}");
            return "ERROR: transient socket error";
        });
        using var poller = new OperationPoller(pm, pathResolver, transport, NullLogger.Instance);

        var spec = new OperationPollingSpec<UnityEvalResult>
        {
            OperationId = opId,
            ResultFilePath = resultFile,
            IsMatch = r => r.OperationId == opId,
            PollCommand = $"POLL_EVAL {opId}",
            PollIntervalMs = 10
        };

        var result = await poller.PollOperationUntilTerminalAsync(spec, CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal("durable payload", result.Message);
    }

    [Fact]
    public async Task OperationPoller_SuccessWithoutDurableResult_ContinuesPollingUntilDurableFileAppears()
    {
        var pathResolver = new UnityPathResolver(_tempDir);
        Directory.CreateDirectory(Path.Combine(_tempDir, "Temp"));

        string opId = "op_durable_required_" + Guid.NewGuid().ToString("N");
        string resultFile = pathResolver.GetResultFilePath(UnityOperationKind.Eval, opId);

        int polls = 0;
        var pm = new StubProcessManager(pathResolver);
        var transport = new CountingStubTransport(_ =>
        {
            int count = Interlocked.Increment(ref polls);
            if (count == 1)
            {
                return $"SUCCESS {{\"operationId\":\"{opId}\",\"success\":true,\"message\":\"uncorrelated\"}}";
            }

            File.WriteAllText(resultFile, $"{{\"operationId\":\"{opId}\",\"success\":true,\"message\":\"durable\"}}");
            return "SUCCESS";
        });
        using var poller = new OperationPoller(pm, pathResolver, transport, NullLogger.Instance);

        var spec = new OperationPollingSpec<UnityEvalResult>
        {
            OperationId = opId,
            ResultFilePath = resultFile,
            IsMatch = r => r.OperationId == opId,
            PollCommand = $"POLL_EVAL {opId}",
            PollIntervalMs = 10
        };

        var result = await poller.PollOperationUntilTerminalAsync(spec, CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal("durable", result.Message);
        Assert.Equal(2, polls);
        Assert.False(File.Exists(resultFile));
    }

    private sealed class CountingStubTransport : IUnitySocketTransport
    {
        private readonly Func<string, string?> _handler;
        private int _callCount;

        public CountingStubTransport(Func<string, string?> handler) => _handler = handler;

        public int CallCount => Volatile.Read(ref _callCount);

        public Task<string?> SendCommandAsync(int port, string projectRoot, string command, int timeoutSeconds = 10, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _callCount);
            return Task.FromResult(_handler(command));
        }

        public Task<bool> IsSocketReadyAsync(int port, string projectRoot, int timeoutSeconds = 2, CancellationToken cancellationToken = default)
            => Task.FromResult(true);
    }

    [Fact]
    public async Task WaitForSocketReadinessAsync_UsesAdaptiveBackoff_CompletesPromptlyWhenSocketBecomesReady()
    {
        string unityTemp = Path.Combine(_tempDir, "Temp");
        Directory.CreateDirectory(unityTemp);
        string portFile = Path.Combine(unityTemp, "unity_lean_mcp_port.txt");

        bool socketReady = false;
        var transport = new StubSocketTransport((_, _, cmd, _, _) =>
        {
            if (!Volatile.Read(ref socketReady)) return Task.FromResult<string?>(null);
            if (cmd == "PING") return Task.FromResult<string?>("PONG");
            if (cmd.StartsWith("POLL_REFRESH", StringComparison.Ordinal)) return Task.FromResult<string?>("READY");
            return Task.FromResult<string?>(null);
        });

        var resolver = new UnityPathResolver(_tempDir);
        var processManager = new UnityProcessManager(resolver, NullLogger<UnityProcessManager>.Instance, socketTransport: transport);

        using var proc = Process.GetCurrentProcess();
        long readyAt = 0;
        Task signalReady = Task.Run(async () =>
        {
            await Task.Delay(50);
            await File.WriteAllTextAsync(portFile, "55555");
            Volatile.Write(ref socketReady, true);
            Volatile.Write(ref readyAt, Stopwatch.GetTimestamp());
        });

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await processManager.WaitForSocketReadinessAsync(proc, cts.Token);
        long completedAt = Stopwatch.GetTimestamp();
        await signalReady;

        double postReadyLagMs = (completedAt - Volatile.Read(ref readyAt)) * 1000.0 / Stopwatch.Frequency;
        Assert.True(
            postReadyLagMs < 500,
            $"Expected adaptive backoff readiness detection well under 1000ms flat sleep, lag was {postReadyLagMs:F1} ms.");
    }

    [Fact]
    public async Task DispatchMutatingCommandAsync_WhenTransientNullResponse_UsesAdaptiveBackoffInsteadOfFlatPollInterval()
    {
        Directory.CreateDirectory(Path.Combine(_tempDir, "Temp"));
        var resolver = new UnityPathResolver(_tempDir);
        int evalAttempts = 0;

        var transport = new StubSocketTransport((_, _, cmd, _, _) =>
        {
            if (cmd.StartsWith("REFRESH ", StringComparison.Ordinal) && cmd.EndsWith(" SKIP_PLAYMODE", StringComparison.Ordinal))
                return Task.FromResult<string?>("PLAYMODE");
            if (cmd.StartsWith("EVAL ", StringComparison.Ordinal))
            {
                if (Interlocked.Increment(ref evalAttempts) == 1)
                {
                    return Task.FromResult<string?>(null);
                }

                string opId = cmd.Split(' ')[1];
                string resultPath = resolver.GetResultFilePath(UnityOperationKind.Eval, opId);
                File.WriteAllText(resultPath, $"{{\"operationId\":\"{opId}\",\"success\":true,\"payload\":\"42\"}}");
                return Task.FromResult<string?>("SUCCESS 42");
            }

            return Task.FromResult<string?>(null);
        });

        var client = new UnityClient(
            new StubRunningProcessManager(resolver),
            resolver,
            NullLogger<UnityClient>.Instance,
            socketTransport: transport,
            options: new UnityClientOptions(PollIntervalMs: 1000));

        var sw = Stopwatch.StartNew();
        UnityEvalResult result = await client.EvalAsync("1 + 1");
        sw.Stop();

        Assert.True(result.Success, result.Message);
        Assert.Equal(2, evalAttempts);
        Assert.True(
            sw.ElapsedMilliseconds < 500,
            $"Expected adaptive reconnect retry well under 1000ms PollIntervalMs, took {sw.ElapsedMilliseconds} ms.");
    }

    [Fact]
    public async Task GetCoverageAsync_WhenTransientNullResponse_UsesAdaptiveBackoffInsteadOfFlatPollInterval()
    {
        Directory.CreateDirectory(Path.Combine(_tempDir, "Temp"));
        var resolver = new UnityPathResolver(_tempDir);
        int attempts = 0;

        var transport = new StubSocketTransport((_, _, cmd, _, _) =>
        {
            if (cmd.StartsWith("GET_COVERAGE ", StringComparison.Ordinal))
            {
                if (Interlocked.Increment(ref attempts) == 1)
                {
                    return Task.FromResult<string?>(null);
                }

                return Task.FromResult<string?>("SUCCESS {\"files\":[]}");
            }

            return Task.FromResult<string?>(null);
        });

        var client = new UnityClient(
            new StubRunningProcessManager(resolver),
            resolver,
            NullLogger<UnityClient>.Instance,
            socketTransport: transport,
            options: new UnityClientOptions(PollIntervalMs: 1000));

        var sw = Stopwatch.StartNew();
        CoverageResult result = await client.GetCoverageAsync(["Assets/Scripts/Foo.cs"]);
        sw.Stop();

        Assert.True(result.Success, result.Message);
        Assert.Equal(2, attempts);
        Assert.True(
            sw.ElapsedMilliseconds < 500,
            $"Expected adaptive reconnect retry well under 1000ms PollIntervalMs, took {sw.ElapsedMilliseconds} ms.");
    }

    [Fact]
    public void CalculateBusyPollDelayMs_ForTestDrain_StaysAtInitialIntervalBeforeRamping()
    {
        for (int i = 0; i < UnityClient.TestDrainFastPollIterations; i++)
        {
            Assert.Equal(10, UnityClient.CalculateBusyPollDelayMs(i, i, isTestDrainPoll: true, pollIntervalMs: 500));
        }

        Assert.Equal(25, UnityClient.CalculateBusyPollDelayMs(10, 10, isTestDrainPoll: true, pollIntervalMs: 500));
        Assert.Equal(50, UnityClient.CalculateBusyPollDelayMs(11, 11, isTestDrainPoll: true, pollIntervalMs: 500));
        Assert.Equal(100, UnityClient.CalculateBusyPollDelayMs(12, 12, isTestDrainPoll: true, pollIntervalMs: 500));
        Assert.Equal(250, UnityClient.CalculateBusyPollDelayMs(13, 13, isTestDrainPoll: true, pollIntervalMs: 500));
        Assert.Equal(500, UnityClient.CalculateBusyPollDelayMs(14, 14, isTestDrainPoll: true, pollIntervalMs: 500));

        // Respects smaller PollIntervalMs
        Assert.Equal(5, UnityClient.CalculateBusyPollDelayMs(0, 0, isTestDrainPoll: true, pollIntervalMs: 5));

        // Non-test-drain follows standard adaptive backoff
        Assert.Equal(10, UnityClient.CalculateBusyPollDelayMs(0, 0, isTestDrainPoll: false, pollIntervalMs: 500));
        Assert.Equal(25, UnityClient.CalculateBusyPollDelayMs(1, 0, isTestDrainPoll: false, pollIntervalMs: 500));
        Assert.Equal(50, UnityClient.CalculateBusyPollDelayMs(2, 0, isTestDrainPoll: false, pollIntervalMs: 500));
    }

    [Fact]
    public async Task WaitForActiveOperationAsync_WhenBusyTransitionsToReady_ReturnsImmediatelyWithoutPacingDelay()
    {
        Directory.CreateDirectory(Path.Combine(_tempDir, "Temp"));
        var resolver = new UnityPathResolver(_tempDir);
        int coverageAttempts = 0;
        int busyPolls = 0;
        long readyReturnedAt = 0;
        long retryReceivedAt = 0;

        var transport = new StubSocketTransport((_, _, cmd, _, _) =>
        {
            if (cmd.StartsWith("GET_COVERAGE ", StringComparison.Ordinal))
            {
                if (Interlocked.Increment(ref coverageAttempts) == 1)
                {
                    return Task.FromResult<string?>("BUSY test foreign_op");
                }

                Volatile.Write(ref retryReceivedAt, Stopwatch.GetTimestamp());
                return Task.FromResult<string?>("SUCCESS {\"files\":[]}");
            }

            if (cmd == "POLL_REFRESH")
            {
                if (Interlocked.Increment(ref busyPolls) <= 3)
                {
                    return Task.FromResult<string?>("BUSY test foreign_op");
                }

                Volatile.Write(ref readyReturnedAt, Stopwatch.GetTimestamp());
                return Task.FromResult<string?>("READY");
            }

            return Task.FromResult<string?>(null);
        });

        var client = new UnityClient(
            new StubRunningProcessManager(resolver),
            resolver,
            NullLogger<UnityClient>.Instance,
            socketTransport: transport,
            options: new UnityClientOptions(PollIntervalMs: 1000));

        CoverageResult result = await client.GetCoverageAsync(["Assets/Scripts/Foo.cs"]);

        Assert.True(result.Success, result.Message);
        Assert.Equal(2, coverageAttempts);
        Assert.Equal(4, busyPolls);

        double postReadyMs = (Volatile.Read(ref retryReceivedAt) - Volatile.Read(ref readyReturnedAt)) * 1000.0 / Stopwatch.Frequency;
        Assert.True(
            postReadyMs < UnityClient.ReadyRetryPacingCapMs,
            $"Expected zero-sleep immediate return after BUSY -> READY transition (under {UnityClient.ReadyRetryPacingCapMs}ms cap), took {postReadyMs:F1} ms.");
    }

    [Fact]
    public async Task WaitForActiveOperationAsync_WhenInitiallyReadyAfterRampedBackoff_CapsPacingDelay()
    {
        Assert.InRange(UnityClient.ReadyRetryPacingCapMs, 10, 25);

        Directory.CreateDirectory(Path.Combine(_tempDir, "Temp"));
        var resolver = new UnityPathResolver(_tempDir);
        int coverageAttempts = 0;
        int readyPolls = 0;
        long lastReadyReturnedAt = 0;
        long finalRetryReceivedAt = 0;

        var transport = new StubSocketTransport((_, _, cmd, _, _) =>
        {
            if (cmd.StartsWith("GET_COVERAGE ", StringComparison.Ordinal))
            {
                int attempt = Interlocked.Increment(ref coverageAttempts);
                if (attempt <= 6)
                {
                    // Simulates external Test Runner: command returns BUSY test while POLL_REFRESH reports READY.
                    return Task.FromResult<string?>("BUSY test");
                }

                Volatile.Write(ref finalRetryReceivedAt, Stopwatch.GetTimestamp());
                return Task.FromResult<string?>("SUCCESS {\"files\":[]}");
            }

            if (cmd == "POLL_REFRESH")
            {
                Interlocked.Increment(ref readyPolls);
                Volatile.Write(ref lastReadyReturnedAt, Stopwatch.GetTimestamp());
                return Task.FromResult<string?>("READY");
            }

            return Task.FromResult<string?>(null);
        });

        var client = new UnityClient(
            new StubRunningProcessManager(resolver),
            resolver,
            NullLogger<UnityClient>.Instance,
            socketTransport: transport,
            options: new UnityClientOptions(PollIntervalMs: 1000));

        var sw = Stopwatch.StartNew();
        CoverageResult result = await client.GetCoverageAsync(["Assets/Scripts/Foo.cs"]);
        sw.Stop();

        Assert.True(result.Success, result.Message);
        Assert.Equal(7, coverageAttempts);
        Assert.Equal(6, readyPolls);

        double postReadyMs = (Volatile.Read(ref finalRetryReceivedAt) - Volatile.Read(ref lastReadyReturnedAt)) * 1000.0 / Stopwatch.Frequency;
        Assert.True(
            postReadyMs >= 5,
            $"Expected capped pacing delay when first probe is already READY, took {postReadyMs:F1} ms.");
        Assert.True(
            postReadyMs < 500,
            $"Expected capped post-READY pacing delay well under 1000ms PollIntervalMs, took {postReadyMs:F1} ms.");
        Assert.True(
            sw.ElapsedMilliseconds < 1000,
            $"Expected 6 capped READY retries to complete well under 1000ms, took {sw.ElapsedMilliseconds} ms.");
    }

    [Fact]
    public async Task WaitForActiveOperationAsync_DuringTestDrain_PollsTightlyWithoutBackoffOvershoot()
    {
        Directory.CreateDirectory(Path.Combine(_tempDir, "Temp"));
        var resolver = new UnityPathResolver(_tempDir);
        int coverageAttempts = 0;
        int pollCount = 0;
        long readyReturnedAt = 0;
        long retryReceivedAt = 0;

        var transport = new StubSocketTransport((_, _, cmd, _, _) =>
        {
            if (cmd.StartsWith("GET_COVERAGE ", StringComparison.Ordinal))
            {
                if (Interlocked.Increment(ref coverageAttempts) == 1)
                {
                    return Task.FromResult<string?>("BUSY test");
                }

                Volatile.Write(ref retryReceivedAt, Stopwatch.GetTimestamp());
                return Task.FromResult<string?>("SUCCESS {\"files\":[]}");
            }

            if (cmd == "POLL_REFRESH")
            {
                if (Interlocked.Increment(ref pollCount) <= 6)
                {
                    return Task.FromResult<string?>("BUSY test");
                }

                Volatile.Write(ref readyReturnedAt, Stopwatch.GetTimestamp());
                return Task.FromResult<string?>("READY");
            }

            return Task.FromResult<string?>(null);
        });

        var client = new UnityClient(
            new StubRunningProcessManager(resolver),
            resolver,
            NullLogger<UnityClient>.Instance,
            socketTransport: transport,
            options: new UnityClientOptions(PollIntervalMs: 1000));

        var sw = Stopwatch.StartNew();
        CoverageResult result = await client.GetCoverageAsync(["Assets/Scripts/Foo.cs"]);
        sw.Stop();

        Assert.True(result.Success, result.Message);
        Assert.Equal(2, coverageAttempts);
        Assert.Equal(7, pollCount);

        // Standard AdaptiveBackoff across 6 busy polls with PollIntervalMs=1000 would sleep
        // 10 + 25 + 50 + 100 + 250 + 1000 = 1435ms; tight drain polling stays at 10ms per poll.
        Assert.True(
            sw.ElapsedMilliseconds < 500,
            $"Expected tight BUSY test drain polling well under 500ms, took {sw.ElapsedMilliseconds} ms.");

        double postReadyMs = (Volatile.Read(ref retryReceivedAt) - Volatile.Read(ref readyReturnedAt)) * 1000.0 / Stopwatch.Frequency;
        Assert.True(
            postReadyMs < UnityClient.ReadyRetryPacingCapMs,
            $"Expected immediate return on BUSY test -> READY transition, took {postReadyMs:F1} ms.");
    }

    private sealed class StubSocketTransport(Func<int, string, string, int, CancellationToken, Task<string?>> handler) : IUnitySocketTransport
    {
        public async Task<bool> IsSocketReadyAsync(int port, string projectRoot, int timeoutSeconds = 2, CancellationToken cancellationToken = default)
        {
            string? resp = await handler(port, projectRoot, "PING", timeoutSeconds, cancellationToken);
            return resp == "PONG";
        }

        public Task<string?> SendCommandAsync(int port, string projectRoot, string command, int timeoutSeconds = 10, CancellationToken cancellationToken = default)
            => handler(port, projectRoot, command, timeoutSeconds, cancellationToken);
    }

    private sealed class StubRunningProcessManager(IUnityPathResolver pathResolver) : IUnityProcessManager
    {
        public IUnityPathResolver PathResolver => pathResolver;
        public IUnityExecutableLocator ExecutableLocator => throw new NotImplementedException();
        public void PurgeOperationState() { }
        public string? FindUnityExecutable() => null;
        public string? GetProjectEditorVersion() => null;
        public Task<bool> IsSocketReadyAsync(int timeoutSeconds = 2, CancellationToken cancellationToken = default) => Task.FromResult(true);
        public Task<string?> ProbeSocketCommandAsync(string command, int timeoutSeconds = 2, CancellationToken cancellationToken = default) => Task.FromResult<string?>(null);
        public int ReadPortFile() => 55555;
        public void InvalidatePortCache(int port) { }
        public bool IsUnityRunning(out int? pid) { pid = 12345; return true; }
        public string GetUnityMode(int? pid = null) => "Batchmode";
        public Task EnsureUnityRunningAsync(IProgress<ProgressNotificationValue>? progress = null, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<bool> StopUnityAsync(bool force = false, CancellationToken cancellationToken = default) => Task.FromResult(true);
    }
}
