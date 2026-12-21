using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;

namespace UnityLeanMcp.Mcp;

public partial class UnityProcessManager
{
    internal string DetermineLaunchMode()
    {
        if (!string.IsNullOrWhiteSpace(LaunchMode))
        {
            return string.Equals(LaunchMode, "Batchmode", StringComparison.OrdinalIgnoreCase) ? "Batchmode" : "GUI";
        }

        string? batchmodeEnv = Environment.GetEnvironmentVariable("UNITY_BATCHMODE");
        if (!string.IsNullOrWhiteSpace(batchmodeEnv))
        {
            return IsTruthy(batchmodeEnv) ? "Batchmode" : "GUI";
        }

        return "GUI";
    }

    private static bool IsTruthy(string value) =>
        string.Equals(value, "1", StringComparison.Ordinal) ||
        string.Equals(value, "true", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(value, "yes", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Ensures the project has a live Unity socket, auto-starting Unity in interactive mode only when
    /// no project-scoped endpoint responds to PING and process discovery finds no existing Editor.
    /// </summary>
    public async Task EnsureUnityRunningAsync(
        IProgress<ProgressNotificationValue>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (await IsSocketReadyAsync(2, cancellationToken))
        {
            _logger.LogInformation("Unity socket server for this project is already ready.");
            return;
        }

        if (IsUnityRunning(out int? existingPid))
        {
            _logger.LogInformation("Unity is running (PID {Pid}) but socket is not ready yet. Waiting for readiness...", existingPid);
            await WaitForSocketReadinessAsync(null, cancellationToken, progress: progress);
            return;
        }

        using FileStream startupLock = await AcquireStartupLockAsync(progress, cancellationToken);
        if (await IsSocketReadyAsync(2, cancellationToken))
        {
            _logger.LogInformation("Unity socket server for this project became ready while waiting for startup ownership.");
            return;
        }

        if (IsUnityRunning(out existingPid))
        {
            _logger.LogInformation("Unity is running (PID {Pid}) but socket is not ready yet. Waiting for readiness...", existingPid);
            await WaitForSocketReadinessAsync(null, cancellationToken, progress: progress);
            return;
        }

        UnityLocatorResult locatorResult = _executableLocator.FindUnityExecutable();
        if (!locatorResult.Success)
        {
            string? version = GetProjectEditorVersion();
            string diagnostic = locatorResult.Diagnostic ??
                                "No candidate matched a Unity Editor installation layout.";
            throw new FileNotFoundException(
                $"Unity executable not found for project at '{_pathResolver.ProjectRoot}' (version: {version ?? "unknown"}). " +
                $"{diagnostic} " +
                "Set the UNITY_PATH or UNITY_EDITOR environment variable or install Unity via Unity Hub.");
        }

        string unityExe = locatorResult.ExecutablePath!;
        string launchMode = DetermineLaunchMode();
        bool isBatchmode = string.Equals(launchMode, "Batchmode", StringComparison.OrdinalIgnoreCase);

        _logger.LogInformation("Auto-starting Unity Editor in {Mode} mode from '{UnityExe}'...", isBatchmode ? "batchmode" : "interactive", unityExe);

        Directory.CreateDirectory(_pathResolver.TempDir);
        DeleteFileSilently(_pathResolver.LogFile);
        DeleteFileSilently(_pathResolver.PidFile);
        DeleteFileSilently(GetPidIdentityFilePath());
        DeleteFileSilently(_pathResolver.CompilationErrorsFile);
        InvalidatePortCache();

        long initialLogOffset = 0;
        if (File.Exists(_pathResolver.LogFile))
        {
            try
            {
                initialLogOffset = new FileInfo(_pathResolver.LogFile).Length;
            }
            catch
            {
                initialLogOffset = 0;
            }
        }

        string projectRootArg = UnityLeanMcp.RealPathResolver.TrimTrailingSeparators(_pathResolver.ProjectRoot);
        string logFileArg = UnityLeanMcp.RealPathResolver.TrimTrailingSeparators(_pathResolver.LogFile);

        var psi = new ProcessStartInfo
        {
            FileName = unityExe,
            WorkingDirectory = projectRootArg,
            UseShellExecute = false,
            CreateNoWindow = isBatchmode
        };

        if (isBatchmode)
        {
            psi.ArgumentList.Add("-batchmode");
            psi.ArgumentList.Add("-nographics");
        }

        psi.ArgumentList.Add("-projectPath");
        psi.ArgumentList.Add(projectRootArg);
        psi.ArgumentList.Add("-logFile");
        psi.ArgumentList.Add(logFileArg);

        Process proc;
        try
        {
            proc = (ProcessStarter ?? Process.Start)(psi) ?? throw new InvalidOperationException("Failed to launch Unity process.");
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"Failed to launch Unity process at '{unityExe}': {ex.Message}", ex);
        }

        using (proc)
        {
            try
            {
                _processIdentityStore.Write(proc, unityExe, _pathResolver.ProjectRoot, isBatchmode ? "Batchmode" : "GUI");
                FileIoRetryHelper.WriteTextAtomically(_pathResolver.PidFile, proc.Id.ToString());
            }
            catch (Exception ex)
            {
                DeleteFileSilently(_pathResolver.PidFile);
                DeleteFileSilently(GetPidIdentityFilePath());
                try
                {
                    if (!proc.HasExited)
                    {
                        proc.Kill(entireProcessTree: true);
                        proc.WaitForExit();
                    }
                }
                catch (Exception cleanupException)
                {
                    _logger.LogWarning(cleanupException, "Failed to clean up Unity after startup ownership publication failed.");
                }

                throw new InvalidOperationException(
                    $"Failed to publish startup ownership for Unity process {proc.Id}.", ex);
            }

            string modeLabel = isBatchmode ? "batchmode" : "interactive";
            _logger.LogInformation("Unity process started with PID {Pid}. Waiting for socket server...", proc.Id);
            progress?.Report(new ProgressNotificationValue
            {
                Progress = 2,
                Total = 100,
                Message = $"Starting Unity Editor ({modeLabel}, PID {proc.Id})..."
            });
            await WaitForSocketReadinessAsync(proc, cancellationToken, initialLogOffset, progress);
        }
    }

    internal const int StartupReadinessMaxPollIntervalMs = 250;

    internal virtual async Task WaitForSocketReadinessAsync(
        Process? startedProcess,
        CancellationToken cancellationToken,
        long initialLogOffset = 0,
        IProgress<ProgressNotificationValue>? progress = null)
    {
        long startupLogOffset = initialLogOffset;
        string pendingLogFragment = string.Empty;
        string? lastMilestone = null;
        int progressValue = 3;
        int pollIteration = 0;
        string? lastReportedProgressMessage = null;
        Stopwatch? progressStopwatch = null;
        TimeSpan lastProgressReport = TimeSpan.MinValue;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (startedProcess != null && startedProcess.HasExited)
            {
                await ThrowIfNewStartupCompilationErrorsAsync(initialLogOffset, cancellationToken);

                string logSnippet = GetLogSnippet(initialLogOffset);
                throw new InvalidOperationException(
                    $"Unity background process exited unexpectedly with exit code {startedProcess.ExitCode}.\n{logSnippet}");
            }

            string? startupScanText = null;
            if (startedProcess != null)
            {
                long previousOffset = startupLogOffset;
                (startupLogOffset, string delta, bool readSucceeded) = await TryReadStartupLogDeltaAsync(startupLogOffset, cancellationToken);
                if (startupLogOffset < previousOffset)
                {
                    lastMilestone = null;
                    pendingLogFragment = string.Empty;
                }

                if (readSucceeded && !string.IsNullOrEmpty(delta))
                {
                    startupScanText = string.IsNullOrEmpty(pendingLogFragment)
                        ? delta
                        : pendingLogFragment + delta;
                    pendingLogFragment = ExtractTrailingIncompleteLine(startupScanText);

                    if (_logScanner.HasCompilationErrors(startupScanText))
                    {
                        await ThrowStartupCompilationErrorsFromOffsetAsync(initialLogOffset, startupScanText, cancellationToken);
                    }
                }
            }

            string? refreshState = await ProbeSocketCommandAsync("POLL_REFRESH", 2, cancellationToken);
            if (refreshState != null)
            {
                if (refreshState == "READY" || refreshState == "PLAYMODE" || refreshState == "COMPILATION_ERROR")
                {
                    _logger.LogInformation("Unity socket server is ready (state: {State}).", refreshState);
                    return;
                }
            }
            else if (startedProcess == null && !IsUnityRunning(out _))
            {
                throw new InvalidOperationException("Unity background process is not running.");
            }

            if (startedProcess != null && !string.IsNullOrEmpty(startupScanText))
            {
                string? detectedMilestone = _logScanner.ExtractLatestStartupMilestone(startupScanText);
                if (!string.IsNullOrEmpty(detectedMilestone))
                {
                    lastMilestone = detectedMilestone;
                }
            }

            string progressMessage = !string.IsNullOrWhiteSpace(refreshState)
                ? $"Waiting for Unity Editor ({refreshState})..."
                : lastMilestone ?? "Waiting for Unity Editor socket...";

            ReportReadinessProgress(
                progress,
                progressMessage,
                ref progressValue,
                ref lastReportedProgressMessage,
                ref progressStopwatch,
                ref lastProgressReport);

            int delayMs = AdaptiveBackoff.CalculateDelayMs(pollIteration++, StartupReadinessMaxPollIntervalMs);
            await Task.Delay(delayMs, cancellationToken);
        }
    }

