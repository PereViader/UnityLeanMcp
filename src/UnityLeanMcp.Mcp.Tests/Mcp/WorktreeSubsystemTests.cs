using System;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using UnityLeanMcp.Mcp.Installer;
using UnityLeanMcp.Mcp.Worktree;
using Xunit;

namespace UnityLeanMcp.Mcp.Tests;

[Trait("Category", "Subsystem")]
public sealed class WorktreeSubsystemTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _mcpDll;

    public WorktreeSubsystemTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "UnityLeanMcp_WorktreeSub_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
        _mcpDll = Path.Combine(AppContext.BaseDirectory, "UnityLeanMcp.Mcp.dll");
        Assert.True(File.Exists(_mcpDll), $"Expected MCP host DLL at {_mcpDll}");
    }

    public void Dispose()
    {
        UnityLibraryCloner.DeleteDirectoryRobust(_tempRoot);
    }

    [Fact]
    public void HelpOutputs_TopLevelAndWorktreeSubcommands_Succeed()
    {
        var top = RunDotNetCli(_mcpDll, "--help", _tempRoot);
        Assert.Equal(0, top.ExitCode);
        Assert.Contains("worktree", top.Stdout);

        var worktree = RunDotNetCli(_mcpDll, "worktree --help", _tempRoot);
        Assert.Equal(0, worktree.ExitCode);
        Assert.Contains("add", worktree.Stdout);
        Assert.Contains("hydrate", worktree.Stdout);

        var add = RunDotNetCli(_mcpDll, "worktree add --help", _tempRoot);
        Assert.Equal(0, add.ExitCode);
        Assert.Contains("--source", add.Stdout);
        Assert.Contains("--project", add.Stdout);
        Assert.Contains("--skip-lfs", add.Stdout);

        var hydrate = RunDotNetCli(_mcpDll, "worktree hydrate --help", _tempRoot);
        Assert.Equal(0, hydrate.ExitCode);
        Assert.Contains("--target", hydrate.Stdout);
        Assert.Contains("--force", hydrate.Stdout);
        Assert.Contains("--skip-lfs", hydrate.Stdout);
    }

    [Fact]
    public void WorktreeAdd_ComposedWithInstall_RootUnityProject_HydratesAndIsolatesConfigs()
    {
        string mainRepo = CreateGitRepoWithUnityProject("root_repo", relativeProjectPath: null, includeLfsAttribute: false);
        WriteFile(Path.Combine(mainRepo, "Library", "ArtifactDB"), "warm-artifacts");
        WriteFile(Path.Combine(mainRepo, "Library", "PackageCache", "com.example@1.0.0", "package.json"), "{}");
        WriteFile(Path.Combine(mainRepo, "Library", "EditorInstance.json"), "{\"process_id\":999}");
        WriteFile(Path.Combine(mainRepo, "Library", "ArtifactDB-lock"), "locked");
        WriteFile(Path.Combine(mainRepo, "Library", "UnityLeanMcp", "session.json"), "session");
        WriteFile(Path.Combine(mainRepo, "Temp", "unity_lean_mcp_port.txt"), "55555");
        WriteFile(Path.Combine(mainRepo, "Logs", "Editor.log"), "source-log");

        string newWorktree = Path.Combine(_tempRoot, "root_repo_feat");
        var addResult = RunDotNetCli(
            _mcpDll,
            $"worktree add \"{newWorktree}\" -b feat/root-compose",
            mainRepo);
        Assert.True(addResult.ExitCode == 0, $"STDOUT:\n{addResult.Stdout}\nSTDERR:\n{addResult.Stderr}");
        Assert.Contains("Created and hydrated Unity git worktree:", addResult.Stdout);
        Assert.Contains("not detected (skipped)", addResult.Stdout);

        // Verify branch
        var branch = RunGit(newWorktree, "rev-parse", "--abbrev-ref", "HEAD");
        Assert.Equal("feat/root-compose", branch.Stdout.Trim());

        // Verify hydrated Library and excluded volatile state
        Assert.Equal("warm-artifacts", File.ReadAllText(Path.Combine(newWorktree, "Library", "ArtifactDB")));
        Assert.True(File.Exists(Path.Combine(newWorktree, "Library", "PackageCache", "com.example@1.0.0", "package.json")));
        Assert.False(File.Exists(Path.Combine(newWorktree, "Library", "EditorInstance.json")));
        Assert.False(File.Exists(Path.Combine(newWorktree, "Library", "ArtifactDB-lock")));
        Assert.False(Directory.Exists(Path.Combine(newWorktree, "Library", "UnityLeanMcp")));
        Assert.False(Directory.Exists(Path.Combine(newWorktree, "Temp")));
        Assert.False(Directory.Exists(Path.Combine(newWorktree, "Logs")));

        // Verify CoW / copy isolation: mutating target must not alter source
        File.WriteAllText(Path.Combine(newWorktree, "Library", "ArtifactDB"), "target-mutated");
        Assert.Equal("warm-artifacts", File.ReadAllText(Path.Combine(mainRepo, "Library", "ArtifactDB")));

        // Compose with install in both checkouts and assert unique Antigravity server keys
        Assert.Equal(0, RunDotNetCli(_mcpDll, $"install --workspace \"{mainRepo}\"", mainRepo).ExitCode);
        Assert.Equal(0, RunDotNetCli(_mcpDll, $"install --workspace \"{newWorktree}\"", newWorktree).ExitCode);

        string mainKey = McpConfigurationPaths.GetAntigravityServerKey(mainRepo);
        string featKey = McpConfigurationPaths.GetAntigravityServerKey(newWorktree);
        Assert.NotEqual(mainKey, featKey);

        using var featDoc = JsonDocument.Parse(File.ReadAllText(Path.Combine(newWorktree, ".agents", "plugins", "unity-lean-mcp", "mcp_config.json")));
        Assert.True(featDoc.RootElement.GetProperty("mcpServers").TryGetProperty(featKey, out _));
    }

    [Fact]
    public void WorktreeAdd_SubdirectoryProjectWithOpenUpmPackageCache_ComposedWithInstall()
    {
        string mainRepo = CreateGitRepoWithUnityProject("sub_repo", relativeProjectPath: Path.Combine("src", "MyGame"), includeLfsAttribute: false);
        string srcProject = Path.Combine(mainRepo, "src", "MyGame");
        WriteFile(Path.Combine(srcProject, "Library", "ArtifactDB"), "sub-artifacts");
        WriteFile(Path.Combine(srcProject, "Library", "PackageCache", "com.pereviader.unityleanmcp@1.0.0", "MCP~", "UnityLeanMcp.Mcp.dll"), "placeholder");

        string newWorktree = Path.Combine(_tempRoot, "sub_repo_feat");
        var addResult = RunDotNetCli(
            _mcpDll,
            $"worktree add \"{newWorktree}\" -b feat/sub --project src/MyGame",
            mainRepo);
        Assert.True(addResult.ExitCode == 0, $"STDOUT:\n{addResult.Stdout}\nSTDERR:\n{addResult.Stderr}");
        Assert.Contains("install --workspace", addResult.Stdout);
        Assert.Contains("--project", addResult.Stdout);
        Assert.Contains("PackageCache", addResult.Stdout);

        string newProject = Path.Combine(newWorktree, "src", "MyGame");
        Assert.Equal("sub-artifacts", File.ReadAllText(Path.Combine(newProject, "Library", "ArtifactDB")));
        Assert.True(File.Exists(Path.Combine(newProject, "Library", "PackageCache", "com.pereviader.unityleanmcp@1.0.0", "MCP~", "UnityLeanMcp.Mcp.dll")));

        var installResult = RunDotNetCli(
            _mcpDll,
            $"install --workspace \"{newWorktree}\" --project \"{newProject}\"",
            newWorktree);
        Assert.True(installResult.ExitCode == 0, installResult.Stderr);

        string expectedKey = McpConfigurationPaths.GetAntigravityServerKey(newProject);
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(newWorktree, ".agents", "plugins", "unity-lean-mcp", "mcp_config.json")));
        Assert.True(doc.RootElement.GetProperty("mcpServers").TryGetProperty(expectedKey, out _));
    }

    [Fact]
    public void WorktreeHydrate_FromInsideNewWorktree_AutoDiscoversSourceAndSupportsForce()
    {
        string mainRepo = CreateGitRepoWithUnityProject("hydrate_auto_repo", relativeProjectPath: null, includeLfsAttribute: false);
        WriteFile(Path.Combine(mainRepo, "Library", "ArtifactDB"), "seed-v1");
        WriteFile(Path.Combine(mainRepo, "Library", "EditorInstance.json"), "{\"process_id\":1}");

        string newWorktree = Path.Combine(_tempRoot, "hydrate_auto_wt");
        Assert.Equal(0, RunGit(mainRepo, "worktree", "add", "-b", "feat/hydrate", newWorktree).ExitCode);

        var hydrateResult = RunDotNetCli(_mcpDll, "worktree hydrate", newWorktree);
        Assert.True(hydrateResult.ExitCode == 0, $"STDOUT:\n{hydrateResult.Stdout}\nSTDERR:\n{hydrateResult.Stderr}");
        Assert.Equal("seed-v1", File.ReadAllText(Path.Combine(newWorktree, "Library", "ArtifactDB")));
        Assert.False(File.Exists(Path.Combine(newWorktree, "Library", "EditorInstance.json")));

        // Without --force, refuses to overwrite existing Library/
        var secondNoForce = RunDotNetCli(_mcpDll, "worktree hydrate", newWorktree);
        Assert.NotEqual(0, secondNoForce.ExitCode);
        Assert.Contains("--force", secondNoForce.Stderr);

        // With --force, replaces atomically
        File.WriteAllText(Path.Combine(mainRepo, "Library", "ArtifactDB"), "seed-v2");
        var secondForce = RunDotNetCli(_mcpDll, "worktree hydrate --force", newWorktree);
        Assert.True(secondForce.ExitCode == 0, secondForce.Stderr);
        Assert.Equal("seed-v2", File.ReadAllText(Path.Combine(newWorktree, "Library", "ArtifactDB")));
    }

    [Fact]
    public void WorktreeHydrate_WithTargetFlagFromSourceCheckout_HydratesTarget()
    {
        string mainRepo = CreateGitRepoWithUnityProject("hydrate_target_repo", relativeProjectPath: null, includeLfsAttribute: false);
        WriteFile(Path.Combine(mainRepo, "Library", "ArtifactDB"), "from-main");

        string newWorktree = Path.Combine(_tempRoot, "hydrate_target_wt");
        Assert.Equal(0, RunGit(mainRepo, "worktree", "add", "-b", "feat/target", newWorktree).ExitCode);

        var hydrateResult = RunDotNetCli(_mcpDll, $"worktree hydrate --target \"{newWorktree}\"", mainRepo);
        Assert.True(hydrateResult.ExitCode == 0, $"STDOUT:\n{hydrateResult.Stdout}\nSTDERR:\n{hydrateResult.Stderr}");
        Assert.Equal("from-main", File.ReadAllText(Path.Combine(newWorktree, "Library", "ArtifactDB")));
    }

    [Fact]
    public void WorktreeAdd_WhenSourceLacksLibrary_FailsBeforeCreatingWorktree()
    {
        string mainRepo = CreateGitRepoWithUnityProject("no_lib_repo", relativeProjectPath: null, includeLfsAttribute: false);
        string newWorktree = Path.Combine(_tempRoot, "should_not_exist");

        var result = RunDotNetCli(_mcpDll, $"worktree add \"{newWorktree}\" -b feat/fail", mainRepo);
        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("Library", result.Stderr);
        Assert.False(Directory.Exists(newWorktree));
    }

    [Fact]
    public void WorktreeCommands_LfsRepo_SkipLfsSucceedsAndMissingGitLfsReportsActionableError()
    {
        string mainRepo = CreateGitRepoWithUnityProject("lfs_repo", relativeProjectPath: null, includeLfsAttribute: true);
        WriteFile(Path.Combine(mainRepo, "Library", "ArtifactDB"), "lfs-warm");

        string addWorktree = Path.Combine(_tempRoot, "lfs_wt_add");
        var addSkip = RunDotNetCli(_mcpDll, $"worktree add \"{addWorktree}\" -b feat/lfs-add --skip-lfs", mainRepo);
        Assert.True(addSkip.ExitCode == 0, $"STDOUT:\n{addSkip.Stdout}\nSTDERR:\n{addSkip.Stderr}");
        Assert.Contains("skipped (--skip-lfs)", addSkip.Stdout);

        string hydrateWorktree = Path.Combine(_tempRoot, "lfs_wt_hydrate");
        Assert.Equal(0, RunGit(mainRepo, "worktree", "add", "-b", "feat/lfs-hyd", hydrateWorktree).ExitCode);
        var hydrateSkip = RunDotNetCli(_mcpDll, $"worktree hydrate --target \"{hydrateWorktree}\" --skip-lfs", mainRepo);
        Assert.True(hydrateSkip.ExitCode == 0, $"STDOUT:\n{hydrateSkip.Stdout}\nSTDERR:\n{hydrateSkip.Stderr}");
        Assert.Contains("skipped (--skip-lfs)", hydrateSkip.Stdout);

        // If git-lfs is absent on this machine, verify the real CLI surfaces the actionable error.
        if (RunGit(mainRepo, "lfs", "version").ExitCode != 0)
        {
            var hydrateNoSkip = RunDotNetCli(_mcpDll, $"worktree hydrate --target \"{hydrateWorktree}\" --force", mainRepo);
            Assert.NotEqual(0, hydrateNoSkip.ExitCode);
            Assert.Contains("git-lfs", hydrateNoSkip.Stderr);
            Assert.Contains("--skip-lfs", hydrateNoSkip.Stderr);
        }
    }

    private string CreateGitRepoWithUnityProject(string name, string? relativeProjectPath, bool includeLfsAttribute)
    {
        string repoDir = Path.Combine(_tempRoot, name);
        string projectDir = string.IsNullOrEmpty(relativeProjectPath)
            ? repoDir
            : Path.Combine(repoDir, relativeProjectPath);

        Directory.CreateDirectory(Path.Combine(projectDir, "Assets"));
        Directory.CreateDirectory(Path.Combine(projectDir, "ProjectSettings"));
        WriteFile(Path.Combine(projectDir, "Assets", "placeholder.txt"), "asset");
        WriteFile(Path.Combine(projectDir, "ProjectSettings", "ProjectVersion.txt"), "m_EditorVersion: 2022.3.0f1\n");
        WriteFile(Path.Combine(repoDir, ".gitignore"), "[Ll]ibrary/\n[Tt]emp/\n[Ll]ogs/\n.agents/plugins/unity-lean-mcp/\n");

        if (includeLfsAttribute)
        {
            WriteFile(Path.Combine(repoDir, ".gitattributes"), "*.bin filter=lfs diff=lfs merge=lfs -text\n");
        }

        Assert.Equal(0, RunGit(repoDir, "init", "-b", "main").ExitCode);
        Assert.Equal(0, RunGit(repoDir, "add", ".").ExitCode);
        var commit = RunGit(
            repoDir,
            "-c", "user.name=Test",
            "-c", "user.email=test@example.com",
            "-c", "commit.gpgsign=false",
            "commit", "-m", "Initial commit");
        Assert.True(commit.ExitCode == 0, $"git commit failed:\n{commit.Stdout}\n{commit.Stderr}");

        return repoDir;
    }

    private static (int ExitCode, string Stdout, string Stderr) RunGit(string workingDirectory, params string[] args)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "git",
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

        using var process = Process.Start(psi)!;
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        process.WaitForExit();
        return (process.ExitCode, stdoutTask.GetAwaiter().GetResult(), stderrTask.GetAwaiter().GetResult());
    }

    private static (int ExitCode, string Stdout, string Stderr) RunDotNetCli(string mcpDll, string arguments, string workingDirectory)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "dotnet",
            Arguments = $"\"{mcpDll}\" {arguments}",
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        using var process = Process.Start(psi)!;
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        process.WaitForExit();
        return (process.ExitCode, stdoutTask.GetAwaiter().GetResult(), stderrTask.GetAwaiter().GetResult());
    }

    private static void WriteFile(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }
}
