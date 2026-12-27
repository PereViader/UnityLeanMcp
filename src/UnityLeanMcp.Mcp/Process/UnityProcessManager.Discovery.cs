using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Extensions.Logging;

namespace UnityLeanMcp.Mcp;

public partial class UnityProcessManager
{
    /// <summary>
    /// Detects Unity process liveness (checking Temp/unity_lean_mcp_process.pid, Temp/UnityLockfile, and system processes)
    /// on Windows, macOS, and Linux.
    /// </summary>
    public virtual bool IsUnityRunning(out int? processId)
    {
        if (TryFindRunningPidFromPidFiles(out processId))
        {
            return true;
        }

        if (TryFindRunningPidFromLockFile(out processId))
        {
            return true;
        }

        int? sysPid = FindProjectUnityPid();
        if (sysPid.HasValue)
        {
            processId = sysPid;
            return true;
        }

        processId = null;
        return false;
    }

    internal virtual Process[] GetUnityProcesses()
    {
        if (ProcessProvider != null)
        {
            return ProcessProvider();
        }

        try
        {
            var processes = Process.GetProcessesByName("Unity");
            if (processes.Length == 0 && !RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                processes = Process.GetProcessesByName("unity-editor");
            }
            return processes;
        }
        catch
        {
            return Array.Empty<Process>();
        }
    }

    internal int? FindProjectUnityPid(Process[]? candidateProcesses = null)
    {
        bool ownsProcesses = candidateProcesses == null && ProcessProvider == null;
        var processes = candidateProcesses ?? GetUnityProcesses();
        try
        {
            if (processes.Length == 0)
            {
                return null;
            }

            // A single candidate is not ownership proof. Accept only a
            // matching durable identity or a command line that explicitly
            // targets this project, and reject an ambiguous set of proven
            // candidates rather than returning an arbitrary PID.
            int? provenPid = null;
            if (_processIdentityStore.TryRead(out var identity))
            {
                foreach (var proc in processes)
                {
                    try
                    {
                        if (_processIdentityStore.Matches(proc, identity, _pathResolver.ProjectRoot))
                        {
                            if (provenPid.HasValue)
                            {
                                return null;
                            }

                            provenPid = proc.Id;
                        }
                    }
                    catch { }
                }
            }

            foreach (var proc in processes)
            {
                try
                {
                    if (!TryGetProcessCommandLine(proc, out string commandLine) ||
                        !CommandLineTargetsProject(commandLine, proc.Id))
                    {
                        continue;
                    }

                    if (provenPid.HasValue && provenPid.Value != proc.Id)
                    {
                        return null;
                    }

                    provenPid = proc.Id;
                }
                catch { }
            }

            return provenPid;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to query system Unity processes.");
            return null;
        }
        finally
        {
            if (ownsProcesses && processes != null)
            {
                foreach (var p in processes)
                {
                    try { p.Dispose(); } catch { }
                }
            }
        }
    }

    internal bool CommandLineTargetsProject(string commandLine, int? processId = null) =>
        UnityProcessCommandLineReader.CommandLineTargetsProject(
            commandLine,
            _pathResolver.ProjectRoot,
            processId,
            LinuxProcessCwdProvider);

    public virtual string GetUnityMode(int? pid = null)
    {
        if (!pid.HasValue && !IsUnityRunning(out pid))
        {
            return "Unknown";
        }

        if (pid.HasValue && _processIdentityStore.TryRead(out var identity) && identity.ProcessId == pid.Value)
        {
            return string.IsNullOrWhiteSpace(identity.Mode) ? "GUI" : identity.Mode;
        }

        if (pid.HasValue)
        {
            try
            {
                using var process = Process.GetProcessById(pid.Value);
                if (TryGetProcessCommandLine(process, out string commandLine) &&
                    commandLine.Contains("batchmode", StringComparison.OrdinalIgnoreCase))
                {
                    return "Batchmode";
                }
            }
            catch { }
        }

        return "GUI";
    }

    private bool TryFindRunningPidFromPidFiles(out int? processId)
    {
        processId = null;

        string pidIdentityFile = GetPidIdentityFilePath();
        if (_processIdentityStore.TryRead(out var identity) && identity.ProcessId > 0)
        {
            if (IsOwnedPid(identity.ProcessId, identity))
            {
                processId = identity.ProcessId;
                return true;
            }

            DeleteFileSilently(_pathResolver.PidFile);
            DeleteFileSilently(pidIdentityFile);
            return false;
        }

        if (!File.Exists(_pathResolver.PidFile))
        {
            return false;
        }

        try
        {
            string pidText = FileIoRetryHelper.ReadFileWithRetry(_pathResolver.PidFile).Trim();
            if (int.TryParse(pidText, out int rawPid) && rawPid > 0 && IsOwnedPid(rawPid))
            {
                processId = rawPid;
                return true;
            }

            DeleteFileSilently(_pathResolver.PidFile);
            DeleteFileSilently(pidIdentityFile);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Error reading pid file {PidFile}", _pathResolver.PidFile);
        }

        return false;
    }