    private static void ReportReadinessProgress(
        IProgress<ProgressNotificationValue>? progress,
        string progressMessage,
        ref int progressValue,
        ref string? lastReportedProgressMessage,
        ref Stopwatch? progressStopwatch,
        ref TimeSpan lastProgressReport)
    {
        if (progress == null)
        {
            return;
        }

        progressStopwatch ??= Stopwatch.StartNew();
        TimeSpan elapsed = progressStopwatch.Elapsed;
        bool messageChanged = !string.Equals(lastReportedProgressMessage, progressMessage, StringComparison.Ordinal);
        if (!messageChanged &&
            lastProgressReport != TimeSpan.MinValue &&
            elapsed - lastProgressReport < TimeSpan.FromSeconds(1))
        {
            return;
        }

        lastReportedProgressMessage = progressMessage;
        lastProgressReport = elapsed;
        progress.Report(new ProgressNotificationValue
        {
            Progress = progressValue,
            Total = 100,
            Message = progressMessage
        });

        progressValue = Math.Min(9, progressValue + 1);
    }

    private async Task<FileStream> AcquireStartupLockAsync(
        IProgress<ProgressNotificationValue>? progress,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(_pathResolver.TempDir);
        Stopwatch? waitStopwatch = null;
        TimeSpan lastProgressReport = TimeSpan.MinValue;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                return new FileStream(
                    _pathResolver.StartupLockFile,
                    FileMode.OpenOrCreate,
                    FileAccess.ReadWrite,
                    FileShare.None,
                    bufferSize: 4096,
                    options: FileOptions.SequentialScan);
            }
            catch (IOException) when (File.Exists(_pathResolver.StartupLockFile))
            {
                ReportLockContentionProgress(progress, ref waitStopwatch, ref lastProgressReport);
                await Task.Delay(100, cancellationToken);
            }
            catch (UnauthorizedAccessException) when (File.Exists(_pathResolver.StartupLockFile))
            {
                ReportLockContentionProgress(progress, ref waitStopwatch, ref lastProgressReport);
                await Task.Delay(100, cancellationToken);
            }
        }
    }

    private static void ReportLockContentionProgress(
        IProgress<ProgressNotificationValue>? progress,
        ref Stopwatch? waitStopwatch,
        ref TimeSpan lastProgressReport)
    {
        if (progress == null)
        {
            return;
        }

        waitStopwatch ??= Stopwatch.StartNew();
        TimeSpan elapsed = waitStopwatch.Elapsed;
        if (lastProgressReport == TimeSpan.MinValue || elapsed - lastProgressReport >= TimeSpan.FromSeconds(1))
        {
            lastProgressReport = elapsed;
            progress.Report(new ProgressNotificationValue
            {
                Progress = 1,
                Total = 100,
                Message = "Waiting for another Unity Editor startup to finish..."
            });
        }
    }

    private async Task<(long NextOffset, string Delta, bool ReadSucceeded)> TryReadStartupLogDeltaAsync(
        long currentOffset,
        CancellationToken cancellationToken)
    {
        if (!File.Exists(_pathResolver.LogFile))
        {
            return (0, string.Empty, true);
        }

        try
        {
            if (StartupLogReader != null)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string text = StartupLogReader(_pathResolver.LogFile, currentOffset);
                long nextOffset = currentOffset + Encoding.UTF8.GetByteCount(text);
                return (nextOffset, text, true);
            }

            (string delta, long nextOffsetFromFile) = await FileIoRetryHelper.ReadFileDeltaWithRetryAsync(
                _pathResolver.LogFile,
                currentOffset,
                cancellationToken: cancellationToken).ConfigureAwait(false);
            return (nextOffsetFromFile, delta, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(
                ex,
                "Could not read Unity background log '{LogFile}' from offset {Offset}; skipping startup log scan on this poll.",
                _pathResolver.LogFile,
                currentOffset);
            return (currentOffset, string.Empty, false);
        }
    }

    private static string ExtractTrailingIncompleteLine(string text)
    {
        int lastNewline = text.LastIndexOf('\n');
        if (lastNewline < 0)
        {
            return text;
        }

        return lastNewline == text.Length - 1
            ? string.Empty
            : text[(lastNewline + 1)..];
    }

    private Task<string> ReadStartupLogFromOffsetAsync(long offset, CancellationToken cancellationToken)
    {
        if (StartupLogReader != null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(StartupLogReader(_pathResolver.LogFile, offset));
        }

        return FileIoRetryHelper.ReadFileWithRetryAsync(
            _pathResolver.LogFile,
            fromOffset: offset,
            cancellationToken: cancellationToken);
    }

    private async Task ThrowStartupCompilationErrorsFromOffsetAsync(
        long initialLogOffset,
        string fallbackLogText,
        CancellationToken cancellationToken)
    {
        string logText;
        try
        {
            logText = await ReadStartupLogFromOffsetAsync(initialLogOffset, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(
                ex,
                "Could not re-read Unity background log '{LogFile}' from offset {Offset}; using incremental log delta for compilation diagnostics.",
                _pathResolver.LogFile,
                initialLogOffset);
            logText = fallbackLogText;
        }

        var errorLines = _logScanner.ExtractUniqueCompilationLines(logText);
        if (errorLines.Count == 0)
        {
            errorLines = _logScanner.ExtractUniqueCompilationLines(fallbackLogText);
        }

        PublishAndThrowStartupCompilationErrors(errorLines);
    }

    private async Task ThrowIfNewStartupCompilationErrorsAsync(
        long initialLogOffset,
        CancellationToken cancellationToken)
    {
        if (!File.Exists(_pathResolver.LogFile))
        {
            return;
        }

        string logText;
        try
        {
            logText = await ReadStartupLogFromOffsetAsync(initialLogOffset, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(
                ex,
                "Could not read Unity background log '{LogFile}' from offset {Offset}; skipping startup compilation check on this poll.",
                _pathResolver.LogFile,
                initialLogOffset);
            return;
        }

        if (!_logScanner.HasCompilationErrors(logText))
        {
            return;
        }

        var errorLines = _logScanner.ExtractUniqueCompilationLines(logText);
        PublishAndThrowStartupCompilationErrors(errorLines);
    }

    private void PublishAndThrowStartupCompilationErrors(List<string> errorLines)
    {
        _logger.LogError("Compilation errors detected in Unity background log during startup.");
        try
        {
            Directory.CreateDirectory(_pathResolver.TempDir);
            File.WriteAllLines(_pathResolver.CompilationErrorsFile, errorLines);
        }
        catch { }

        throw new UnityCompilationException(
            string.Join(Environment.NewLine, errorLines),
            errorLines);
    }

    private string GetLogSnippet(long initialOffset = 0) =>
        _logScanner.GetLogSnippet(_pathResolver.LogFile, initialOffset);
}
