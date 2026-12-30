using System;
using System.Threading;
using System.Threading.Tasks;
using ModelContextProtocol;

namespace UnityLeanMcp.Mcp;

public interface IUnityProcessManager
{
    IUnityPathResolver PathResolver { get; }
    IUnityExecutableLocator ExecutableLocator { get; }
    bool IsUnityRunning(out int? processId);
    bool IsUnityRunning() => IsUnityRunning(out _);
    string GetUnityMode(int? pid = null);
    int ReadPortFile();
    void InvalidatePortCache(int failedPort = 0);
    Task EnsureUnityRunningAsync(IProgress<ProgressNotificationValue>? progress = null, CancellationToken cancellationToken = default);
    Task<bool> StopUnityAsync(bool force = false, CancellationToken cancellationToken = default);
    void PurgeOperationState();
}
