using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace UnityLeanMcp.Mcp;

/// <summary>
/// Lazily creates and shares one OS <see cref="FileSystemWatcher"/> per watched
/// directory, multiplexing filename signals to active <see cref="ResultFileWaiter"/>
/// instances. Remains best-effort: missing directories, OS watcher limits, or
/// watcher errors fall back to timed polling without throwing.
/// </summary>
internal sealed class ResultFileWatcherPool : IDisposable
{
    private static readonly StringComparer s_DirectoryKeyComparer =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private readonly ConcurrentDictionary<string, SharedDirectoryWatcher> _watchers = new(s_DirectoryKeyComparer);
    private int _disposed;
    private int _createdWatcherCount;

    internal int ActiveWatcherCount => _watchers.Count;
    internal int CreatedWatcherCount => Volatile.Read(ref _createdWatcherCount);

    public ResultFileWaiter CreateWaiter(string? resultFilePath)
    {
        if (Volatile.Read(ref _disposed) != 0 || string.IsNullOrWhiteSpace(resultFilePath))
        {
            return ResultFileWaiter.CreateFallback();
        }

        string? directory = Path.GetDirectoryName(resultFilePath);
        string fileName = Path.GetFileName(resultFilePath);
        if (string.IsNullOrEmpty(directory) || string.IsNullOrEmpty(fileName))
        {
            return ResultFileWaiter.CreateFallback();
        }

        string normalizedDir;
        try
        {
            normalizedDir = NormalizeDirectoryKey(directory);
        }
        catch
        {
            return ResultFileWaiter.CreateFallback();
        }

        for (int attempt = 0; attempt < 2; attempt++)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return ResultFileWaiter.CreateFallback();
            }

            if (!_watchers.TryGetValue(normalizedDir, out var watcher) || !watcher.IsActive)
            {
                if (watcher != null)
                {
                    _watchers.TryRemove(new KeyValuePair<string, SharedDirectoryWatcher>(normalizedDir, watcher));
                }

                if (!Directory.Exists(normalizedDir))
                {
                    return ResultFileWaiter.CreateFallback();
                }

                var created = SharedDirectoryWatcher.TryCreate(normalizedDir, OnWatcherFaulted);
                if (created == null)
                {
                    return ResultFileWaiter.CreateFallback();
                }

                watcher = _watchers.GetOrAdd(normalizedDir, created);
                if (!ReferenceEquals(watcher, created))
                {
                    created.Dispose();
                }
                else
                {
                    Interlocked.Increment(ref _createdWatcherCount);
                }
            }

            var waiter = new ResultFileWaiter(watcher, fileName, ownsWatcher: false);
            if (watcher.TrySubscribe(fileName, waiter))
            {
                if (Volatile.Read(ref _disposed) != 0)
                {
                    waiter.Dispose();
                    InvalidateDirectoryKey(normalizedDir);
                    return ResultFileWaiter.CreateFallback();
                }

                return waiter;
            }

            waiter.Dispose();
            _watchers.TryRemove(new KeyValuePair<string, SharedDirectoryWatcher>(normalizedDir, watcher));
        }

        return ResultFileWaiter.CreateFallback();
    }

    public void InvalidateForFilePath(string? resultFilePath)
    {
        if (string.IsNullOrWhiteSpace(resultFilePath))
        {
            return;
        }

        string? directory = Path.GetDirectoryName(resultFilePath);
        if (string.IsNullOrEmpty(directory))
        {
            return;
        }

        try
        {
            InvalidateDirectoryKey(NormalizeDirectoryKey(directory));
        }
        catch
        {
        }
    }

    private void InvalidateDirectoryKey(string normalizedDir)
    {
        if (_watchers.TryRemove(normalizedDir, out var watcher))
        {
            watcher.Dispose();
        }
    }

    private void OnWatcherFaulted(string normalizedDir, SharedDirectoryWatcher watcher)
    {
        _watchers.TryRemove(new KeyValuePair<string, SharedDirectoryWatcher>(normalizedDir, watcher));
    }

    internal static string NormalizeDirectoryKey(string directory)
    {
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        foreach (string key in _watchers.Keys)
        {
            if (_watchers.TryRemove(key, out var watcher))
            {
                watcher.Dispose();
            }
        }
    }
}

internal sealed class SharedDirectoryWatcher : IDisposable
{
    private readonly string _directoryKey;
    private readonly Action<string, SharedDirectoryWatcher>? _onFaulted;
    private readonly object _sync = new();
    private readonly Dictionary<string, List<ResultFileWaiter>> _waiters = new(StringComparer.OrdinalIgnoreCase);
    private FileSystemWatcher? _watcher;
    private int _active = 1;

    private SharedDirectoryWatcher(string directoryKey, Action<string, SharedDirectoryWatcher>? onFaulted)
    {
        _directoryKey = directoryKey;
        _onFaulted = onFaulted;
    }

    public bool IsActive => Volatile.Read(ref _active) != 0;

    public static SharedDirectoryWatcher? TryCreate(string directoryKey, Action<string, SharedDirectoryWatcher>? onFaulted)
    {
        if (string.IsNullOrEmpty(directoryKey) || !Directory.Exists(directoryKey))
        {
            return null;
        }

        var shared = new SharedDirectoryWatcher(directoryKey, onFaulted);
        FileSystemWatcher? watcher = null;
        try
        {
            watcher = new FileSystemWatcher(directoryKey)
            {
                // Watch all entries in Temp/ and filter by target filename in managed
                // code so atomic temp-file -> target-file renames are always observed
                // across Windows, macOS, and Linux.
                Filter = "*",
                IncludeSubdirectories = false,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.CreationTime
            };
            watcher.Created += shared.OnFileChanged;
            watcher.Changed += shared.OnFileChanged;
            watcher.Renamed += shared.OnFileRenamed;
            watcher.Error += shared.OnWatcherError;
            shared._watcher = watcher;
            watcher.EnableRaisingEvents = true;
            return shared.IsActive ? shared : null;
        }
        catch
        {
            shared._watcher = null;
            Volatile.Write(ref shared._active, 0);
            if (watcher != null)
            {
                try
                {
                    watcher.Created -= shared.OnFileChanged;
                    watcher.Changed -= shared.OnFileChanged;
                    watcher.Renamed -= shared.OnFileRenamed;
                    watcher.Error -= shared.OnWatcherError;
                    watcher.Dispose();
                }
                catch
                {
                }
            }
            return null;
        }
    }

