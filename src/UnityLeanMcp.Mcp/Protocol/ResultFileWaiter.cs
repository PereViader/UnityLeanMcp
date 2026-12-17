using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace UnityLeanMcp.Mcp;

/// <summary>
/// Best-effort file-creation/rename wake-up hint for an operation's correlated
/// terminal result file. Callers must always re-check the file authoritatively;
/// if the watcher cannot be created (e.g., missing directory or OS watcher limits)
/// or encounters a buffer error, <see cref="WaitAsync"/> falls back to delaying
/// for the caller's poll interval.
/// </summary>
internal sealed class ResultFileWaiter : IDisposable
{
    private readonly string _fileName;
    private readonly SemaphoreSlim _signal = new(0, 1);
    private FileSystemWatcher? _watcher;
    private int _disposed;

    public ResultFileWaiter(string? resultFilePath)
    {
        if (string.IsNullOrWhiteSpace(resultFilePath))
        {
            _fileName = string.Empty;
            return;
        }

        string? directory = Path.GetDirectoryName(resultFilePath);
        _fileName = Path.GetFileName(resultFilePath);
        if (string.IsNullOrEmpty(directory) || string.IsNullOrEmpty(_fileName) || !Directory.Exists(directory))
        {
            return;
        }

        FileSystemWatcher? watcher = null;
        try
        {
            watcher = new FileSystemWatcher(directory)
            {
                // Watch all entries in Temp/ and filter by target filename in managed
                // code so atomic temp-file -> target-file renames are always observed
                // across Windows, macOS, and Linux.
                Filter = "*",
                IncludeSubdirectories = false,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.CreationTime
            };
            watcher.Created += OnFileChanged;
            watcher.Changed += OnFileChanged;
            watcher.Renamed += OnFileRenamed;
            watcher.Error += OnWatcherError;
            watcher.EnableRaisingEvents = true;
            _watcher = watcher;
        }
        catch
        {
            if (watcher != null)
            {
                try { watcher.Dispose(); } catch { }
            }
            _watcher = null;
        }
    }

    public void ConsumeSignal()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        try
        {
            _signal.Wait(0);
        }
        catch (ObjectDisposedException)
        {
        }
    }

    public async Task WaitAsync(int delayMs, CancellationToken cancellationToken)
    {
        if (delayMs <= 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return;
        }

        if (Volatile.Read(ref _watcher) == null || Volatile.Read(ref _disposed) != 0)
        {
            await Task.Delay(delayMs, cancellationToken);
            return;
        }

        try
        {
            await _signal.WaitAsync(delayMs, cancellationToken);
        }
        catch (ObjectDisposedException)
        {
            await Task.Delay(delayMs, cancellationToken);
        }
    }

    private void OnFileChanged(object sender, FileSystemEventArgs e)
    {
        if (MatchesTarget(e.Name))
        {
            ReleaseSignal();
        }
    }

    private void OnFileRenamed(object sender, RenamedEventArgs e)
    {
        if (MatchesTarget(e.Name))
        {
            ReleaseSignal();
        }
    }

    private void OnWatcherError(object sender, ErrorEventArgs e)
    {
        ReleaseSignal();
        DisposeWatcher();
    }

    private bool MatchesTarget(string? name)
    {
        if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(_fileName))
        {
            return false;
        }

        return string.Equals(Path.GetFileName(name), _fileName, StringComparison.OrdinalIgnoreCase);
    }

    private void ReleaseSignal()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        try
        {
            if (_signal.CurrentCount == 0)
            {
                _signal.Release();
            }
        }
        catch (SemaphoreFullException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private void DisposeWatcher()
    {
        var watcher = Interlocked.Exchange(ref _watcher, null);
        if (watcher == null)
        {
            return;
        }

        try
        {
            watcher.EnableRaisingEvents = false;
            watcher.Created -= OnFileChanged;
            watcher.Changed -= OnFileChanged;
            watcher.Renamed -= OnFileRenamed;
            watcher.Error -= OnWatcherError;
            watcher.Dispose();
        }
        catch
        {
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        DisposeWatcher();
        try { _signal.Dispose(); } catch { }
    }
}
