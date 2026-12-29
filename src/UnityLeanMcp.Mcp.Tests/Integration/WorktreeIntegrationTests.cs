using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using UnityLeanMcp.Mcp.Worktree;
using Xunit;

namespace UnityLeanMcp.Mcp.Tests;

[Collection("UnityIntegration")]
[Trait("Category", "UnityIntegration")]
public sealed class WorktreeIntegrationTests
{
    private readonly UnityIntegrationFixture _fixture;

    public WorktreeIntegrationTests(UnityIntegrationFixture fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task WorktreeHydrate_WarmsUnityLibraryAndPackageCache_AndRunsConcurrentlyWithSourceEditor()
    {
        UnityLocatorResult locatorResult = new UnityExecutableLocator(_fixture.UnityRoot).FindUnityExecutable();
        Assert.True(locatorResult.Success && locatorResult.ExecutablePath != null, locatorResult.Diagnostic ?? "Unity executable not found.");

        string mcpDll = Path.Combine(McpTestClient.GetPackageRoot(), "MCP~", "UnityLeanMcp.Mcp.dll");
        Assert.True(File.Exists(mcpDll), $"Expected published MCP host DLL at '{mcpDll}'.");

        string repoRoot = _fixture.RepoRoot;
        string relativeProjectPath = Path.GetRelativePath(repoRoot, _fixture.UnityRoot);
        string tempRoot = Path.Combine(Path.GetTempPath(), "UnityLeanMcp_WorktreeInt_" + Guid.NewGuid().ToString("N"));
        string worktreeDir = Path.Combine(tempRoot, "wt");
        string logPath = Path.Combine(tempRoot, "unity_hydrated.log");
        Directory.CreateDirectory(tempRoot);

        bool worktreeCreated = false;
        try
        {
            (int addExit, string addOut, string addErr) = await RunProcessAsync(
                "git",
                new[] { "worktree", "add", "--detach", worktreeDir, "HEAD" },
                repoRoot);
            Assert.True(addExit == 0, $"git worktree add failed:\nSTDOUT:\n{addOut}\nSTDERR:\n{addErr}");
            worktreeCreated = true;

            var hydrateArgs = new List<string> { mcpDll, "worktree", "hydrate", worktreeDir };
            if (!string.IsNullOrEmpty(relativeProjectPath) && relativeProjectPath != ".")
            {
                hydrateArgs.Add("--project");
                hydrateArgs.Add(relativeProjectPath);
            }

            (int hydrateExit, string hydrateOut, string hydrateErr) = await RunProcessAsync(
                "dotnet",
                hydrateArgs,
                repoRoot);
            Assert.True(hydrateExit == 0, $"worktree hydrate failed:\nSTDOUT:\n{hydrateOut}\nSTDERR:\n{hydrateErr}");

            string wtUnityRoot = Path.Combine(worktreeDir, relativeProjectPath);
            string wtLibraryDir = Path.Combine(wtUnityRoot, "Library");
            string wtPackageCacheDir = Path.Combine(wtLibraryDir, "PackageCache");

            Assert.True(File.Exists(Path.Combine(wtLibraryDir, "ArtifactDB")), "Expected hydrated Library/ArtifactDB.");
            Assert.False(File.Exists(Path.Combine(wtLibraryDir, "EditorInstance.json")), "Expected Library/EditorInstance.json to be excluded.");
            Assert.True(Directory.Exists(wtPackageCacheDir), "Expected hydrated Library/PackageCache/.");

            Dictionary<string, (long Length, long LastWriteTicks)> packageCacheBefore = SnapshotDirectory(wtPackageCacheDir);
            Assert.NotEmpty(packageCacheBefore);

            (int unityExit, string unityOut, string unityErr) = await RunProcessAsync(
                locatorResult.ExecutablePath!,
                new[] { "-batchmode", "-nographics", "-quit", "-projectPath", wtUnityRoot, "-logFile", logPath },
                wtUnityRoot);
            Assert.True(File.Exists(logPath), $"Expected Unity log file at '{logPath}'.");
            string logText = await File.ReadAllTextAsync(logPath);
            Assert.True(
                unityExit == 0,
                $"Unity failed to open hydrated worktree (exit {unityExit}).\nSTDOUT:\n{unityOut}\nSTDERR:\n{unityErr}\nLOG TAIL:\n{Tail(logText, 4000)}");

            Assert.DoesNotContain("Rebuilding Library because the asset database could not be found", logText, StringComparison.OrdinalIgnoreCase);
            Assert.True(
                logText.Contains("[Package Manager] Done resolving packages", StringComparison.Ordinal) ||
                logText.Contains("[Package Manager] Restoring resolved packages", StringComparison.Ordinal),
                $"Expected Package Manager resolution/restore entry in Unity log.\nLOG TAIL:\n{Tail(logText, 4000)}");

            foreach (KeyValuePair<string, (long Length, long LastWriteTicks)> entry in packageCacheBefore)
            {
                string fullPath = Path.Combine(wtPackageCacheDir, entry.Key);
                Assert.True(File.Exists(fullPath), $"Expected PackageCache file to remain intact: '{entry.Key}'.");
                var info = new FileInfo(fullPath);
                Assert.Equal(entry.Value.Length, info.Length);
                Assert.Equal(entry.Value.LastWriteTicks, info.LastWriteTimeUtc.Ticks);
            }

            // Confirm the already-running source Editor remained healthy and isolated.
            var evalResult = await _fixture.SharedClient.CallToolAsync("unity_eval", new { code = "return 1 + 1;" });
            Assert.False(evalResult.IsError, evalResult.Text);
            Assert.Contains("2", evalResult.Text);
        }
        finally
        {
            if (worktreeCreated)
            {
                try
                {
                    await RunProcessAsync("git", new[] { "worktree", "remove", "--force", worktreeDir }, repoRoot);
                    await RunProcessAsync("git", new[] { "worktree", "prune" }, repoRoot);
                }
                catch
                {
                    // Best-effort cleanup; DeleteDirectoryRobust below removes remaining temp files.
                }
            }

            UnityLibraryCloner.DeleteDirectoryRobust(tempRoot);
        }
    }

    private static Dictionary<string, (long Length, long LastWriteTicks)> SnapshotDirectory(string rootDir)
    {
        var snapshot = new Dictionary<string, (long Length, long LastWriteTicks)>(StringComparer.Ordinal);
        foreach (string filePath in Directory.EnumerateFiles(rootDir, "*", SearchOption.AllDirectories))
        {
            string relPath = Path.GetRelativePath(rootDir, filePath);
            var info = new FileInfo(filePath);
            snapshot[relPath] = (info.Length, info.LastWriteTimeUtc.Ticks);
        }

        return snapshot;
    }

    private static string Tail(string text, int maxChars)
    {
        return text.Length <= maxChars ? text : text.Substring(text.Length - maxChars);
    }

    private static async Task<(int ExitCode, string Stdout, string Stderr)> RunProcessAsync(
        string fileName,
        IReadOnlyList<string> args,
        string workingDirectory)
    {
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (string arg in args)
        {
            psi.ArgumentList.Add(arg);
        }

        using var process = Process.Start(psi)
            ?? throw new InvalidOperationException($"Failed to start '{fileName}'.");
        Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync();
        Task<string> stderrTask = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        return (process.ExitCode, await stdoutTask, await stderrTask);
    }
}
