using System;
using System.IO;
using Xunit;

namespace UnityLeanMcp.Mcp.Tests;

[Trait("Category", "Unit")]
public class WorkerThreadSnapshotsTests
{
    [Fact]
    public void ReadsTestRunStateRunId()
    {
        string path = CreateTempFile("{\"runId\":\"run-42\",\"status\":\"Running\"}");
        try
        {
            Assert.True(WorkerThreadSnapshots.TryReadTestRunState(path, out var snapshot));
            Assert.Equal("run-42", snapshot.RunId);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void RejectsTestRunStateMissingRunId()
    {
        string path = CreateTempFile("{\"status\":\"Running\"}");
        try
        {
            Assert.False(WorkerThreadSnapshots.TryReadTestRunState(path, out _));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void RejectsMalformedJsonWithoutLoggingThroughUnity()
    {
        string path = CreateTempFile("{\"runId\":");
        try
        {
            Assert.False(WorkerThreadSnapshots.TryReadTestRunState(path, out _));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void ReadFileWithRetry_MissingFileReturnsNull()
    {
        string missingPath = Path.Combine(Path.GetTempPath(), "unity_worker_missing_" + Guid.NewGuid().ToString("N") + ".json");
        Assert.Null(WorkerThreadSnapshots.ReadFileWithRetry(missingPath));
    }

    private static string CreateTempFile(string content)
    {
        string path = Path.Combine(Path.GetTempPath(), "unity_worker_snapshot_" + Guid.NewGuid().ToString("N") + ".json");
        File.WriteAllText(path, content);
        return path;
    }
}
