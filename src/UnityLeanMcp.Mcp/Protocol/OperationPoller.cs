using System;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace UnityLeanMcp.Mcp;

public sealed class OperationPollingSpec<TResult> where TResult : class, IOperationResult, new()
{
    public required string OperationId { get; init; }
    public string? Kind { get; init; }
    public string OperationDisplayName { get; init; } = "operation";
    public required string ResultFilePath { get; init; }
    public required Func<TResult, bool> IsMatch { get; init; }
    public required string PollCommand { get; init; }
    public int PollTimeoutSeconds { get; init; } = 5;
    public int PollIntervalMs { get; init; } = 500;
    public bool AdaptivePolling { get; init; } = true;
    public bool ShouldCancelOnAborted { get; init; } = true;
    /// <summary>
    /// Requires a matching durable result before accepting a protocol success.
    /// Explicit negative terminal responses remain authoritative because they
    /// cannot turn an uncorrelated operation into a false success.
    /// </summary>
    public bool RequireDurableResult { get; init; }

    /// <summary>
    /// Whether to delete the result file upon terminal completion.
    /// If null (default), only operation-scoped result files (whose filenames contain OperationId) are deleted;
    /// shared static result files (e.g. unity_refresh_result.json) are preserved.
    /// </summary>
    public bool? DeleteResultFileOnCompletion { get; init; }

    public Func<TResult, TResult>? OnResultFound { get; init; }
    public Func<CancellationToken, Task>? OnPollTick { get; init; }
    public Func<string?, CancellationToken, Task>? OnAfterPoll { get; init; }
    public Func<string, CancellationToken, Task<TResult?>>? CustomResponseHandler { get; init; }
}

public interface IOperationPoller
{
    Task<TResult> PollOperationUntilTerminalAsync<TResult>(
        OperationPollingSpec<TResult> spec,
        CancellationToken cancellationToken) where TResult : class, IOperationResult, new();

    Task CancelOperationAsync(string opId, string kind, CancellationToken cancellationToken = default);
}

public class OperationPoller : IOperationPoller, IDisposable
{
    private readonly IUnityProcessManager _processManager;
    private readonly IUnityPathResolver _pathResolver;
    private readonly IUnitySocketTransport _socketTransport;
    private readonly ILogger? _logger;
    private readonly ResultFileWatcherPool _watcherPool = new();

    internal ResultFileWatcherPool WatcherPool => _watcherPool;

    private static readonly JsonSerializerOptions s_JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    public OperationPoller(
        IUnityProcessManager processManager,
        IUnityPathResolver pathResolver,
        IUnitySocketTransport socketTransport,
        ILogger? logger = null)
    {
        _processManager = processManager ?? throw new ArgumentNullException(nameof(processManager));
        _pathResolver = pathResolver ?? throw new ArgumentNullException(nameof(pathResolver));
        _socketTransport = socketTransport ?? throw new ArgumentNullException(nameof(socketTransport));
        _logger = logger;
    }

    public static T? TryReadJsonFile<T>(string filePath, Func<T, bool> predicate) where T : class
    {
        if (!File.Exists(filePath)) return null;

        try
        {
            string json = FileIoRetryHelper.ReadFileWithRetry(filePath, maxRetries: 3, delayMs: 50);
            if (string.IsNullOrWhiteSpace(json)) return null;

            var result = JsonSerializer.Deserialize<T>(json, s_JsonOptions);
            if (result != null && predicate(result))
            {
                return result;
            }
        }
        catch
        {
            // Partially written file or transient read error during operation
        }

        return null;
    }

