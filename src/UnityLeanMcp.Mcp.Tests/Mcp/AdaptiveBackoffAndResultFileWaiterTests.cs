using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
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

        var sw = Stopwatch.StartNew();
        await waiter.WaitAsync(30, CancellationToken.None);
        sw.Stop();

        Assert.True(sw.ElapsedMilliseconds >= 15);
    }
}
