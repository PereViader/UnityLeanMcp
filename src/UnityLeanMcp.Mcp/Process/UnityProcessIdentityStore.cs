using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;

namespace UnityLeanMcp.Mcp;

internal interface IUnityProcessIdentityStore
{
    string FilePath { get; }

    bool TryRead(out UnityProcessIdentityRecord identity);

    void Write(Process process, string executablePath, string projectRoot, string mode = "GUI");

    bool Matches(Process process, UnityProcessIdentityRecord identity, string projectRoot);

    bool TryGetOwnedProcess(int processId, string projectRoot, out Process? process);
}

internal sealed class UnityProcessIdentityRecord
{
    public int ProcessId { get; init; }
    public long StartTimeUtcTicks { get; init; }
    public string ExecutablePath { get; init; } = string.Empty;
    public string ProjectRoot { get; init; } = string.Empty;
    public string Mode { get; init; } = "GUI";
}

internal sealed class FileUnityProcessIdentityStore : IUnityProcessIdentityStore
{
    private const int ReadRetries = 3;
    private const int ReadRetryDelayMilliseconds = 20;

    public string FilePath { get; }

    public FileUnityProcessIdentityStore(string identityFilePath)
    {
        if (string.IsNullOrWhiteSpace(identityFilePath))
        {
            throw new ArgumentException("The process identity file path is required.", nameof(identityFilePath));
        }

        FilePath = identityFilePath;
    }

    public bool TryRead(out UnityProcessIdentityRecord identity)
    {
        identity = new UnityProcessIdentityRecord();
        if (!File.Exists(FilePath))
        {
            return false;
        }

        try
        {
            string json = FileIoRetryHelper.ReadFileWithRetry(FilePath, maxRetries: ReadRetries, delayMs: ReadRetryDelayMilliseconds);
            identity = JsonSerializer.Deserialize<UnityProcessIdentityRecord>(json) ??
                       new UnityProcessIdentityRecord();
            return identity.ProcessId > 0 && identity.StartTimeUtcTicks > 0;
        }
        catch
        {
            return false;
        }
    }

    public void Write(Process process, string executablePath, string projectRoot, string mode = "GUI")
    {
        if (!TryGetProcessStartTimeTicks(process, out long startTimeTicks))
        {
            throw new InvalidOperationException(
                $"Could not read the start time for Unity process {process.Id}; durable startup ownership cannot be recorded.");
        }

        string fullExecutablePath = Path.GetFullPath(executablePath);
        string resolvedExecutablePath = ResolveRealPath(fullExecutablePath);
        var identity = new UnityProcessIdentityRecord
        {
            ProcessId = process.Id,
            StartTimeUtcTicks = startTimeTicks,
            ExecutablePath = resolvedExecutablePath,
            ProjectRoot = projectRoot,
            Mode = mode
        };

        try
        {
            FileIoRetryHelper.WriteTextAtomically(FilePath, JsonSerializer.Serialize(identity));
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(
                $"Failed to write PID identity to '{FilePath}'.", ex);
        }
    }

    public bool Matches(Process process, UnityProcessIdentityRecord identity, string projectRoot)
    {
        if (process.HasExited || process.Id != identity.ProcessId ||
            !TryGetProcessStartTimeTicks(process, out long startTimeTicks))
        {
            return false;
        }

        if (Math.Abs(identity.StartTimeUtcTicks - startTimeTicks) > TimeSpan.FromSeconds(3).Ticks ||
            !PathsEqual(identity.ProjectRoot, projectRoot))
        {
            return false;
        }

        string? processPath = TryGetProcessPath(process);
        return !string.IsNullOrWhiteSpace(processPath) &&
               PathsEqual(identity.ExecutablePath, processPath);
    }

    public bool TryGetOwnedProcess(int processId, string projectRoot, out Process? process)
    {
        process = null;
        if (!TryRead(out UnityProcessIdentityRecord identity) || identity.ProcessId != processId)
        {
            return false;
        }

        Process? candidate = null;
        try
        {
            candidate = Process.GetProcessById(processId);
            if (!Matches(candidate, identity, projectRoot))
            {
                return false;
            }

            process = candidate;
            candidate = null;
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            candidate?.Dispose();
        }
    }

    internal static bool TryGetProcessStartTimeTicks(Process process, out long ticks)
    {
        try
        {
            ticks = process.StartTime.ToUniversalTime().Ticks;
            return true;
        }
        catch
        {
            ticks = 0;
            return false;
        }
    }

    internal static string? TryGetProcessPath(Process process)
    {
        int processId;
        try
        {
            processId = process.Id;
        }
        catch
        {
            return null;
        }

        for (int i = 0; i < 5; i++)
        {
            bool accessDenied = false;
            try
            {
                if (process.MainModule?.FileName is { Length: > 0 } fileName)
                {
                    return fileName;
                }
            }
            catch (Exception ex) when (IsAccessDenied(ex))
            {
                accessDenied = true;
            }
            catch
            {
            }

            if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
            {
                try
                {
                    string exeSymlink = $"/proc/{processId}/exe";
                    var target = File.ResolveLinkTarget(exeSymlink, returnFinalTarget: true);
                    if (target != null && !string.IsNullOrWhiteSpace(target.FullName))
                    {
                        return target.FullName;
                    }
                }
                catch (UnauthorizedAccessException)
                {
                    accessDenied = true;
                }
                catch
                {
                }

                if (UnityProcessCommandLineReader.TryReadLinux(processId, out string cmdline))
                {
                    string[] tokens = cmdline.Split('\0', StringSplitOptions.RemoveEmptyEntries);
                    if (tokens.Length > 0 && !string.IsNullOrWhiteSpace(tokens[0]))
                    {
                        return tokens[0];
                    }
                }
            }

            if (accessDenied || i >= 4)
            {
                break;
            }

            try
            {
                if (process.HasExited)
                {
                    break;
                }
            }
            catch
            {
                break;
            }

            Thread.Sleep(20);
        }

        return null;
    }

    internal static bool IsAccessDenied(Exception ex) =>
        ex is UnauthorizedAccessException ||
        (ex is Win32Exception w32 &&
         ((RuntimeInformation.IsOSPlatform(OSPlatform.Windows) && w32.NativeErrorCode == 5) ||
          (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows) && (w32.NativeErrorCode == 1 || w32.NativeErrorCode == 13))));

    internal static Func<string, string?>? CustomLinkResolver
    {
        get => UnityLeanMcp.RealPathResolver.CustomLinkResolver;
        set => UnityLeanMcp.RealPathResolver.CustomLinkResolver = value;
    }

    internal static bool PathsEqual(string? left, string? right)
    {
        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right))
        {
            return false;
        }

        try
        {
            string fullLeft = Path.GetFullPath(left);
            string fullRight = Path.GetFullPath(right);

            if (UnityLeanMcp.RealPathResolver.PathsEqual(fullLeft, fullRight))
            {
                return true;
            }

            string resolvedLeft = ResolveRealPath(fullLeft);
            string resolvedRight = ResolveRealPath(fullRight);
            return UnityLeanMcp.RealPathResolver.PathsEqual(resolvedLeft, resolvedRight);
        }
        catch
        {
            return false;
        }
    }

    internal static string ResolveRealPath(string path) => UnityLeanMcp.RealPathResolver.ResolveRealPath(path);
}
