using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol;
using Xunit;

namespace UnityLeanMcp.Mcp.Tests;

[Trait("Category", "Unit")]
public sealed class AutoRefreshEfficiencyTests
{
    [Fact]
    public async Task EvalAsync_AlwaysRefreshesBeforeEvaluation()
    {
        using var context = TestContext.Create();

        var result = await context.Client.EvalAsync("return 42;", cancellationToken: CancellationToken.None);

        Assert.True(result.Success);
        Assert.False(result.RefreshSkippedDueToPlayMode);
        int refreshIndex = context.Transport.Commands.FindIndex(c => c.StartsWith("REFRESH ", StringComparison.Ordinal));
        int evalIndex = context.Transport.Commands.FindIndex(c => c.StartsWith("EVAL ", StringComparison.Ordinal));
        Assert.True(refreshIndex >= 0);
        Assert.True(evalIndex > refreshIndex);
    }

    [Fact]
    public async Task EvalAsync_WhenConcurrentEvalOwnsGateInPlayMode_WaitsAndPreservesPlayMode()
    {
        using var context = TestContext.Create();
        context.Transport.IsPlayMode = true;
        context.Transport.PendingRefreshBusyResponses = 1;

        var result = await context.Client.EvalAsync("return 42;", cancellationToken: CancellationToken.None);

        Assert.True(result.Success);
        Assert.True(result.RefreshSkippedDueToPlayMode);
        Assert.Contains(context.Transport.Commands, c => c.EndsWith(" SKIP_PLAYMODE", StringComparison.Ordinal));
        Assert.DoesNotContain(context.Transport.Commands, c =>
            c.StartsWith("REFRESH ", StringComparison.Ordinal) &&
            !c.EndsWith(" SKIP_PLAYMODE", StringComparison.Ordinal));
        Assert.Contains(context.Transport.Commands, c => c.StartsWith("EVAL ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task EvalAsync_WhenInPlayMode_SkipsRefreshAndEvaluatesDirectly()
    {
        using var context = TestContext.Create();
        context.Transport.IsPlayMode = true;

        var result = await context.Client.EvalAsync("return 42;", cancellationToken: CancellationToken.None);

        Assert.True(result.Success);
        Assert.True(result.RefreshSkippedDueToPlayMode);
        Assert.Single(context.Transport.Commands, c => c.StartsWith("REFRESH ", StringComparison.Ordinal) && c.EndsWith(" SKIP_PLAYMODE", StringComparison.Ordinal));
        Assert.Contains(context.Transport.Commands, c => c.StartsWith("EVAL ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task EvalAsync_WhenBusyPlayMode_RefreshesBeforeEvaluating()
    {
        using var context = TestContext.Create();
        context.Transport.AvailabilityResponse = "READY";
        context.Transport.PendingRefreshBusyPlayModeResponses = 1;

        var result = await context.Client.EvalAsync("return 42;", cancellationToken: CancellationToken.None);

        Assert.True(result.Success);
        Assert.False(result.RefreshSkippedDueToPlayMode);
        int refreshIndex = context.Transport.Commands.FindIndex(c => c.StartsWith("REFRESH ", StringComparison.Ordinal));
        int evalIndex = context.Transport.Commands.FindIndex(c => c.StartsWith("EVAL ", StringComparison.Ordinal));
        Assert.True(refreshIndex >= 0);
        Assert.True(evalIndex > refreshIndex);
    }

    [Fact]
    public async Task RunTestsAsync_AlwaysRefreshesBeforeTests()
    {
        // Unity can return READY before its external-file watcher has reported
        // a changed test source. The test command must not use that snapshot
        // as permission to execute the old compiled test assembly.
        using var context = TestContext.Create();

        var result = await context.Client.RunTestsAsync(
            testNames: null,
            groupNames: null,
            categoryNames: null,
            assemblyNames: null,
            mode: "editmode",
            cancellationToken: CancellationToken.None);

        Assert.True(result.Success);
        int refreshIndex = context.Transport.Commands.FindIndex(c => c.StartsWith("REFRESH ", StringComparison.Ordinal));
        int testIndex = context.Transport.Commands.FindIndex(c => c.StartsWith("RUN_TESTS ", StringComparison.Ordinal));
        Assert.True(refreshIndex >= 0);
        Assert.True(testIndex > refreshIndex);
    }

    [Fact]
    public async Task EvalAsync_WhenCompilationStartsAfterRefresh_WaitsForTheRefreshResult()
    {
        using var context = TestContext.Create();
        context.Transport.PendingCompilationPolls = 1;

        var result = await context.Client.EvalAsync("return 7;", cancellationToken: CancellationToken.None);

        Assert.True(result.Success);
        Assert.Contains(context.Transport.Commands, c => c.StartsWith("REFRESH ", StringComparison.Ordinal));
        Assert.Contains(context.Transport.Commands, c => c.StartsWith("POLL_REFRESH ", StringComparison.Ordinal));
        Assert.Contains(context.Transport.Commands, c => c.StartsWith("EVAL ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task EvalAsync_WhenPlayModeExitsAndCompilationStartsDuringDispatch_ClearsRefreshSkippedDueToPlayMode()
    {
        using var context = TestContext.Create();
        context.Transport.IsPlayMode = true;
        context.Transport.PendingEvalCompilingResponses = 1;

        var result = await context.Client.EvalAsync("return 42;", cancellationToken: CancellationToken.None);

        Assert.True(result.Success);
        Assert.False(result.RefreshSkippedDueToPlayMode);
        int firstEvalIndex = context.Transport.Commands.FindIndex(c => c.StartsWith("EVAL ", StringComparison.Ordinal));
        int refreshIndex = context.Transport.Commands.FindIndex(c => c.StartsWith("REFRESH ", StringComparison.Ordinal) && !c.EndsWith(" SKIP_PLAYMODE", StringComparison.Ordinal));
        int secondEvalIndex = context.Transport.Commands.FindLastIndex(c => c.StartsWith("EVAL ", StringComparison.Ordinal));
        Assert.True(firstEvalIndex >= 0);
        Assert.True(refreshIndex > firstEvalIndex);
        Assert.True(secondEvalIndex > refreshIndex);
    }

    [Fact]
    public async Task EvalAsync_WhenPlayModeExitsAndDispatchRefreshFails_ClearsRefreshSkippedDueToPlayMode()
    {
        using var context = TestContext.Create();
        context.Transport.IsPlayMode = true;
        context.Transport.PendingEvalCompilingResponses = 1;
        context.Transport.RefreshShouldFail = true;

        var result = await context.Client.EvalAsync("return 42;", cancellationToken: CancellationToken.None);

        Assert.False(result.Success);
        Assert.False(result.RefreshSkippedDueToPlayMode);
        Assert.Contains(context.Transport.Commands, c => c.StartsWith("REFRESH ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RunTestsAsync_WhenImmediateResultFileExists_ConsumesViaPollerDeletesFileAndReportsFinalProgress()
    {
        using var context = TestContext.Create();
        var reports = new List<ProgressNotificationValue>();
        var progress = new RecordingProgress(reports);

        var result = await context.Client.RunTestsAsync(
            testNames: null,
            groupNames: null,
            categoryNames: null,
            assemblyNames: null,
            mode: "editmode",
            progress: progress,
            cancellationToken: CancellationToken.None);

        Assert.True(result.Success);
        Assert.NotNull(context.Transport.LastTestResultPath);
        Assert.False(File.Exists(context.Transport.LastTestResultPath));
        Assert.DoesNotContain(context.Transport.Commands, c => c.StartsWith("POLL_TESTS ", StringComparison.Ordinal));
        Assert.Contains(reports, r => r.Message == "Tests finished: 1 passed.");
    }

    [Theory]
    [InlineData(false, "CompileError")]
    [InlineData(true, "Interrupted")]
    public async Task RunTestsAsync_WhenPreRefreshFails_MapsResultStateCorrectly(bool interrupted, string expectedResultState)
    {
        using var context = TestContext.Create();
        context.Transport.RefreshShouldFail = true;
        context.Transport.RefreshInterrupted = interrupted;

        var result = await context.Client.RunTestsAsync(
            testNames: null,
            groupNames: null,
            categoryNames: null,
            assemblyNames: null,
            mode: "editmode",
            cancellationToken: CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal(interrupted, result.Interrupted);
        Assert.Equal(expectedResultState, result.ResultState);
        Assert.Equal("Compile error", result.Message);
        Assert.DoesNotContain(context.Transport.Commands, c => c.StartsWith("RUN_TESTS ", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EvalAsync_WhenPreRefreshFails_MapsInterruptedAndMessage(bool interrupted)
    {
        using var context = TestContext.Create();
        context.Transport.RefreshShouldFail = true;
        context.Transport.RefreshInterrupted = interrupted;

        var result = await context.Client.EvalAsync("return 42;", cancellationToken: CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal(interrupted, result.Interrupted);
        Assert.Equal("Compile error", result.Message);
        Assert.DoesNotContain(context.Transport.Commands, c => c.StartsWith("EVAL ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task EvalAsync_WhenPreRefreshRuns_ScalesProgressToFortyPercent()
    {
        using var context = TestContext.Create();
        var reports = new List<ProgressNotificationValue>();
        var progress = new RecordingProgress(reports);

        var result = await context.Client.EvalAsync("return 42;", progress, CancellationToken.None);

        Assert.True(result.Success);
        Assert.Contains(reports, r => r.Progress == 40 && r.Total == 100 && r.Message == "AssetDatabase refresh completed.");
        Assert.DoesNotContain(reports, r => r.Message == "AssetDatabase refresh completed." && r.Progress == 100);
    }

    [Theory]
    [InlineData(false, "CompileError")]
    [InlineData(true, "Interrupted")]
    public async Task RunTestsAsync_WhenCompilationStartsDuringDispatchAndRefreshFails_MapsResultStateAndOperationId(
        bool interrupted,
        string expectedResultState)
    {
        using var context = TestContext.Create();
        context.Transport.PendingTestCompilingResponses = 1;
        context.Transport.FailRefreshAttempt = 2;
        context.Transport.RefreshInterrupted = interrupted;

        var result = await context.Client.RunTestsAsync(
            testNames: null,
            groupNames: null,
            categoryNames: null,
            assemblyNames: null,
            mode: "editmode",
            cancellationToken: CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal(interrupted, result.Interrupted);
        Assert.Equal(expectedResultState, result.ResultState);
        Assert.Equal("Compile error", result.Message);
        Assert.Equal(context.Transport.LastTestOperationId, result.OperationId);
        Assert.False(string.IsNullOrEmpty(result.OperationId));
    }

    private sealed class RecordingProgress(List<ProgressNotificationValue> reports) : IProgress<ProgressNotificationValue>
    {
        public void Report(ProgressNotificationValue value) => reports.Add(value);
    }

    private sealed class TestContext : IDisposable
    {
        private readonly string _projectRoot;
        public RecordingTransport Transport { get; }
        public UnityClient Client { get; }

        private TestContext()
        {
            _projectRoot = Path.Combine(Path.GetTempPath(), "unity_auto_refresh_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.Combine(_projectRoot, "Temp"));
            File.WriteAllText(Path.Combine(_projectRoot, "Temp", "unity_lean_mcp_port.txt"), "1");

            var resolver = new UnityPathResolver(_projectRoot);
            var processManager = new TestProcessManager(_projectRoot);
            Transport = new RecordingTransport(resolver);
            Client = new UnityClient(
                processManager,
                resolver,
                NullLogger<UnityClient>.Instance,
                Transport);
        }

        public static TestContext Create() => new();

        public void Dispose()
        {
            try { Directory.Delete(_projectRoot, recursive: true); } catch { }
        }
    }

    private sealed class TestProcessManager : UnityProcessManager
    {
        public TestProcessManager(string projectRoot)
            : base(projectRoot, NullLogger<UnityProcessManager>.Instance)
        {
        }

        public override bool IsUnityRunning(out int? processId)
        {
            processId = 1;
            return true;
        }

        public override Task<bool> IsSocketReadyAsync(
            int timeoutSeconds = 2,
            CancellationToken cancellationToken = default) => Task.FromResult(true);
    }

    private sealed class RecordingTransport : IUnitySocketTransport
    {
        private readonly IUnityPathResolver _resolver;
        public List<string> Commands { get; } = new();
        public int PendingCompilationPolls { get; set; }

        public RecordingTransport(IUnityPathResolver resolver)
        {
            _resolver = resolver;
        }

        public bool IsPlayMode { get; set; }
        public string? AvailabilityResponse { get; set; }
        public int PendingEvalCompilingResponses { get; set; }
        public int PendingTestCompilingResponses { get; set; }
        public int PendingRefreshBusyResponses { get; set; }
        public int PendingRefreshBusyPlayModeResponses { get; set; }
        public bool RefreshShouldFail { get; set; }
        public int? FailRefreshAttempt { get; set; }
        public bool RefreshInterrupted { get; set; }
        public string? LastTestOperationId { get; private set; }
        public string? LastTestResultPath { get; private set; }
        private int _refreshAttempts;

        public Task<string?> SendCommandAsync(
            int port,
            string projectRoot, string command,
            int timeoutSeconds = 10,
            CancellationToken cancellationToken = default)
        {
            Commands.Add(command);

            if (command.StartsWith("POLL_REFRESH", StringComparison.Ordinal))
            {
                if (command == "POLL_REFRESH")
                {
                    if (AvailabilityResponse != null) return Task.FromResult<string?>(AvailabilityResponse);
                    return Task.FromResult<string?>(IsPlayMode ? "PLAYMODE" : "READY");
                }

                if (PendingCompilationPolls > 0)
                {
                    PendingCompilationPolls--;
                    return Task.FromResult<string?>("COMPILING");
                }

                string operationId = command.Split(' ', StringSplitOptions.RemoveEmptyEntries)[1];
                var refreshResult = new UnityRefreshResult
                {
                    OperationId = operationId,
                    Success = true,
                    Message = ""
                };
                File.WriteAllText(
                    _resolver.GetResultFilePath(UnityOperationKind.Refresh, operationId),
                    System.Text.Json.JsonSerializer.Serialize(refreshResult));

                return Task.FromResult<string?>("READY");
            }

            if (command.StartsWith("REFRESH ", StringComparison.Ordinal))
            {
                if (PendingRefreshBusyResponses > 0)
                {
                    PendingRefreshBusyResponses--;
                    return Task.FromResult<string?>("BUSY eval foreign-eval");
                }

                if (PendingRefreshBusyPlayModeResponses > 0)
                {
                    PendingRefreshBusyPlayModeResponses--;
                    return Task.FromResult<string?>("BUSY playmode");
                }

                if (IsPlayMode && command.EndsWith(" SKIP_PLAYMODE", StringComparison.Ordinal))
                {
                    return Task.FromResult<string?>("PLAYMODE");
                }

                int attempt = ++_refreshAttempts;
                bool shouldFail = RefreshShouldFail || (FailRefreshAttempt.HasValue && attempt == FailRefreshAttempt.Value);
                string operationId = command.Split(' ', StringSplitOptions.RemoveEmptyEntries)[1];
                if (PendingCompilationPolls == 0)
                {
                    var refreshResult = new UnityRefreshResult
                    {
                        OperationId = operationId,
                        Success = !shouldFail,
                        Interrupted = shouldFail && RefreshInterrupted,
                        Message = shouldFail ? "Compile error" : ""
                    };
                    File.WriteAllText(
                        _resolver.GetResultFilePath(UnityOperationKind.Refresh, operationId),
                        System.Text.Json.JsonSerializer.Serialize(refreshResult));
                }
                return Task.FromResult<string?>("REFRESHING");
            }

            if (command.StartsWith("EVAL ", StringComparison.Ordinal))
            {
                if (PendingEvalCompilingResponses > 0)
                {
                    PendingEvalCompilingResponses--;
                    return Task.FromResult<string?>("COMPILING");
                }

                string operationId = command.Split(' ', StringSplitOptions.RemoveEmptyEntries)[1];
                var evalResult = new UnityEvalResult
                {
                    OperationId = operationId,
                    Success = true,
                    Payload = "42"
                };
                File.WriteAllText(
                    _resolver.GetResultFilePath(UnityOperationKind.Eval, operationId),
                    System.Text.Json.JsonSerializer.Serialize(evalResult));
                return Task.FromResult<string?>("RUNNING");
            }

            if (command.StartsWith("RUN_TESTS ", StringComparison.Ordinal))
            {
                string operationId = command.Split(' ', StringSplitOptions.RemoveEmptyEntries)[1];
                LastTestOperationId = operationId;
                if (PendingTestCompilingResponses > 0)
                {
                    PendingTestCompilingResponses--;
                    return Task.FromResult<string?>("COMPILING");
                }

                string resultPath = _resolver.GetResultFilePath(UnityOperationKind.Test, operationId);
                LastTestResultPath = resultPath;
                var testResult = new UnityTestRunResult
                {
                    RunId = operationId,
                    Success = true,
                    ResultState = "Passed",
                    PassCount = 1
                };
                File.WriteAllText(
                    resultPath,
                    System.Text.Json.JsonSerializer.Serialize(testResult));
                return Task.FromResult<string?>("RUNNING");
            }

            throw new InvalidOperationException($"Unexpected command: {command}");
        }

        public Task<bool> IsSocketReadyAsync(
            int port,
            string projectRoot, int timeoutSeconds = 2,
            CancellationToken cancellationToken = default) => Task.FromResult(true);
    }
}