    public bool TrySubscribe(string fileName, ResultFileWaiter waiter)
    {
        lock (_sync)
        {
            if (Volatile.Read(ref _active) == 0)
            {
                return false;
            }

            if (!_waiters.TryGetValue(fileName, out var list))
            {
                list = new List<ResultFileWaiter>(1);
                _waiters[fileName] = list;
            }

            list.Add(waiter);
            return true;
        }
    }

    public void Unsubscribe(string fileName, ResultFileWaiter waiter)
    {
        lock (_sync)
        {
            if (_waiters.TryGetValue(fileName, out var list))
            {
                list.Remove(waiter);
                if (list.Count == 0)
                {
                    _waiters.Remove(fileName);
                }
            }
        }
    }

    private void OnFileChanged(object sender, FileSystemEventArgs e)
    {
        SignalMatchingWaiters(e.Name);
    }

    private void OnFileRenamed(object sender, RenamedEventArgs e)
    {
        SignalMatchingWaiters(e.Name);
    }

    private void OnWatcherError(object sender, ErrorEventArgs e)
    {
        FaultAndDispose();
    }

    private void SignalMatchingWaiters(string? name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return;
        }

        string fileName = Path.GetFileName(name);
        if (string.IsNullOrEmpty(fileName))
        {
            return;
        }

        lock (_sync)
        {
            if (_waiters.TryGetValue(fileName, out var list))
            {
                for (int i = 0; i < list.Count; i++)
                {
                    list[i].ReleaseSignal();
                }
            }
        }
    }

    private void FaultAndDispose()
    {
        if (Interlocked.Exchange(ref _active, 0) == 0)
        {
            return;
        }

        _onFaulted?.Invoke(_directoryKey, this);

        lock (_sync)
        {
            foreach (var list in _waiters.Values)
            {
                for (int i = 0; i < list.Count; i++)
                {
                    list[i].ReleaseSignal();
                }
            }
            _waiters.Clear();
        }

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
        FaultAndDispose();
    }
}

/// <summary>
/// Best-effort file-creation/rename wake-up hint for an operation's correlated
/// terminal result file. Callers must always re-check the file authoritatively;
/// if the watcher cannot be created (e.g., missing directory or OS watcher limits)
/// or encounters a buffer error, <see cref="WaitAsync"/> falls back to delaying
/// for the caller's poll interval.
/// </summary>
internal sealed class ResultFileWaiter : IDisposable
{
    private readonly SharedDirectoryWatcher? _sharedWatcher;
    private readonly string _fileName;
    private readonly bool _ownsWatcher;
    private readonly SemaphoreSlim? _signal;
    private int _disposed;

    public ResultFileWaiter(string? resultFilePath)
    {
        if (string.IsNullOrWhiteSpace(resultFilePath))
        {
            _fileName = string.Empty;
            return;
        }

        string? directory = Path.GetDirectoryName(resultFilePath);
        string fileName = Path.GetFileName(resultFilePath);
        if (string.IsNullOrEmpty(directory) || string.IsNullOrEmpty(fileName))
        {
            _fileName = string.Empty;
            return;
        }

        string normalizedDir;
        try
        {
            normalizedDir = ResultFileWatcherPool.NormalizeDirectoryKey(directory);
        }
        catch
        {
            _fileName = string.Empty;
            return;
        }

        var watcher = SharedDirectoryWatcher.TryCreate(normalizedDir, onFaulted: null);
        if (watcher == null)
        {
            _fileName = string.Empty;
            return;
        }

        _sharedWatcher = watcher;
        _fileName = fileName;
        _ownsWatcher = true;
        _signal = new SemaphoreSlim(0, 1);

        if (!watcher.TrySubscribe(fileName, this))
        {
            watcher.Dispose();
            _sharedWatcher = null;
            _signal.Dispose();
            _signal = null;
        }
    }

    internal ResultFileWaiter(SharedDirectoryWatcher? sharedWatcher, string fileName, bool ownsWatcher)
    {
        _sharedWatcher = sharedWatcher;
        _fileName = fileName;
        _ownsWatcher = ownsWatcher;
        _signal = sharedWatcher != null ? new SemaphoreSlim(0, 1) : null;
    }

    internal static ResultFileWaiter CreateFallback() =>
        new(sharedWatcher: null, fileName: string.Empty, ownsWatcher: false);

    public bool IsWatching =>
        Volatile.Read(ref _disposed) == 0 && _sharedWatcher != null && _sharedWatcher.IsActive;

    public void ConsumeSignal()
    {
        if (_signal == null || Volatile.Read(ref _disposed) != 0)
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

        if (_signal == null || !IsWatching)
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

    internal void ReleaseSignal()
    {
        if (_signal == null || Volatile.Read(ref _disposed) != 0)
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

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        if (_sharedWatcher != null)
        {
            _sharedWatcher.Unsubscribe(_fileName, this);
            if (_ownsWatcher)
            {
                _sharedWatcher.Dispose();
            }
        }

        try { _signal?.Dispose(); } catch { }
    }
}
