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
    private const int MaxStartupOutputTailCharacters = 4 * 1024;
    private ActiveStartupOutput? _activeStartupOutput;

    private sealed class ActiveStartupOutput
    {
        public StartupOutputCapture Stdout { get; } = new(MaxStartupOutputTailCharacters);
        public StartupOutputCapture Stderr { get; } = new(MaxStartupOutputTailCharacters);
        public Task DrainTask { get; set; } = Task.CompletedTask;

        public void Detach()
        {
            Stdout.Detach();
            Stderr.Detach();
        }

        public string FormatDiagnosticTail()
        {
            string stdout = Stdout.GetText();
            string stderr = Stderr.GetText();
            if (string.IsNullOrWhiteSpace(stdout) && string.IsNullOrWhiteSpace(stderr))
            {
                return string.Empty;
            }

            var sb = new StringBuilder();
            if (!string.IsNullOrWhiteSpace(stdout))
            {
                sb.AppendLine("Standard output tail:");
                sb.AppendLine(stdout.TrimEnd());
            }

            if (!string.IsNullOrWhiteSpace(stderr))
            {
                sb.AppendLine("Standard error tail:");
                sb.AppendLine(stderr.TrimEnd());
            }

            return sb.ToString().TrimEnd();
        }
    }

    internal sealed class StartupOutputCapture
    {
        private const string TruncationMarker = "... (output truncated; showing the most recent output)\n";
        private readonly object _gate = new();
        private readonly int _maxCharacters;
        private readonly StringBuilder _buffer;
        private bool _truncated;
        private bool _detached;

        public StartupOutputCapture(int maxCharacters)
        {
            if (maxCharacters <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(maxCharacters));
            }

            _maxCharacters = maxCharacters;
            _buffer = new StringBuilder(Math.Min(maxCharacters, 1024));
        }

        public void Append(string value)
        {
            if (string.IsNullOrEmpty(value))
            {
                return;
            }

            lock (_gate)
            {
                if (_detached)
                {
                    return;
                }

                _buffer.Append(value);
                if (_buffer.Length > _maxCharacters)
                {
                    _buffer.Remove(0, _buffer.Length - _maxCharacters);
                    _truncated = true;
                }
            }
        }

        public string GetText()
        {
            lock (_gate)
            {
                if (_detached)
                {
                    return string.Empty;
                }

                string text = _buffer.ToString();
                return _truncated ? TruncationMarker + text : text;
            }
        }

        public void Detach()
        {
            lock (_gate)
            {
                _detached = true;
                _buffer.Clear();
                _truncated = false;
            }
        }
    }

    private static StreamReader? TryGetRedirectedStream(Process proc, Func<Process, StreamReader> accessor)
    {
        try
        {
            return accessor(proc);
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    private static async Task DrainStartupStreamAsync(StreamReader reader, StartupOutputCapture capture)
    {
        char[] buffer = new char[1024];
        try
        {
            int read;
            while ((read = await reader.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false)) > 0)
            {
                capture.Append(new string(buffer, 0, read));
            }
        }
        catch (ObjectDisposedException)
        {
            // Process disposal can close redirected streams once startup completes.
        }
        catch (IOException)
        {
            // Broken pipe during child exit or teardown.
        }
        finally
        {
            try
            {
                reader.Dispose();
            }
            catch
            {
                // Ignore disposal errors on already-closed process streams.
            }
        }
    }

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
            CreateNoWindow = isBatchmode,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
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
                proc.StandardInput.Close();
            }
            catch (InvalidOperationException)
            {
                // Injected test processes may not redirect stdin.
            }

            StreamReader? stdout = TryGetRedirectedStream(proc, p => p.StandardOutput);
            StreamReader? stderr = TryGetRedirectedStream(proc, p => p.StandardError);
            ActiveStartupOutput? startupOutput = null;
            if (stdout != null || stderr != null)
            {
                startupOutput = new ActiveStartupOutput();
                var drainTasks = new List<Task>(2);
                if (stdout != null)
                {
                    drainTasks.Add(DrainStartupStreamAsync(stdout, startupOutput.Stdout));
                }

                if (stderr != null)
                {
                    drainTasks.Add(DrainStartupStreamAsync(stderr, startupOutput.Stderr));
                }

                startupOutput.DrainTask = Task.WhenAll(drainTasks);
            }

            try
            {
                _processIdentityStore.Write(proc, unityExe, _pathResolver.ProjectRoot, isBatchmode ? "Batchmode" : "GUI");
                FileIoRetryHelper.WriteTextAtomically(_pathResolver.PidFile, proc.Id.ToString());
            }
            catch (Exception ex)
            {
                startupOutput?.Detach();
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

            _activeStartupOutput = startupOutput;
            try
            {
                await WaitForSocketReadinessAsync(proc, cancellationToken, initialLogOffset, progress);
            }
            finally
            {
                startupOutput?.Detach();
                if (ReferenceEquals(_activeStartupOutput, startupOutput))
                {
                    _activeStartupOutput = null;
                }
            }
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
                string message = $"Unity background process exited unexpectedly with exit code {startedProcess.ExitCode}.\n{logSnippet}";
                if (string.IsNullOrWhiteSpace(logSnippet) && _activeStartupOutput != null)
                {
                    await Task.WhenAny(_activeStartupOutput.DrainTask, Task.Delay(100, cancellationToken));
                    string outputTail = _activeStartupOutput.FormatDiagnosticTail();
                    if (!string.IsNullOrWhiteSpace(outputTail))
                    {
                        message += $"{outputTail}\n";
                    }
                }

                throw new InvalidOperationException(message);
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

    private const int WindowsSharingViolationHResult = unchecked((int)0x80070020);
    private const int WindowsLockViolationHResult = unchecked((int)0x80070021);
    private const int LinuxEAgainErrno = 11;
    private const int MacOsEAgainErrno = 35;

    internal static bool IsStartupLockContention(IOException ex) =>
        IsStartupLockContention(
            ex,
            OperatingSystem.IsWindows(),
            OperatingSystem.IsLinux(),
            OperatingSystem.IsMacOS());

    internal static bool IsStartupLockContention(
        IOException ex,
        bool isWindows,
        bool isLinux,
        bool isMacOS)
    {
        if (isWindows)
        {
            return ex.HResult == WindowsSharingViolationHResult ||
                   ex.HResult == WindowsLockViolationHResult;
        }

        if (isLinux)
        {
            return ex.HResult == LinuxEAgainErrno;
        }

        if (isMacOS)
        {
            return ex.HResult == MacOsEAgainErrno;
        }

        return false;
    }

    private FileStream OpenStartupLockFile() =>
        StartupLockOpener != null
            ? StartupLockOpener(_pathResolver.StartupLockFile)
            : new FileStream(
                _pathResolver.StartupLockFile,
                FileMode.OpenOrCreate,
                FileAccess.ReadWrite,
                FileShare.None,
                bufferSize: 4096,
                options: FileOptions.SequentialScan);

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
                return OpenStartupLockFile();
            }
            catch (IOException ex) when (IsStartupLockContention(ex))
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
