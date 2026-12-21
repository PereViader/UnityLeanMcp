using System;
using System.Threading;
using UnityEditor;
using Xunit;

namespace UnityLeanMcp.Mcp.Tests;

[Trait("Category", "Unit")]
[Collection("CommandGate")]
public sealed class EditorWakeUpSchedulerTests : IDisposable
{
    public EditorWakeUpSchedulerTests()
    {
        ResetState();
    }

    public void Dispose()
    {
        ResetState();
    }

    private static void ResetState()
    {
        EditorWakeUpScheduler.Shutdown();
        EditorWakeUpScheduler.TickActionOverride = null!;
        EditorWakeUpScheduler.PulseIntervalMs = EditorWakeUpScheduler.DefaultPulseIntervalMs;
        UnityLeanMcpDispatcher.Clear();
        UnityCommandGate.ForceReset();
        UnityLeanMcpCompilationTracker.IsCompiling = false;
        UnityLeanMcpCompilationTracker.CompilationInProgress = false;
    }

    [Fact]
    public void IdleByDefault_DoesNotStartPulse()
    {
        EditorWakeUpScheduler.EnsureInitialized();

        Assert.False(EditorWakeUpScheduler.HasActiveWork());
        Assert.False(EditorWakeUpScheduler.IsPulseActive);
    }

    [Fact]
    public void DispatcherEnqueue_SignalsImmediatelyAndStopsWhenDrained()
    {
        int ticks = 0;
        EditorWakeUpScheduler.TickActionOverride = () => Interlocked.Increment(ref ticks);
        EditorWakeUpScheduler.PulseIntervalMs = 5000;
        EditorWakeUpScheduler.EnsureInitialized();

        UnityLeanMcpDispatcher.Enqueue(() => { });

        Assert.True(EditorWakeUpScheduler.HasActiveWork());
        Assert.True(EditorWakeUpScheduler.IsPulseActive);
        Assert.Equal(1, Volatile.Read(ref ticks));

        UnityLeanMcpDispatcher.Update();

        Assert.False(EditorWakeUpScheduler.HasActiveWork());
        Assert.False(EditorWakeUpScheduler.IsPulseActive);
    }

    [Fact]
    public void CleanupDrain_KeepsPulseActiveAndChainsUpdatesUntilCleared()
    {
        int ticks = 0;
        EditorWakeUpScheduler.TickActionOverride = () => Interlocked.Increment(ref ticks);
        EditorWakeUpScheduler.PulseIntervalMs = 5000;
        EditorWakeUpScheduler.EnsureInitialized();

        EditorWakeUpScheduler.SetTestRunnerCleanupDraining(true);
        Assert.True(EditorWakeUpScheduler.IsPulseActive);
        Assert.True(EditorWakeUpScheduler.ShouldChainUpdates());

        int beforeTick = Volatile.Read(ref ticks);
        EditorApplication.Tick();
        Assert.Equal(beforeTick + 1, Volatile.Read(ref ticks));

        EditorWakeUpScheduler.SetTestRunnerCleanupDraining(false);
        Assert.False(EditorWakeUpScheduler.IsPulseActive);
        Assert.False(EditorWakeUpScheduler.ShouldChainUpdates());
    }

    [Fact]
    public void ShouldChainUpdates_SkipsIdleAsyncEvalAndActiveCompilation()
    {
        EditorWakeUpScheduler.PulseIntervalMs = 5000;
        EditorWakeUpScheduler.TickActionOverride = () => { };
        EditorWakeUpScheduler.EnsureInitialized();

        UnityCommandGate.SetSnapshot(new ActiveOperationSnapshot(OperationKinds.Eval, "op1", OperationStatus.Executing));
        Assert.True(EditorWakeUpScheduler.IsPulseActive);
        Assert.False(EditorWakeUpScheduler.ShouldChainUpdates());

        UnityCommandGate.SetSnapshot(new ActiveOperationSnapshot(OperationKinds.Refresh, "op2", OperationStatus.Refreshing));
        UnityLeanMcpCompilationTracker.IsCompiling = true;
        Assert.False(EditorWakeUpScheduler.ShouldChainUpdates());

        UnityLeanMcpCompilationTracker.IsCompiling = false;
        Assert.True(EditorWakeUpScheduler.ShouldChainUpdates());

        UnityCommandGate.SetSnapshot(new ActiveOperationSnapshot(OperationKinds.Test, "op3", OperationStatus.Executing));
        Assert.True(EditorWakeUpScheduler.ShouldChainUpdates());
    }

    [Fact]
    public void Shutdown_StopsPulseAndSuppressesTicks_UntilReinitialized()
    {
        int ticks = 0;
        EditorWakeUpScheduler.TickActionOverride = () => Interlocked.Increment(ref ticks);
        EditorWakeUpScheduler.PulseIntervalMs = 5000;
        EditorWakeUpScheduler.EnsureInitialized();

        UnityCommandGate.SetSnapshot(new ActiveOperationSnapshot(OperationKinds.Test, "op1", OperationStatus.Executing));
        Assert.True(EditorWakeUpScheduler.IsPulseActive);

        EditorWakeUpScheduler.Shutdown();
        Assert.False(EditorWakeUpScheduler.IsPulseActive);

        int afterShutdown = Volatile.Read(ref ticks);
        EditorWakeUpScheduler.RequestImmediateTick();
        EditorApplication.Tick();
        Assert.Equal(afterShutdown, Volatile.Read(ref ticks));

        // Simulate reload recovery with an active snapshot still present.
        EditorWakeUpScheduler.EnsureInitialized();
        Assert.True(EditorWakeUpScheduler.IsPulseActive);
        Assert.True(Volatile.Read(ref ticks) > afterShutdown);
    }

    [Fact]
    public void ShouldChainUpdates_DoesNotSpinDuringPendingResultRetryThrottleWindow()
    {
        int previousThrottle = UnityCommandGate.RetryThrottleMs;
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        string previousProjectRoot = UnityLeanMcpPaths.ProjectRoot;
        Directory.CreateDirectory(root);
        try
        {
            UnityLeanMcpPaths.ProjectRoot = root;
            Directory.CreateDirectory(UnityLeanMcpPaths.TempDir);
            EditorWakeUpScheduler.PulseIntervalMs = 5000;
            EditorWakeUpScheduler.TickActionOverride = () => { };
            EditorWakeUpScheduler.EnsureInitialized();

            UnityCommandGate.RetryThrottleMs = 5000;
            UnityCommandGate.WriteAtomicHook = (_, _, _) => throw new IOException("locked");
            Assert.Equal(BeginGateResult.Started, UnityCommandGate.TryBegin(OperationKinds.Eval, "throttled-op", OperationStatus.Executing, out _));
            UnityCommandGate.PublishResult(OperationKinds.Eval, "throttled-op", Path.Combine(root, "result.json"), "{}");

            Assert.True(PendingResultPublisher.HasAnyPendingResult);
            Assert.True(EditorWakeUpScheduler.HasActiveWork());
            Assert.True(EditorWakeUpScheduler.IsPulseActive);
            Assert.False(EditorWakeUpScheduler.ShouldChainUpdates());

            UnityCommandGate.RetryThrottleMs = 0;
            Assert.True(EditorWakeUpScheduler.ShouldChainUpdates());
        }
        finally
        {
            UnityCommandGate.WriteAtomicHook = null;
            UnityCommandGate.RetryThrottleMs = previousThrottle;
            UnityCommandGate.ForceReset();
            UnityLeanMcpPaths.ProjectRoot = previousProjectRoot;
            try { Directory.Delete(root, true); } catch { }
        }
    }
}
