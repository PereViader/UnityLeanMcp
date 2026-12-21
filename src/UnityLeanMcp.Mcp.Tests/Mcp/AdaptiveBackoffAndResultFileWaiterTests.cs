using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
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

        using var waiter = new ResultFileWaiter(target);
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
        using var waiter = new ResultFileWaiter(target);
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
        using var waiter = new ResultFileWaiter(target);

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
            PollIntervalMs = 500,
            RequireDurableResult = true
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
                PollIntervalMs = 500,
                RequireDurableResult = true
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
            PollIntervalMs = 10,
            RequireDurableResult = true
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
            PollIntervalMs = 10,
            RequireDurableResult = true
        };

        var result = await poller.PollOperationUntilTerminalAsync(spec, CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal("durable payload", result.Message);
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
}
