using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;

namespace UnityLeanMcp.Mcp;

public partial class UnityProcessManager : IUnityProcessManager
{
    private readonly IUnityPathResolver _pathResolver;
    private readonly ILogger<UnityProcessManager> _logger;
    private readonly IUnitySocketTransport _socketTransport;
    private readonly IUnityLogScanner _logScanner;
    private readonly IUnityExecutableLocator _executableLocator;
    private readonly IUnityProcessIdentityStore _processIdentityStore;
    private int _cachedPort;

    // These delegates are intentionally internal: they keep process-launch and
    // discovery behavior deterministic in tests without adding test-only
    // concerns to the public manager contract.
    internal Func<ProcessStartInfo, Process?>? ProcessStarter { get; init; }
    internal string? LaunchMode { get; init; }
    internal Func<Process[]>? ProcessProvider { get; init; }
    internal Func<string, long, string>? StartupLogReader { get; init; }
    internal Func<string, FileStream>? StartupLockOpener { get; init; }
    internal Func<Process, string?>? ProcessCommandLineProvider { get; set; }
    internal Func<int, string?>? LinuxProcessCwdProvider { get; set; }

    public IUnityPathResolver PathResolver => _pathResolver;
    public IUnityExecutableLocator ExecutableLocator => _executableLocator;

    public UnityProcessManager(
        IUnityPathResolver pathResolver,
        ILogger<UnityProcessManager> logger,
        IUnitySocketTransport? socketTransport = null,
        IUnityLogScanner? logScanner = null,
        IUnityExecutableLocator? executableLocator = null,
        Func<Process[]>? processProvider = null,
        Func<ProcessStartInfo, Process?>? processStarter = null)
        : this(pathResolver, logger, socketTransport, logScanner, executableLocator, null, processProvider, processStarter)
    {
    }

    internal UnityProcessManager(
        IUnityPathResolver pathResolver,
        ILogger<UnityProcessManager> logger,
        IUnitySocketTransport? socketTransport,
        IUnityLogScanner? logScanner,
        IUnityExecutableLocator? executableLocator,
        IUnityProcessIdentityStore? processIdentityStore,
        Func<Process[]>? processProvider = null,
        Func<ProcessStartInfo, Process?>? processStarter = null)
    {
        _pathResolver = pathResolver ?? throw new ArgumentNullException(nameof(pathResolver));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _socketTransport = socketTransport ?? new UnitySocketTransport(logger);
        _logScanner = logScanner ?? new UnityLogScanner();
        _executableLocator = executableLocator ?? new UnityExecutableLocator(pathResolver, logger);
        _processIdentityStore = processIdentityStore ?? new FileUnityProcessIdentityStore(pathResolver.PidFile);
        ProcessProvider = processProvider;
        ProcessStarter = processStarter;
    }

    public UnityProcessManager(
        string projectRoot,
        ILogger<UnityProcessManager> logger,
        Func<Process[]>? processProvider = null,
        Func<ProcessStartInfo, Process?>? processStarter = null)
        : this(new UnityPathResolver(projectRoot), logger, processProvider: processProvider, processStarter: processStarter)
    {
    }

