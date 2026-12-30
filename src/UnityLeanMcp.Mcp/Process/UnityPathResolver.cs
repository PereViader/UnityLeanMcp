using System;
using System.IO;

namespace UnityLeanMcp.Mcp;

public class UnityPathResolver : IUnityPathResolver
{
    public string ProjectRoot { get; }
    public string TempDir => Path.Combine(ProjectRoot, IpcFileNames.TempDirectory);
    public string CompilationErrorsFile => Path.Combine(TempDir, IpcFileNames.CompilationErrors);
    public string PortFile => Path.Combine(TempDir, IpcFileNames.Port);
    public string LogFile => Path.Combine(TempDir, "unity_background_log.txt");
    public string ProcessIdentityFile => Path.Combine(TempDir, "unity_lean_mcp_process.json");
    public string StartupLockFile => Path.Combine(TempDir, "unity_lean_mcp_startup.lock");
    public string TestRunningFile => Path.Combine(TempDir, IpcFileNames.TestRunning);
    public string GetResultFilePath(UnityOperationKind kind, string? operationId = null) => kind switch
    {
        UnityOperationKind.Refresh or UnityOperationKind.Recompile => Path.Combine(TempDir, IpcFileNames.GetRefreshResultFileName(operationId)),
        UnityOperationKind.Test => Path.Combine(TempDir, IpcFileNames.GetTestResultFileName(operationId)),
        UnityOperationKind.Eval => Path.Combine(TempDir, IpcFileNames.GetEvalResultFileName(operationId)),
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null)
    };

    public UnityPathResolver(string projectRoot)
    {
        if (string.IsNullOrWhiteSpace(projectRoot))
        {
            throw new ArgumentException("Project root cannot be null or empty.", nameof(projectRoot));
        }

        ProjectRoot = UnityLeanMcp.RealPathResolver.ResolveRealPath(projectRoot);
    }
}