    private bool TryFindRunningPidFromLockFile(out int? processId)
    {
        processId = null;

        string lockFilePath = Path.Combine(_pathResolver.TempDir, "UnityLockfile");
        if (!File.Exists(lockFilePath))
        {
            lockFilePath = Path.Combine(_pathResolver.TempDir, "UnityLockFile");
        }

        if (!File.Exists(lockFilePath))
        {
            return false;
        }

        bool? isLocked = null;
        bool CheckIsLocked() => isLocked ??= FileIoRetryHelper.IsFileLocked(lockFilePath);

        if (TryReadLockFilePid(lockFilePath, out int lockPid) &&
            IsLockFilePidAlive(lockPid, CheckIsLocked))
        {
            processId = lockPid;
            return true;
        }

        if (!CheckIsLocked())
        {
            return false;
        }

        int? projectPid = FindProjectUnityPid();
        if (projectPid.HasValue)
        {
            processId = projectPid.Value;
            return true;
        }

        processId = null;
        _logger.LogInformation(
            "Unity project lockfile {LockFile} is held but its process cannot be attributed; waiting for the existing Editor socket.",
            lockFilePath);
        return true;
    }

    internal static bool TryReadLockFilePid(string lockFilePath, out int lockPid)
    {
        lockPid = 0;
        try
        {
            var fileInfo = new FileInfo(lockFilePath);
            if (fileInfo.Length == 4)
            {
                byte[] bytes = File.ReadAllBytes(lockFilePath);
                if (bytes.Length == 4)
                {
                    if (AreAllAsciiDigits(bytes))
                    {
                        string text = Encoding.ASCII.GetString(bytes);
                        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out lockPid);
                    }
                    else
                    {
                        lockPid = BitConverter.ToInt32(bytes, 0);
                    }
                }
            }
            else if (fileInfo.Length > 0)
            {
                string text = FileIoRetryHelper.ReadFileWithRetry(lockFilePath, maxRetries: 1).Trim();
                int.TryParse(text, out lockPid);
            }
        }
        catch
        {
            lockPid = 0;
        }

        return lockPid > 0;
    }

    private static bool AreAllAsciiDigits(ReadOnlySpan<byte> bytes)
    {
        foreach (byte b in bytes)
        {
            if (b < (byte)'0' || b > (byte)'9')
            {
                return false;
            }
        }

        return bytes.Length > 0;
    }

    private bool IsLockFilePidAlive(int lockPid, Func<bool> checkIsLocked)
    {
        if (IsOwnedPid(lockPid))
        {
            return true;
        }

        try
        {
            using var proc = Process.GetProcessById(lockPid);
            if (proc.HasExited ||
                (!proc.ProcessName.Contains("Unity", StringComparison.OrdinalIgnoreCase) &&
                 !proc.ProcessName.Contains("unity-editor", StringComparison.OrdinalIgnoreCase)))
            {
                return false;
            }

            if (TryGetProcessCommandLine(proc, out string commandLine))
            {
                return CommandLineTargetsProject(commandLine, proc.Id);
            }

            return checkIsLocked() || RuntimeInformation.IsOSPlatform(OSPlatform.Linux);
        }
        catch
        {
            return false;
        }
    }

    private bool IsOwnedPid(int pid, UnityProcessIdentityRecord? cachedIdentity = null)
    {
        if (ProcessProvider != null)
        {
            try
            {
                foreach (var candidate in ProcessProvider())
                {
                    if (candidate.Id == pid && !candidate.HasExited)
                    {
                        return true;
                    }
                }
            }
            catch { }

            return false;
        }

        UnityProcessIdentityRecord identity;
        if (cachedIdentity != null)
        {
            if (cachedIdentity.ProcessId != pid)
            {
                return false;
            }

            identity = cachedIdentity;
        }
        else if (!_processIdentityStore.TryRead(out identity) || identity.ProcessId != pid)
        {
            return false;
        }

        try
        {
            using var proc = Process.GetProcessById(pid);
            return _processIdentityStore.Matches(proc, identity, _pathResolver.ProjectRoot);
        }
        catch
        {
            return false;
        }
    }

    private bool TryGetOwnedProcessForTermination(int pid, out Process? process) =>
        _processIdentityStore.TryGetOwnedProcess(pid, _pathResolver.ProjectRoot, out process);

    private bool TryGetProcessCommandLine(Process process, out string commandLine)
    {
        commandLine = string.Empty;
        if (ProcessCommandLineProvider != null)
        {
            try
            {
                commandLine = ProcessCommandLineProvider(process) ?? string.Empty;
                return !string.IsNullOrEmpty(commandLine);
            }
            catch
            {
                return false;
            }
        }

        return UnityProcessCommandLineReader.TryRead(process.Id, out commandLine);
    }
}
