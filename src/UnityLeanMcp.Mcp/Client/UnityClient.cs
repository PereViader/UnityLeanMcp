using System;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;

namespace UnityLeanMcp.Mcp;

public class UnityClient : IUnityClient, IDisposable
{
    private static readonly JsonSerializerOptions s_RunArgsJsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly IUnityProcessManager _processManager;
    private readonly IUnityPathResolver _pathResolver;
    private readonly ILogger<UnityClient> _logger;
    private readonly IUnitySocketTransport _socketTransport;
    private readonly IOperationPoller _operationPoller;
    private readonly bool _ownsOperationPoller;
    private int _disposed;

    internal IOperationPoller Poller => _operationPoller;

    public UnityClient(
        IUnityProcessManager processManager,
        IUnityPathResolver pathResolver,
        ILogger<UnityClient> logger,
        IUnitySocketTransport? socketTransport = null,
        IOperationPoller? operationPoller = null,
        UnityClientOptions? options = null)
    {
        _processManager = processManager;
        _pathResolver = pathResolver;
        _logger = logger;
        _socketTransport = socketTransport ?? new UnitySocketTransport(logger);
        _ownsOperationPoller = operationPoller == null;
        _operationPoller = operationPoller ?? new OperationPoller(_processManager, _pathResolver, _socketTransport, logger);
        if (options != null)
        {
            PollIntervalMs = options.PollIntervalMs;
        }
    }

    public UnityClient(
        IUnityProcessManager processManager,
        ILogger<UnityClient> logger,
        UnityClientOptions? options = null)
        : this(processManager, processManager.PathResolver, logger, options: options)
    {
    }

    public void Dispose()
    {
        Dispose(disposing: true);
        GC.SuppressFinalize(this);
    }