    public void PurgeOperationState()
    {
        if (IsUnityRunning(out int? runningPid))
        {
            _logger.LogDebug("Preserving operation state because Unity is still running (PID {Pid}).", runningPid);
            return;
        }

        string[] files =
        {
            _pathResolver.TestRunningFile,
            _pathResolver.PidFile,
            GetPidIdentityFilePath(),
            _pathResolver.PortFile
        };

        foreach (var file in files)
        {
            if (File.Exists(file))
            {
                DeleteFileSilently(file);
            }
        }

        InvalidatePortCache();

        if (Directory.Exists(_pathResolver.TempDir))
        {
            try
            {
                var sharedResultFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    Path.GetFullPath(_pathResolver.GetResultFilePath(UnityOperationKind.Refresh)),
                    Path.GetFullPath(_pathResolver.GetResultFilePath(UnityOperationKind.Recompile)),
                    Path.GetFullPath(_pathResolver.GetResultFilePath(UnityOperationKind.Test)),
                    Path.GetFullPath(_pathResolver.GetResultFilePath(UnityOperationKind.Eval))
                };

                var orphanedFiles = Directory.GetFiles(_pathResolver.TempDir, "unity_*_*.json");
                foreach (var orphan in orphanedFiles)
                {
                    // Operation-scoped results are disposable after confirmed Unity
                    // termination. Shared static results are Editor history/state and
                    // must survive cleanup (for example unity_refresh_result.json).
                    if (sharedResultFiles.Contains(Path.GetFullPath(orphan)))
                    {
                        continue;
                    }

                    DeleteFileSilently(orphan);
                }
            }
            catch { }
        }
    }

    public string? FindUnityExecutable() => _executableLocator.FindUnityExecutable().ExecutablePath;

    public string? GetProjectEditorVersion() => _executableLocator.GetProjectEditorVersion();

    public virtual async Task<bool> IsSocketReadyAsync(int timeoutSeconds = 2, CancellationToken cancellationToken = default)
    {
        int port = ReadPortFile();
        if (await _socketTransport.IsSocketReadyAsync(port, PathResolver.ProjectRoot, timeoutSeconds, cancellationToken))
        {
            return true;
        }

        if (port <= 0 || port > 65535)
        {
            return false;
        }

        InvalidatePortCache(port);
        int refreshedPort = ReadPortFile();
        if (refreshedPort <= 0 || refreshedPort > 65535 || refreshedPort == port)
        {
            if (refreshedPort > 0)
            {
                InvalidatePortCache(refreshedPort);
            }
            return false;
        }

        if (await _socketTransport.IsSocketReadyAsync(refreshedPort, PathResolver.ProjectRoot, timeoutSeconds, cancellationToken))
        {
            return true;
        }

        InvalidatePortCache(refreshedPort);
        return false;
    }

    public virtual Task<string?> ProbeSocketCommandAsync(string command, int timeoutSeconds = 2, CancellationToken cancellationToken = default) =>
        UnitySocketTransport.SendCommandWithCachedPortAsync(
            this,
            _socketTransport,
            PathResolver.ProjectRoot,
            command,
            timeoutSeconds,
            cancellationToken);

    public int ReadPortFile()
    {
        int cached = Volatile.Read(ref _cachedPort);
        if (cached > 0 && cached <= 65535)
        {
            return cached;
        }

        int port = ReadPortFileFromDisk();
        if (port > 0 && port <= 65535)
        {
            Volatile.Write(ref _cachedPort, port);
            return port;
        }

        return 0;
    }

    public void InvalidatePortCache(int failedPort = 0)
    {
        if (failedPort <= 0)
        {
            Volatile.Write(ref _cachedPort, 0);
        }
        else
        {
            Interlocked.CompareExchange(ref _cachedPort, 0, failedPort);
        }
    }

    private int ReadPortFileFromDisk()
    {
        if (!File.Exists(_pathResolver.PortFile)) return 0;
        try
        {
            string content = FileIoRetryHelper.ReadFileWithRetry(_pathResolver.PortFile).Trim();
            return int.TryParse(content, out int port) ? port : 0;
        }
        catch
        {
            return 0;
        }
    }

    public virtual async Task<bool> StopUnityAsync(bool force = false, CancellationToken cancellationToken = default)
    {
        if (!IsUnityRunning(out int? pid))
        {
            // A live endpoint without a process identity can belong to an
            // interactive GUI Editor whose command line is unavailable to this
            // host. Do not erase its project state or claim it stopped when we
            // cannot safely identify a process to terminate.
            if (await IsSocketReadyAsync(2, cancellationToken))
            {
                _logger.LogWarning(
                    "Refusing to stop a live Unity socket without verified process ownership for project {ProjectRoot}.",
                    _pathResolver.ProjectRoot);
                return false;
            }

            // Unity is confirmed absent, so stale operation-scoped state can be
            // recovered. Do not perform this cleanup while a process may remain.
            PurgeOperationState();
            return true;
        }

        string mode = GetUnityMode(pid);
        if (mode == "GUI" && !force)
        {
            _logger.LogWarning("Refusing to stop Unity GUI Editor with PID {Pid} without force flag.", pid);
            return false;
        }

        int? targetPid = pid;
        string? exitResponse = null;

        try
        {
            exitResponse = await ProbeSocketCommandAsync("EXIT", 2, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Graceful Unity shutdown request failed.");
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (exitResponse != "EXITING")
        {
            if (IsUnityRunning(out int? currentPid))
            {
                targetPid ??= currentPid;
                if (!targetPid.HasValue || targetPid.Value <= 0 || !TryTerminateOwnedProcess(targetPid.Value))
                {
                    return false;
                }
            }
        }

        await WaitForUnityExitAsync(cancellationToken);
        PurgeOperationState();
        return true;
    }

    public Task<bool> StopUnityAsync(CancellationToken cancellationToken) => StopUnityAsync(false, cancellationToken);

    private async Task WaitForUnityExitAsync(CancellationToken cancellationToken)
    {
        while (IsUnityRunning(out _))
        {
            await Task.Delay(200, cancellationToken);
        }
    }

    private bool TryTerminateOwnedProcess(int pid)
    {
        if (!TryGetOwnedProcessForTermination(pid, out Process? process) || process == null)
        {
            _logger.LogWarning(
                "Refusing fallback Unity termination for PID {Pid}: the recorded process identity no longer matches.",
                pid);
            return false;
        }

        using (process)
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                    process.WaitForExit();
                }

                return true;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Fallback Unity termination failed for PID {Pid}.", pid);
                return false;
            }
        }
    }

    private static void DeleteFileSilently(string path)
    {
        try { File.Delete(path); } catch { }
    }

    private string GetPidIdentityFilePath() => _processIdentityStore.FilePath;
}