    public async Task CancelOperationAsync(string opId, string kind, CancellationToken cancellationToken = default)
    {
        _logger?.LogInformation("Cancellation requested. Sending CANCEL_OPERATION for {OpId} ({Kind})...", opId, kind);
        int cancelIteration = 0;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (HasTerminalResult(opId, kind)) return;
            try
            {
                string? response = await UnitySocketTransport.SendCommandWithCachedPortAsync(
                    _processManager,
                    _socketTransport,
                    _pathResolver.ProjectRoot,
                    $"CANCEL_OPERATION {opId}",
                    3,
                    cancellationToken);
                if (response is "CANCELLED" or "CANCELLING" or "NO_OPERATION" or "NOT_CANCELABLE" ||
                    response?.StartsWith("MISMATCH ", StringComparison.Ordinal) == true ||
                    response?.StartsWith("ERROR", StringComparison.OrdinalIgnoreCase) == true)
                    return;
            }
            catch (Exception ex) when (ex is IOException or System.Net.Sockets.SocketException)
            {
                _logger?.LogTrace(ex, "Failed to send CANCEL_OPERATION command for {OpId}", opId);
            }
            if (!_processManager.IsUnityRunning(out _))
                return;
            int delay = cancelIteration switch
            {
                0 => 25,
                1 => 50,
                2 => 100,
                _ => 250
            };
            cancelIteration++;
            await Task.Delay(delay, cancellationToken);
        }
    }

    private bool HasTerminalResult(string opId, string kind)
    {
        if (!Enum.TryParse<UnityOperationKind>(kind, true, out var operationKind)) return false;
        string path = _pathResolver.GetResultFilePath(operationKind, opId);
        return operationKind switch
        {
            UnityOperationKind.Test => TryReadJsonFile<UnityTestRunResult>(path, r => r.OperationId == opId) != null,
            UnityOperationKind.Refresh or UnityOperationKind.Recompile => TryReadJsonFile<UnityRefreshResult>(path, r => r.OperationId == opId) != null,
            _ => TryReadJsonFile<UnityOperationResult>(path, r => r.OperationId == opId) != null
        };
    }

    public virtual async Task<TResult> PollOperationUntilTerminalAsync<TResult>(
        OperationPollingSpec<TResult> spec,
        CancellationToken cancellationToken) where TResult : class, IOperationResult, new()
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            // Fast path: if the correlated terminal result is already on disk
            // (e.g., an already-completed no-op refresh), consume it without
            // acquiring a watcher or issuing a poll round-trip.
            if (TryConsumeTerminalResult(spec, out var immediateResult))
            {
                return immediateResult!;
            }

            using var resultFileWaiter = _watcherPool.CreateWaiter(spec.ResultFilePath);
            int pollIteration = 0;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                resultFileWaiter.ConsumeSignal();

                // 1. Poll tick (e.g. running state progress updates)
                if (spec.OnPollTick != null)
                {
                    await spec.OnPollTick(cancellationToken);
                }

                // 2. Authoritative check: terminal result file
                if (TryConsumeTerminalResult(spec, out var result))
                {
                    return result!;
                }

                // 2b. On iteration 0, when the shared watcher is active, wait briefly
                // before issuing the first POLL_* so fast (<10ms) operations complete
                // with zero socket poll round-trips.
                if (pollIteration == 0 && resultFileWaiter.IsWatching)
                {
                    int initialWaitMs = AdaptiveBackoff.CalculateDelayMs(0, spec.PollIntervalMs);
                    if (initialWaitMs > 0)
                    {
                        await resultFileWaiter.WaitAsync(initialWaitMs, cancellationToken);
                        resultFileWaiter.ConsumeSignal();

                        if (TryConsumeTerminalResult(spec, out var fastResult))
                        {
                            return fastResult!;
                        }
                    }

                    pollIteration = 1;
                }

                // 3. Poll socket
                string? pollResp = await UnitySocketTransport.SendCommandWithCachedPortAsync(
                    _processManager,
                    _socketTransport,
                    _pathResolver.ProjectRoot,
                    spec.PollCommand,
                    spec.PollTimeoutSeconds,
                    cancellationToken);

                if (pollResp == null)
                {
                    // Socket communication failed or port file is missing. Check if Unity process has died.
                    if (!_processManager.IsUnityRunning(out _))
                    {
                        _watcherPool.InvalidateForFilePath(spec.ResultFilePath);

                        // Brief grace period in case result was written as process exited
                        await Task.Delay(300, cancellationToken);
                        if (TryConsumeTerminalResult(spec, out var finalCheck))
                        {
                            return finalCheck!;
                        }

                        return new TResult
                        {
                            OperationId = spec.OperationId,
                            Success = false,
                            Interrupted = true,
                            Message = $"Unity background process exited unexpectedly during {spec.OperationDisplayName}."
                        };
                    }
                }
                else
                {
                    if (spec.CustomResponseHandler != null)
                    {
                        var custom = await spec.CustomResponseHandler(pollResp, cancellationToken);
                        if (custom != null)
                        {
                            return CompleteResult(spec, custom);
                        }
                    }

                    var immediateTerminal = ProtocolCodec.TryCreateImmediateTerminalResult<TResult>(pollResp, spec.OperationId);
                    if (immediateTerminal != null && immediateTerminal.Interrupted)
                    {
                        return CompleteResult(spec, immediateTerminal);
                    }

                    if (pollResp.StartsWith("BUSY", StringComparison.OrdinalIgnoreCase))
                    {
                        var busyInfo = ProtocolCodec.ParseBusyResponse(pollResp);
                        if (busyInfo.isCompilation)
                        {
                            // Ongoing compilation/refresh; continue polling until compilation finishes and settles
                        }
                        else
                        {
                            if (TryConsumeTerminalResult(spec, out var fileRes))
                            {
                                return fileRes!;
                            }

                            return new TResult
                            {
                                OperationId = spec.OperationId,
                                Success = false,
                                Message = $"Lost ownership of {spec.OperationDisplayName}: {pollResp}"
                            };
                        }
                    }

                    else
                    {
                        var resolved = await ResolveTerminalStateAsync(spec, pollResp, cancellationToken);
                        if (resolved != null)
                        {
                            return resolved;
                        }
                    }
                }

                // 6. After poll hook (e.g. refresh compilation progress)
                if (spec.OnAfterPoll != null)
                {
                    await spec.OnAfterPoll(pollResp, cancellationToken);
                }

                int delay = CalculatePollDelay(spec, pollIteration++);
                await resultFileWaiter.WaitAsync(delay, cancellationToken);
            }
        }
        catch (OperationCanceledException)
        {
            if (spec.ShouldCancelOnAborted && !string.IsNullOrEmpty(spec.Kind))
            {
                await CancelOperationAsync(spec.OperationId, spec.Kind, CancellationToken.None);
            }
            throw;
        }
    }

    private static async Task<TResult?> ResolveTerminalStateAsync<TResult>(
        OperationPollingSpec<TResult> spec,
        string pollResp,
        CancellationToken cancellationToken) where TResult : class, IOperationResult, new()
    {
        if (string.Equals(pollResp, "IDLE", StringComparison.OrdinalIgnoreCase))
        {
            // Always re-check terminal result file before declaring unexpected idle failure.
            // On Windows NTFS, allow a brief grace period for directory entry settlement if the Editor completed the operation.
            for (int attempt = 0; attempt < 5; attempt++)
            {
                if (TryConsumeTerminalResult(spec, out var fileRes))
                {
                    return fileRes!;
                }

                if (attempt < 4)
                {
                    await Task.Delay(50, cancellationToken);
                }
            }

            return new TResult
            {
                OperationId = spec.OperationId,
                Success = false,
                Message = $"{spec.OperationDisplayName} is no longer recognized by the Editor (Editor is idle)."
            };
        }

        var terminal = ProtocolCodec.TryCreateImmediateTerminalResult<TResult>(pollResp, spec.OperationId);
        if (terminal != null)
        {
            if (TryConsumeTerminalResult(spec, out var terminalRes))
            {
                return terminalRes!;
            }

            return CompleteResult(spec, terminal);
        }

        if (pollResp.StartsWith("SUCCESS", StringComparison.OrdinalIgnoreCase))
        {
            if (TryConsumeTerminalResult(spec, out var terminalRes))
            {
                return terminalRes!;
            }

            if (spec.RequireDurableResult)
            {
                return null;
            }

            string payload = ProtocolCodec.StripStatusPrefix(pollResp);
            var successRes = new TResult
            {
                OperationId = spec.OperationId,
                Success = true,
                Message = pollResp
            };
            if (successRes is UnityOperationResult opRes)
            {
                opRes.Payload = ProtocolCodec.UnescapeLine(payload);
            }
            return CompleteResult(spec, successRes);
        }

        return null;
    }

    public void Dispose()
    {
        _watcherPool.Dispose();
    }

    private static bool TryConsumeTerminalResult<TResult>(
        OperationPollingSpec<TResult> spec,
        out TResult? result) where TResult : class, IOperationResult, new()
    {
        var fileRes = TryReadJsonFile(spec.ResultFilePath, spec.IsMatch);
        if (fileRes != null)
        {
            result = CompleteResult(spec, fileRes);
            return true;
        }

        result = null;
        return false;
    }

    private static TResult CompleteResult<TResult>(
        OperationPollingSpec<TResult> spec,
        TResult result) where TResult : class, IOperationResult, new()
    {
        TResult completed = spec.OnResultFound != null ? spec.OnResultFound(result) : result;
        DeleteResultFileSilently(spec);
        return completed;
    }

    private static void DeleteResultFileSilently<TResult>(OperationPollingSpec<TResult> spec) where TResult : class, IOperationResult, new()
    {
        if (string.IsNullOrEmpty(spec.ResultFilePath)) return;

        bool shouldDelete = spec.DeleteResultFileOnCompletion ?? IsOperationScopedResultFile(spec.ResultFilePath, spec.OperationId);
        if (!shouldDelete) return;

        try
        {
            if (File.Exists(spec.ResultFilePath))
            {
                File.Delete(spec.ResultFilePath);
            }
        }
        catch { }
    }

    internal static bool IsOperationScopedResultFile(string filePath, string? operationId)
    {
        if (string.IsNullOrEmpty(filePath) || string.IsNullOrEmpty(operationId)) return false;
        string fileName = Path.GetFileName(filePath);
        return fileName.Contains(operationId, StringComparison.OrdinalIgnoreCase);
    }

    internal static int CalculatePollDelay<TResult>(OperationPollingSpec<TResult> spec, int pollIteration) where TResult : class, IOperationResult, new()
    {
        if (!spec.AdaptivePolling)
        {
            return spec.PollIntervalMs;
        }

        return AdaptiveBackoff.CalculateDelayMs(pollIteration, spec.PollIntervalMs);
    }
}