    protected virtual void Dispose(bool disposing)
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        if (disposing && _ownsOperationPoller && _operationPoller is IDisposable disposablePoller)
        {
            disposablePoller.Dispose();
        }
    }

    /// <summary>
    /// Interval in milliseconds between polling checks during long-running operations. Defaults to 500ms.
    /// </summary>
    public int PollIntervalMs { get; init; } = 500;

    internal const int ReadyRetryPacingCapMs = 25;
    internal const int TestDrainFastPollIterations = 10;

    internal static int CalculateBusyPollDelayMs(
        int waitIteration,
        int testDrainBusyPolls,
        bool isTestDrainPoll,
        int pollIntervalMs)
    {
        int effectiveIteration = isTestDrainPoll
            ? Math.Max(0, testDrainBusyPolls - TestDrainFastPollIterations + 1)
            : waitIteration;
        return AdaptiveBackoff.CalculateDelayMs(effectiveIteration, pollIntervalMs);
    }

    private async Task WaitForActiveOperationAsync(
        string? kind,
        string? opId,
        IProgress<ProgressNotificationValue>? progress,
        CancellationToken cancellationToken,
        int initialWaitIteration = 0)
    {
        _logger.LogInformation("Waiting for active operation '{Kind}' (id: {OpId})...", kind, opId);

        int waitIteration = initialWaitIteration;
        int testDrainBusyPolls = 0;
        bool isTestDrain = string.Equals(kind, "test", StringComparison.OrdinalIgnoreCase) &&
                           string.IsNullOrEmpty(opId);
        bool observedBusy = false;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            progress?.Report(new ProgressNotificationValue
            {
                Progress = 0,
                Message = $"Waiting for active '{kind ?? "operation"}' to complete..."
            });

            int currentIteration = waitIteration++;
            int delayMs = AdaptiveBackoff.CalculateDelayMs(currentIteration, PollIntervalMs);
            string? check = await SendCommandAsync("POLL_REFRESH", 10, cancellationToken);
            if (check != null)
            {
                if (string.Equals(kind, "playmode", StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(check, "BUSY playmode", StringComparison.OrdinalIgnoreCase))
                {
                    observedBusy = true;
                    await Task.Delay(delayMs, cancellationToken);
                    continue;
                }

                var busy = ProtocolCodec.ParseBusyResponse(check);
                if (!busy.isBusy)
                {
                    if (!observedBusy)
                    {
                        // External Test Runner and PlayMode transitions have no owned
                        // result to poll; keep a small capped pacing delay when the
                        // first probe is already idle to prevent tight spin loops
                        // without paying the full ramped backoff.
                        int readyDelayMs = Math.Min(delayMs, ReadyRetryPacingCapMs);
                        await Task.Delay(readyDelayMs, cancellationToken);
                    }
                    return;
                }

                observedBusy = true;
                bool isTestDrainPoll = isTestDrain &&
                                       string.Equals(busy.kind, "test", StringComparison.OrdinalIgnoreCase) &&
                                       string.IsNullOrEmpty(busy.opId);
                if (isTestDrainPoll)
                {
                    delayMs = CalculateBusyPollDelayMs(
                        currentIteration,
                        testDrainBusyPolls++,
                        isTestDrainPoll: true,
                        PollIntervalMs);
                }
            }

            if (check == null && !_processManager.IsUnityRunning()) return;
            await Task.Delay(delayMs, cancellationToken);
        }
    }

    private Task CancelOperationAsync(string opId, string kind, CancellationToken cancellationToken = default) =>
        _operationPoller.CancelOperationAsync(opId, kind, cancellationToken);

    /// <summary>
    /// Refreshes AssetDatabase, waits for compilation, and returns diagnostics.
    /// If isRecompile is true, triggers clean script recompilation.
    /// </summary>
    public virtual Task<UnityRefreshResult> RefreshAsync(
        bool isRecompile = false,
        IProgress<ProgressNotificationValue>? progress = null,
        CancellationToken cancellationToken = default) =>
        RefreshInternalAsync(isRecompile, skipIfPlayMode: false, progress, cancellationToken);

    private async Task<UnityRefreshResult> RefreshInternalAsync(
        bool isRecompile,
        bool skipIfPlayMode,
        IProgress<ProgressNotificationValue>? progress,
        CancellationToken cancellationToken)
    {
        string opId = Guid.NewGuid().ToString("N");

        progress?.Report(new ProgressNotificationValue
        {
            Progress = 0,
            Total = 100,
            Message = "Checking Unity Editor connection..."
        });

        string triggerCommand = isRecompile
            ? $"RECOMPILE {opId}"
            : skipIfPlayMode
                ? $"REFRESH {opId} SKIP_PLAYMODE"
                : $"REFRESH {opId}";

        _logger.LogInformation("Triggering {Kind} operation with id {OpId}...", isRecompile ? "recompile" : "refresh", opId);

        progress?.Report(new ProgressNotificationValue
        {
            Progress = 10,
            Total = 100,
            Message = isRecompile
                ? "Triggering clean script recompilation..."
                : "Triggering AssetDatabase refresh..."
        });

        string operationKind = isRecompile ? "recompile" : "refresh";
        UnityOperationKind opKindEnum = isRecompile ? UnityOperationKind.Recompile : UnityOperationKind.Refresh;
        return await DispatchMutatingCommandAsync(
            new MutatingDispatchSpec<UnityRefreshResult>
            {
                OperationKind = operationKind,
                CommandFactory = _ => triggerCommand,
                ResultFilePathFactory = id => _pathResolver.GetResultFilePath(opKindEnum, id),
                PollExecutor = (id, _, ct) => WaitForCompilationToSettleAsync(id, isRecompile, progress, ct),
                Progress = progress,
                ExistingOperationId = opId,
                HandleCompilationBusyWithRefresh = false,
                EnsureUnityRunningOnNoResponse = true,
                ExitedMessage = "Unity exited before the refresh completed.",
                CustomInitialResponseHandler = skipIfPlayMode
                    ? (id, response) => string.Equals(response, "PLAYMODE", StringComparison.OrdinalIgnoreCase)
                        ? new UnityRefreshResult
                        {
                            OperationId = id,
                            Success = true,
                            SkippedDueToPlayMode = true
                        }
                        : null
                    : null
            },
            cancellationToken);
    }

    private Task<UnityRefreshResult> RefreshBeforeUsingCompiledAssembliesAsync(
        bool skipIfPlayMode,
        IProgress<ProgressNotificationValue>? progress,
        CancellationToken cancellationToken) =>
        // A passive readiness observation cannot be a source-freshness
        // guarantee: Unity may not yet have received an external file-change
        // notification. Every compiled-code consumer therefore crosses the
        // correlated refresh barrier before dispatch.
        RefreshInternalAsync(isRecompile: false, skipIfPlayMode, progress, cancellationToken);

    private async Task<UnityRefreshResult> WaitForCompilationToSettleAsync(
        string opId,
        bool isRecompile,
        IProgress<ProgressNotificationValue>? progress,
        CancellationToken cancellationToken)
    {
        int compileProgress = 30;

        UnityRefreshResult CompleteRefreshResult(UnityRefreshResult result)
        {
            progress?.Report(new ProgressNotificationValue
            {
                Progress = 90,
                Total = 100,
                Message = "Compilation finished, waiting for Editor to settle..."
            });

            if (result.Success)
            {
                progress?.Report(new ProgressNotificationValue
                {
                    Progress = 100,
                    Total = 100,
                    Message = isRecompile
                        ? "Clean script recompilation completed."
                        : "AssetDatabase refresh completed."
                });
            }

            return result;
        }

        string resultFilePath = _pathResolver.GetResultFilePath(isRecompile ? UnityOperationKind.Recompile : UnityOperationKind.Refresh, opId);
        var spec = new OperationPollingSpec<UnityRefreshResult>
        {
            OperationId = opId,
            Kind = null,
            ShouldCancelOnAborted = false,
            OperationDisplayName = "refresh operation",
            ResultFilePath = resultFilePath,
            IsMatch = r => r.OperationId == opId,
            PollCommand = $"POLL_REFRESH {opId}",
            PollTimeoutSeconds = 2,
            PollIntervalMs = PollIntervalMs,
            OnResultFound = CompleteRefreshResult,
            CustomResponseHandler = (pollResp, ct) => Task.FromResult(
                string.Equals(pollResp, "DONE", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(pollResp, "READY", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(pollResp, "COMPILATION_ERROR", StringComparison.OrdinalIgnoreCase)
                    ? TryReadJsonFile<UnityRefreshResult>(resultFilePath, r => r.OperationId == opId)
                    : null),
            OnAfterPoll = (pollResp, ct) =>
            {
                bool isCompiling = pollResp == "COMPILING" || pollResp == "UPDATING" ||
                    (pollResp != null && ProtocolCodec.ParseBusyResponse(pollResp).isCompilation);

                if (isCompiling)
                {
                    progress?.Report(new ProgressNotificationValue
                    {
                        Progress = compileProgress,
                        Total = 100,
                        Message = "Compiling script assemblies..."
                    });

                    if (compileProgress < 80)
                    {
                        compileProgress = Math.Min(80, compileProgress + 10);
                    }
                }

                return Task.CompletedTask;
            }
        };

        return await PollOperationUntilTerminalAsync(spec, cancellationToken);
    }

    /// <summary>
    /// Evaluates dynamic C# snippet in-memory against active Editor/Play Mode.
    /// </summary>
    public virtual async Task<UnityEvalResult> EvalAsync(
        string code,
        IProgress<ProgressNotificationValue>? progress = null,
        CancellationToken cancellationToken = default)
    {
        const string preRefreshMessage = "Checking compilation and pending AssetDatabase changes before evaluation...";
        progress?.Report(new ProgressNotificationValue
        {
            Progress = 0,
            Total = 100,
            Message = preRefreshMessage
        });

        var (refreshFailure, isPlayMode) = await RunPreRefreshBarrierAsync<UnityEvalResult>(
            progress,
            preRefreshMessage,
            scaledMaxProgress: 40,
            skipIfPlayMode: true,
            cancellationToken);
        if (refreshFailure != null)
        {
            return refreshFailure;
        }

        progress?.Report(new ProgressNotificationValue
        {
            Progress = 50,
            Total = 100,
            Message = isPlayMode ? "Evaluating C# snippet in PlayMode..." : "Evaluating C# snippet..."
        });

        string escapedCode = ProtocolCodec.EscapeLine(code);
        bool refreshBarrierRan = false;

        UnityEvalResult result = await DispatchMutatingCommandAsync(
            new MutatingDispatchSpec<UnityEvalResult>
            {
                OperationKind = "eval",
                CommandFactory = opId => $"EVAL {opId} {escapedCode}",
                ResultFilePathFactory = opId => _pathResolver.GetResultFilePath(UnityOperationKind.Eval, opId),
                PollExecutor = (opId, resultFile, ct) =>
                    PollOperationUntilTerminalAsync(CreateEvalPollingSpec(opId, resultFile, progress), ct),
                Progress = progress,
                InitialProgressMessage = "Executing evaluation...",
                OnRefreshBarrierRan = () => refreshBarrierRan = true
            },
            cancellationToken);

        result.RefreshSkippedDueToPlayMode = isPlayMode && !refreshBarrierRan;
        return result;
    }

    public virtual async Task<UnityTestRunResult> RunTestsAsync(
        string[]? testNames,
        string[]? groupNames,
        string[]? categoryNames,
        string[]? assemblyNames,
        string? mode,
        bool failedOnly = false,
        bool coverage = false,
        IProgress<ProgressNotificationValue>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (!TestModeParser.TryNormalize(mode, out string testMode, out string? modeError))
        {
            return new UnityTestRunResult
            {
                Success = false,
                ResultState = "InvalidInput",
                Message = modeError ?? TestModeParser.InvalidModeMessage
            };
        }

        if (!TestFilterValidation.TryValidate(
                testNames,
                groupNames,
                categoryNames,
                assemblyNames,
                out string invalidFilterMessage))
        {
            return new UnityTestRunResult
            {
                Success = false,
                ResultState = "InvalidInput",
                Message = invalidFilterMessage
            };
        }

        const string preRefreshMessage = "Refreshing AssetDatabase and compiling changes before tests...";
        progress?.Report(new ProgressNotificationValue
        {
            Progress = 0,
            Message = preRefreshMessage
        });

        var (refreshFailure, _) = await RunPreRefreshBarrierAsync<UnityTestRunResult>(
            progress,
            preRefreshMessage,
            scaledMaxProgress: null,
            skipIfPlayMode: false,
            cancellationToken);
        if (refreshFailure != null)
        {
            return refreshFailure;
        }

        var runArgs = new RunTestsArgs
        {
            Mode = testMode,
            TestNames = testNames != null && testNames.Length > 0 ? testNames : null,
            GroupNames = groupNames != null && groupNames.Length > 0 ? groupNames : null,
            CategoryNames = categoryNames != null && categoryNames.Length > 0 ? categoryNames : null,
            AssemblyNames = assemblyNames != null && assemblyNames.Length > 0 ? assemblyNames : null,
            FailedOnly = failedOnly,
            Coverage = coverage
        };

        string json = JsonSerializer.Serialize(runArgs, s_RunArgsJsonOptions);
        string escapedJson = ProtocolCodec.EscapeLine(json);

        return await DispatchMutatingCommandAsync(
            new MutatingDispatchSpec<UnityTestRunResult>
            {
                OperationKind = "test",
                CommandFactory = opId => $"RUN_TESTS {opId} {escapedJson}",
                ResultFilePathFactory = opId => _pathResolver.GetResultFilePath(UnityOperationKind.Test, opId),
                PollExecutor = (opId, resultFile, ct) =>
                    PollOperationUntilTerminalAsync(CreateTestRunPollingSpec(opId, resultFile, progress), ct),
                Progress = progress,
                InitialProgressMessage = $"Initializing {testMode} test run..."
            },
            cancellationToken);
    }

    private OperationPollingSpec<UnityEvalResult> CreateEvalPollingSpec(
        string opId,
        string resultFile,
        IProgress<ProgressNotificationValue>? progress)
    {
        var evalSw = Stopwatch.StartNew();
        return new OperationPollingSpec<UnityEvalResult>
        {
            OperationId = opId,
            Kind = "eval",
            OperationDisplayName = "Eval",
            ResultFilePath = resultFile,
            IsMatch = r => r.OperationId == opId,
            PollCommand = $"POLL_EVAL {opId}",
            PollTimeoutSeconds = 5,
            PollIntervalMs = PollIntervalMs,
            OnPollTick = _ =>
            {
                if (progress != null && evalSw.ElapsedMilliseconds >= 1000)
                {
                    progress.Report(new ProgressNotificationValue
                    {
                        Progress = 50,
                        Total = 100,
                        Message = $"Executing evaluation ({(evalSw.ElapsedMilliseconds / 1000.0):F0}s elapsed)..."
                    });
                }
                return Task.CompletedTask;
            }
        };
    }

    private OperationPollingSpec<UnityTestRunResult> CreateTestRunPollingSpec(
        string opId,
        string resultFile,
        IProgress<ProgressNotificationValue>? progress)
    {
        int lastCompleted = -1;
        string? lastTestName = null;
        string? lastStatus = null;

        void ReportState(UnityTestRunState? runningState)
        {
            if (runningState == null || progress == null) return;
            if (runningState.CompletedTests == lastCompleted &&
                runningState.CurrentTestName == lastTestName &&
                runningState.Status == lastStatus)
            {
                return;
            }

            lastCompleted = runningState.CompletedTests;
            lastTestName = runningState.CurrentTestName;
            lastStatus = runningState.Status;

            string msg;
            if (runningState.TotalTests > 0)
            {
                msg = !string.IsNullOrEmpty(runningState.CurrentTestName)
                    ? $"[{runningState.CompletedTests}/{runningState.TotalTests}] Running {runningState.CurrentTestName} (Passed: {runningState.PassCount}, Failed: {runningState.FailCount})"
                    : $"[{runningState.CompletedTests}/{runningState.TotalTests}] Running tests... (Passed: {runningState.PassCount}, Failed: {runningState.FailCount})";
            }
            else
            {
                msg = !string.IsNullOrEmpty(runningState.CurrentTestName)
                    ? $"Running {runningState.CurrentTestName}..."
                    : "Running tests...";
            }

            progress.Report(new ProgressNotificationValue
            {
                Progress = runningState.CompletedTests,
                Total = runningState.TotalTests > 0 ? runningState.TotalTests : null,
                Message = msg
            });
        }

        return new OperationPollingSpec<UnityTestRunResult>
        {
            OperationId = opId,
            Kind = "test",
            OperationDisplayName = "test run",
            ResultFilePath = resultFile,
            IsMatch = r => r.RunId == opId,
            PollCommand = $"POLL_TESTS {opId}",
            PollTimeoutSeconds = 5,
            PollIntervalMs = PollIntervalMs,
            OnResultFound = res =>
            {
                ReportFinalProgress(progress, res);
                return res;
            },
            OnAfterPoll = (response, _) =>
            {
                if (!string.IsNullOrEmpty(response) && response.StartsWith("RUNNING ", StringComparison.OrdinalIgnoreCase))
                {
                    string rawJson = response.Substring(8).Trim();
                    if (!string.IsNullOrEmpty(rawJson))
                    {
                        try
                        {
                            string unescaped = ProtocolCodec.UnescapeLine(rawJson);
                            var state = JsonSerializer.Deserialize<UnityTestRunState>(unescaped, s_RunArgsJsonOptions);
                            if (state != null && state.RunId == opId)
                            {
                                ReportState(state);
                            }
                        }
                        catch
                        {
                        }
                    }
                }
                return Task.CompletedTask;
            }
        };
    }

    private Task<TResult> PollOperationUntilTerminalAsync<TResult>(
        OperationPollingSpec<TResult> spec,
        CancellationToken cancellationToken) where TResult : class, IOperationResult, new() =>
        _operationPoller.PollOperationUntilTerminalAsync(spec, cancellationToken);

    private async Task<(TResult? Failure, bool SkippedDueToPlayMode)> RunPreRefreshBarrierAsync<TResult>(
        IProgress<ProgressNotificationValue>? progress,
        string defaultMessage,
        int? scaledMaxProgress,
        bool skipIfPlayMode,
        CancellationToken cancellationToken) where TResult : class, IOperationResult, new()
    {
        IProgress<ProgressNotificationValue>? refreshProgress = progress == null
            ? null
            : new ProgressRelay(p =>
            {
                double denominator = p.Total ?? 100;
                int mappedProgress = scaledMaxProgress.HasValue && denominator > 0
                    ? (int)Math.Round((p.Progress / denominator) * scaledMaxProgress.Value)
                    : 0;
                progress.Report(new ProgressNotificationValue
                {
                    Progress = mappedProgress,
                    Total = scaledMaxProgress.HasValue ? 100 : null,
                    Message = p.Message ?? defaultMessage
                });
            });

        // A READY probe only observes Unity's current flags. External source
        // edits can still be waiting for Unity's asset watcher, so treating it
        // as proof that compiled assemblies are current can run stale code.
        // RefreshBeforeUsingCompiledAssembliesAsync creates a correlated operation
        // and waits for its durable result before dispatch. A normal AssetDatabase
        // refresh is a cheap no-op when no assets have changed.
        UnityRefreshResult refreshResult = await RefreshBeforeUsingCompiledAssembliesAsync(
            skipIfPlayMode,
            refreshProgress,
            cancellationToken);
        return refreshResult.Success
            ? (null, refreshResult.SkippedDueToPlayMode)
            : (CreateRefreshFailureResult<TResult>(refreshResult), false);
    }

    private static TResult CreateRefreshFailureResult<TResult>(
        UnityRefreshResult refreshResult,
        string operationId = "") where TResult : class, IOperationResult, new()
    {
        var failure = new TResult
        {
            OperationId = operationId,
            Success = false,
            Interrupted = refreshResult.Interrupted,
            Message = refreshResult.Message
        };
        if (failure is UnityTestRunResult testRes && !refreshResult.Interrupted)
        {
            testRes.ResultState = "CompileError";
        }
        return failure;
    }

    private sealed record MutatingDispatchSpec<TResult> where TResult : class, IOperationResult, new()
    {
        public required string OperationKind { get; init; }
        public required Func<string, string> CommandFactory { get; init; }
        public required Func<string, string> ResultFilePathFactory { get; init; }
        public required Func<string, string, CancellationToken, Task<TResult>> PollExecutor { get; init; }
        public IProgress<ProgressNotificationValue>? Progress { get; init; }
        public string? InitialProgressMessage { get; init; }
        public Action? OnRefreshBarrierRan { get; init; }
        public string? ExistingOperationId { get; init; }
        public bool HandleCompilationBusyWithRefresh { get; init; } = true;
        public bool EnsureUnityRunningOnNoResponse { get; init; }
        public string ExitedMessage { get; init; } = "Unity exited before the operation completed.";
        public Func<string, string, TResult?>? CustomInitialResponseHandler { get; init; }
    }

    private async Task<TResult> DispatchMutatingCommandAsync<TResult>(
        MutatingDispatchSpec<TResult> spec,
        CancellationToken cancellationToken) where TResult : class, IOperationResult, new()
    {
        string opId = spec.ExistingOperationId ?? Guid.NewGuid().ToString("N");
        string resultFile = spec.ResultFilePathFactory(opId);
        string command = spec.CommandFactory(opId);
        bool cancellationMayBeNeeded = false;
        bool hasEnsuredRunning = false;
        int busyWaitIteration = 0;
        int reconnectRetryIteration = 0;
        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (TryReadJsonFile<TResult>(resultFile, r => r.OperationId == opId) != null)
                {
                    // The poller owns cancellation and result consumption/deletion once dispatch hands off.
                    cancellationMayBeNeeded = false;
                    return await spec.PollExecutor(opId, resultFile, cancellationToken);
                }

                if (!string.IsNullOrEmpty(spec.InitialProgressMessage))
                {
                    spec.Progress?.Report(new ProgressNotificationValue
                    {
                        Progress = 0,
                        Message = spec.InitialProgressMessage
                    });
                }

                int spaceIndex = command.IndexOf(' ');
                string verb = spaceIndex >= 0 ? command[..spaceIndex] : command;
                _logger.LogInformation("Sending {Kind} operation {OpId}...", verb, opId);
                cancellationMayBeNeeded = true;
                string? initialResponse = await SendCommandAsync(command, 10, cancellationToken);

                if (TryReadJsonFile<TResult>(resultFile, r => r.OperationId == opId) != null)
                {
                    // The poller owns cancellation and result consumption/deletion once dispatch hands off.
                    cancellationMayBeNeeded = false;
                    return await spec.PollExecutor(opId, resultFile, cancellationToken);
                }

                if (initialResponse == null)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    if (spec.EnsureUnityRunningOnNoResponse && !hasEnsuredRunning)
                    {
                        hasEnsuredRunning = true;
                        if (!_processManager.IsUnityRunning())
                        {
                            cancellationMayBeNeeded = false;
                        }

                        try
                        {
                            await _processManager.EnsureUnityRunningAsync(spec.Progress, cancellationToken);
                        }
                        catch (Exception ex) when (ex is UnityCompilationException or FileNotFoundException or InvalidOperationException)
                        {
                            return new TResult
                            {
                                OperationId = opId,
                                Success = false,
                                Message = ex.Message
                            };
                        }

                        continue;
                    }

                    if (!_processManager.IsUnityRunning())
                        return new TResult { OperationId = opId, Success = false, Interrupted = true, Message = spec.ExitedMessage };
                    int retryDelayMs = AdaptiveBackoff.CalculateDelayMs(reconnectRetryIteration++, PollIntervalMs);
                    await Task.Delay(retryDelayMs, cancellationToken);
                    continue;
                }

                reconnectRetryIteration = 0;

                var terminal = ProtocolCodec.TryCreateImmediateTerminalResult<TResult>(initialResponse, opId);
                if (terminal != null)
                {
                    return terminal;
                }

                var busyInfo = ProtocolCodec.ParseBusyResponse(initialResponse);
                if (busyInfo.isBusy)
                {
                    if (string.Equals(busyInfo.opId, opId, StringComparison.Ordinal))
                    {
                        // The poller owns cancellation once dispatch hands off.
                        cancellationMayBeNeeded = false;
                        return await spec.PollExecutor(opId, resultFile, cancellationToken);
                    }

                    cancellationMayBeNeeded = false;
                    if (spec.HandleCompilationBusyWithRefresh && busyInfo.isCompilation)
                    {
                        spec.Progress?.Report(new ProgressNotificationValue
                        {
                            Progress = 0,
                            Message = "Unity is compiling script assemblies. Waiting for compilation to complete..."
                        });

                        spec.OnRefreshBarrierRan?.Invoke();
                        var compResult = await RefreshBeforeUsingCompiledAssembliesAsync(skipIfPlayMode: false, spec.Progress, cancellationToken);
                        if (!compResult.Success)
                        {
                            return CreateRefreshFailureResult<TResult>(compResult, opId);
                        }

                        busyWaitIteration = 0;
                        continue;
                    }

                    await WaitForActiveOperationAsync(busyInfo.kind, busyInfo.opId, spec.Progress, cancellationToken, busyWaitIteration++);
                    continue;
                }

                if (spec.CustomInitialResponseHandler?.Invoke(opId, initialResponse) is { } customResult)
                {
                    cancellationMayBeNeeded = false;
                    return customResult;
                }

                // The poller owns cancellation once dispatch hands off.
                cancellationMayBeNeeded = false;
                return await spec.PollExecutor(opId, resultFile, cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            if (cancellationMayBeNeeded)
                await CancelOperationAsync(opId, spec.OperationKind, CancellationToken.None);
            throw;
        }
    }

    private static void ReportFinalProgress(IProgress<ProgressNotificationValue>? progress, UnityTestRunResult result)
    {
        if (progress == null) return;
        int total = result.PassCount + result.FailCount + result.SkipCount;
        string skipStr = result.SkipCount > 0 ? $", {result.SkipCount} skipped" : "";
        string msg = result.Success
            ? $"Tests finished: {result.PassCount} passed{skipStr}."
            : $"Tests finished: {result.FailCount} failed, {result.PassCount} passed{skipStr}.";
        progress.Report(new ProgressNotificationValue
        {
            Progress = total,
            Total = total > 0 ? total : null,
            Message = msg
        });
    }

    private Task<string?> SendCommandAsync(string command, int timeoutSeconds = 10, CancellationToken cancellationToken = default) =>
        UnitySocketTransport.SendCommandWithCachedPortAsync(
            _processManager,
            _socketTransport,
            _pathResolver.ProjectRoot,
            command,
            timeoutSeconds,
            cancellationToken);

    public virtual async Task<CoverageResult> GetCoverageAsync(
        string[] paths,
        IProgress<ProgressNotificationValue>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (paths == null || paths.Length == 0)
        {
            return new CoverageResult
            {
                Success = false,
                Message = "No paths provided. Please specify one or more file or directory paths to inspect coverage for."
            };
        }

        for (int i = 0; i < paths.Length; i++)
        {
            if (string.IsNullOrWhiteSpace(paths[i]))
            {
                return new CoverageResult
                {
                    Success = false,
                    Message = "The 'paths' parameter contains an empty or whitespace-only path."
                };
            }
        }

        var args = new GetCoverageArgs { Paths = paths };
        string json = JsonSerializer.Serialize(args, s_RunArgsJsonOptions);
        string escapedJson = ProtocolCodec.EscapeLine(json);

        int busyWaitIteration = 0;
        int reconnectRetryIteration = 0;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            string? response = await SendCommandAsync($"GET_COVERAGE {escapedJson}", 30, cancellationToken);
            if (string.IsNullOrEmpty(response))
            {
                // Reload can close this read-only request after test completion.
                // The captured report survives in the Editor's native session state.
                if (_processManager.IsUnityRunning())
                {
                    int retryDelayMs = AdaptiveBackoff.CalculateDelayMs(reconnectRetryIteration++, PollIntervalMs);
                    await Task.Delay(retryDelayMs, cancellationToken);
                    continue;
                }

                return new CoverageResult
                {
                    Success = false,
                    Message = "No response received from Unity Editor. Ensure Unity is running with UnityLeanMcp."
                };
            }

            reconnectRetryIteration = 0;

            var busyInfo = ProtocolCodec.ParseBusyResponse(response);
            if (busyInfo.isBusy)
            {
                await WaitForActiveOperationAsync(busyInfo.kind, busyInfo.opId, progress, cancellationToken, busyWaitIteration++);

                continue;
            }

            if (response.StartsWith("SUCCESS", StringComparison.OrdinalIgnoreCase))
            {
                string payloadJson = ProtocolCodec.UnescapeLine(ProtocolCodec.StripStatusPrefix(response));
                try
                {
                    var result = JsonSerializer.Deserialize<CoverageResult>(payloadJson) ?? new CoverageResult();
                    result.Success = true;
                    return result;
                }
                catch (Exception ex)
                {
                    return new CoverageResult
                    {
                        Success = false,
                        Message = $"Failed to parse coverage response: {ex.Message}"
                    };
                }
            }


            if (response.StartsWith("FAILURE", StringComparison.OrdinalIgnoreCase) ||
                response.StartsWith("ERROR", StringComparison.OrdinalIgnoreCase))
            {
                return new CoverageResult
                {
                    Success = false,
                    Message = ProtocolCodec.UnescapeLine(ProtocolCodec.StripStatusPrefix(response))
                };
            }

            return new CoverageResult
            {
                Success = false,
                Message = response
            };
        }
    }

    private static T? TryReadJsonFile<T>(string filePath, Func<T, bool> predicate) where T : class =>
        OperationPoller.TryReadJsonFile(filePath, predicate);

    private sealed class ProgressRelay : IProgress<ProgressNotificationValue>
    {
        private readonly Action<ProgressNotificationValue> _handler;

        public ProgressRelay(Action<ProgressNotificationValue> handler)
        {
            _handler = handler;
        }

        public void Report(ProgressNotificationValue value) => _handler(value);
    }
}
