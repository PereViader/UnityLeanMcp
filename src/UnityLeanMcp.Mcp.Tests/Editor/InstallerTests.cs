using static UnityLeanMcp.Mcp.Installer.McpConfigurationWriter;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using UnityLeanMcp.Mcp.Installer;
using Xunit;

namespace UnityLeanMcp.Mcp.Tests;

[Trait("Category", "Unit")]
public class InstallerTests
{
    [Fact]
    public void UpdateOrWriteMcpConfig_PreservesIsoLookingStringsExactly()
    {
        string directory = Path.Combine(Path.GetTempPath(), "mcp_dates_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, "mcp.json");
        string[] values = { "2026-10-01T12:34:56.000Z", "2026-10-01T12:34:56+02:00" };
        try
        {
            File.WriteAllText(path, JsonSerializer.Serialize(new { inputs = values }));

            UpdateOrWriteMcpConfig(path, directory, directory);

            using var document = JsonDocument.Parse(File.ReadAllText(path));
            Assert.Equal(values, document.RootElement.GetProperty("inputs").EnumerateArray()
                .Select(value => value.GetString()).ToArray());
            Assert.True(document.RootElement.GetProperty("mcpServers").TryGetProperty("unity-lean-mcp", out _));
        }
        finally { Directory.Delete(directory, true); }
    }

    [Theory]
    [InlineData("{\"inputs\": [\"keep\"],")]
    [InlineData("{\"inputs\": [\"keep\"]} {\"unexpected\": true}")]
    public void UpdateOrWriteMcpConfig_InvalidJsonLeavesOriginalBytesUnchanged(string original)
    {
        string directory = Path.Combine(Path.GetTempPath(), "mcp_invalid_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, "mcp.json");
        try
        {
            File.WriteAllText(path, original);
            byte[] originalBytes = File.ReadAllBytes(path);

            Assert.NotNull(Record.Exception(() => UpdateOrWriteMcpConfig(path, directory, directory)));

            Assert.Equal(originalBytes, File.ReadAllBytes(path));
            Assert.Equal(new[] { path }, Directory.GetFiles(directory));
        }
        finally { Directory.Delete(directory, true); }
    }

    [Fact]
    public void UnityLeanMcpInstaller_FindRepositoryRoot_WhenInsideNestedFolder_FindsGitDirectory()
    {
        string tempBase = Path.Combine(Path.GetTempPath(), "test_git_root_" + Guid.NewGuid().ToString("N"));
        try
        {
            string gitDir = Path.Combine(tempBase, ".git");
            Directory.CreateDirectory(gitDir);

            string projectRoot = Path.Combine(tempBase, "unity_project");
            Directory.CreateDirectory(Path.Combine(projectRoot, "Assets"));

            string detectedRoot = UnityLeanMcpInstaller.FindRepositoryRoot(projectRoot);
            Assert.Equal(Path.GetFullPath(tempBase), Path.GetFullPath(detectedRoot));
        }
        finally
        {
            if (Directory.Exists(tempBase)) Directory.Delete(tempBase, true);
        }
    }

    [Fact]
    public void UnityLeanMcpInstaller_FindRepositoryRoot_WhenGitIsAFile_Worktree_FindsDirectory()
    {
        string tempBase = Path.Combine(Path.GetTempPath(), "test_git_worktree_" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(tempBase);
            string gitFile = Path.Combine(tempBase, ".git");
            File.WriteAllText(gitFile, "gitdir: /path/to/main/repo/.git/worktrees/branch");

            string projectRoot = Path.Combine(tempBase, "unity_project");
            Directory.CreateDirectory(Path.Combine(projectRoot, "Assets"));

            string detectedRoot = UnityLeanMcpInstaller.FindRepositoryRoot(projectRoot);
            Assert.Equal(Path.GetFullPath(tempBase), Path.GetFullPath(detectedRoot));
        }
        finally
        {
            if (Directory.Exists(tempBase)) Directory.Delete(tempBase, true);
        }
    }

    [Fact]
    public void UnityLeanMcpInstaller_FindRepositoryRoot_WhenNoGitDirectory_FallsBackToProjectRoot()
    {
        string tempBase = Path.Combine(Path.GetTempPath(), "test_no_git_" + Guid.NewGuid().ToString("N"));
        try
        {
            string projectRoot = Path.Combine(tempBase, "unity_project");
            Directory.CreateDirectory(Path.Combine(projectRoot, "Assets"));

            string detectedRoot = UnityLeanMcpInstaller.FindRepositoryRoot(projectRoot);
            Assert.Equal(Path.GetFullPath(projectRoot), Path.GetFullPath(detectedRoot));
        }
        finally
        {
            if (Directory.Exists(tempBase)) Directory.Delete(tempBase, true);
        }
    }

    [Fact]
    public void UpdateOrWriteMcpConfig_WhenFileDoesNotExist_CreatesNewFileWithMcpServers()
    {
        string tempBase = Path.Combine(Path.GetTempPath(), "test_mcp_config_" + Guid.NewGuid().ToString("N"));
        try
        {
            string configFile = Path.Combine(tempBase, ".cursor", "mcp.json");
            string mcpDir = "C:/MyPackage/MCP~/";
            string projectRoot = "C:/MyProject";

            UpdateOrWriteMcpConfig(configFile, mcpDir, projectRoot + "/");

            Assert.True(File.Exists(configFile));
            string content = File.ReadAllText(configFile);
            using var doc = JsonDocument.Parse(content);
            var servers = doc.RootElement.GetProperty("mcpServers");
            var server = servers.GetProperty("unity-lean-mcp");

            Assert.Equal("dotnet", server.GetProperty("command").GetString());
            var args = server.GetProperty("args").EnumerateArray().Select(a => a.GetString()).ToList();
            Assert.Equal(new[] { "UnityLeanMcp.Mcp.dll", "--project", projectRoot }, args);
            Assert.Equal(mcpDir, server.GetProperty("cwd").GetString());
        }
        finally
        {
            if (Directory.Exists(tempBase)) Directory.Delete(tempBase, true);
        }
    }

    [Fact]
    public void UpdateOrWriteMcpConfig_WhenVsCodeConfigDoesNotExist_CreatesNewFileWithServers()
    {
        string tempBase = Path.Combine(Path.GetTempPath(), "test_mcp_config_" + Guid.NewGuid().ToString("N"));
        try
        {
            string configFile = Path.Combine(tempBase, ".vscode", "mcp.json");
            string mcpDir = "C:/MyPackage/MCP~/";
            string projectRoot = "C:/MyProject";

            UpdateOrWriteMcpConfig(configFile, mcpDir, projectRoot);

            Assert.True(File.Exists(configFile));
            string content = File.ReadAllText(configFile);
            using var doc = JsonDocument.Parse(content);
            var servers = doc.RootElement.GetProperty("servers");
            var server = servers.GetProperty("unity-lean-mcp");

            Assert.Equal("dotnet", server.GetProperty("command").GetString());
            var args = server.GetProperty("args").EnumerateArray().Select(a => a.GetString()).ToList();
            Assert.Equal(new[] { "UnityLeanMcp.Mcp.dll", "--project", projectRoot }, args);
            Assert.Equal(mcpDir, server.GetProperty("cwd").GetString());
        }
        finally
        {
            if (Directory.Exists(tempBase)) Directory.Delete(tempBase, true);
        }
    }

    [Fact]
    public void UpdateOrWriteMcpConfig_WhenFileIsEmpty_OverwritesWithNewContent()
    {
        string tempBase = Path.Combine(Path.GetTempPath(), "test_mcp_empty_" + Guid.NewGuid().ToString("N"));
        try
        {
            string configFile = Path.Combine(tempBase, ".cursor", "mcp.json");
            Directory.CreateDirectory(Path.GetDirectoryName(configFile)!);
            File.WriteAllText(configFile, "   \n\t  ");

            string mcpDir = "C:/MyPackage/MCP~/";
            UpdateOrWriteMcpConfig(configFile, mcpDir, "C:/MyProject");

            string content = File.ReadAllText(configFile);
            using var doc = JsonDocument.Parse(content);
            var servers = doc.RootElement.GetProperty("mcpServers");
            Assert.True(servers.TryGetProperty("unity-lean-mcp", out _));
        }
        finally
        {
            if (Directory.Exists(tempBase)) Directory.Delete(tempBase, true);
        }
    }

    [Fact]
    public void UpdateOrWriteMcpConfig_WhenFileDoesNotContainMcpServers_OverwritesWithNewContent()
    {
        string tempBase = Path.Combine(Path.GetTempPath(), "test_mcp_other_" + Guid.NewGuid().ToString("N"));
        try
        {
            string configFile = Path.Combine(tempBase, ".cursor", "mcp.json");
            Directory.CreateDirectory(Path.GetDirectoryName(configFile)!);
            File.WriteAllText(configFile, "{\n  \"otherConfig\": true\n}");

            string mcpDir = "C:/MyPackage/MCP~/";
            UpdateOrWriteMcpConfig(configFile, mcpDir, "C:/MyProject");

            string content = File.ReadAllText(configFile);
            using var doc = JsonDocument.Parse(content);
            var servers = doc.RootElement.GetProperty("mcpServers");
            Assert.True(servers.TryGetProperty("unity-lean-mcp", out _));
        }
        finally
        {
            if (Directory.Exists(tempBase)) Directory.Delete(tempBase, true);
        }
    }

    [Fact]
    public void UpdateOrWriteMcpConfig_WhenFileContainsMcpServersWithoutUnity_InsertsUnityLeanMcpPreservingExisting()
    {
        string tempBase = Path.Combine(Path.GetTempPath(), "test_mcp_insert_" + Guid.NewGuid().ToString("N"));
        try
        {
            string configFile = Path.Combine(tempBase, ".cursor", "mcp.json");
            Directory.CreateDirectory(Path.GetDirectoryName(configFile)!);
            string existingContent =
                "{\n" +
                "  \"mcpServers\": {\n" +
                "    \"github\": {\n" +
                "      \"command\": \"gh\"\n" +
                "    }\n" +
                "  }\n" +
                "}";
            File.WriteAllText(configFile, existingContent);

            string mcpDir = "C:/MyPackage/MCP~/";
            UpdateOrWriteMcpConfig(configFile, mcpDir, "C:/MyProject");

            string content = File.ReadAllText(configFile);
            using var doc = JsonDocument.Parse(content);
            var servers = doc.RootElement.GetProperty("mcpServers");

            Assert.True(servers.TryGetProperty("github", out _));
            Assert.True(servers.TryGetProperty("unity-lean-mcp", out var server));
            Assert.Equal("dotnet", server.GetProperty("command").GetString());
            Assert.Equal(mcpDir, server.GetProperty("cwd").GetString());
        }
        finally
        {
            if (Directory.Exists(tempBase)) Directory.Delete(tempBase, true);
        }
    }

    [Fact]
    public void UpdateOrWriteMcpConfig_WhenFileContainsServersWithoutUnity_InsertsUnityLeanMcpPreservingExisting()
    {
        string tempBase = Path.Combine(Path.GetTempPath(), "test_mcp_insert_vscode_" + Guid.NewGuid().ToString("N"));
        try
        {
            string configFile = Path.Combine(tempBase, ".vscode", "mcp.json");
            Directory.CreateDirectory(Path.GetDirectoryName(configFile)!);
            string existingContent =
                "{\n" +
                "  \"servers\": {\n" +
                "    \"custom-server\": {\n" +
                "      \"command\": \"custom\"\n" +
                "    }\n" +
                "  }\n" +
                "}";
            File.WriteAllText(configFile, existingContent);

            string mcpDir = "C:/MyPackage/MCP~/";
            UpdateOrWriteMcpConfig(configFile, mcpDir, "C:/MyProject");

            string content = File.ReadAllText(configFile);
            using var doc = JsonDocument.Parse(content);
            var servers = doc.RootElement.GetProperty("servers");

            Assert.True(servers.TryGetProperty("custom-server", out _));
            Assert.True(servers.TryGetProperty("unity-lean-mcp", out var server));
            Assert.Equal("dotnet", server.GetProperty("command").GetString());
            Assert.Equal(mcpDir, server.GetProperty("cwd").GetString());
        }
        finally
        {
            if (Directory.Exists(tempBase)) Directory.Delete(tempBase, true);
        }
    }

    [Fact]
    public void UpdateOrWriteMcpConfig_WhenFileContainsExistingUnityLeanMcp_ReplacesBlockPreservingOtherServers()
    {
        string tempBase = Path.Combine(Path.GetTempPath(), "test_mcp_replace_" + Guid.NewGuid().ToString("N"));
        try
        {
            string configFile = Path.Combine(tempBase, ".cursor", "mcp.json");
            Directory.CreateDirectory(Path.GetDirectoryName(configFile)!);

            string existingContent =
                "{\n" +
                "  \"mcpServers\": {\n" +
                "    \"unity-lean-mcp\": {\n" +
                "      \"command\": \"dotnet\",\n" +
                "      \"args\": [\"old_path/UnityLeanMcp.Mcp.dll\"],\n" +
                "      \"cwd\": \"C:/OldPackagePath/MCP~/\"\n" +
                "    },\n" +
                "    \"github\": {\n" +
                "      \"command\": \"gh\"\n" +
                "    }\n" +
                "  }\n" +
                "}";
            File.WriteAllText(configFile, existingContent);

            string mcpDir = "C:/NewPackagePath/MCP~/";
            string projectRoot = "C:/NewProjectPath";
            UpdateOrWriteMcpConfig(configFile, mcpDir, projectRoot);

            string content = File.ReadAllText(configFile);
            using var doc = JsonDocument.Parse(content);
            var servers = doc.RootElement.GetProperty("mcpServers");

            Assert.True(servers.TryGetProperty("github", out _));
            Assert.True(servers.TryGetProperty("unity-lean-mcp", out var server));
            Assert.Equal(mcpDir, server.GetProperty("cwd").GetString());
            string[] args = server.GetProperty("args").EnumerateArray().Select(value => value.GetString()!).ToArray();
            Assert.Equal(new[] { "UnityLeanMcp.Mcp.dll", "--project", projectRoot }, args);
        }
        finally
        {
            if (Directory.Exists(tempBase)) Directory.Delete(tempBase, true);
        }
    }


    [Fact]
    public void AppendCodexMcpConfig_WhenFileDoesNotExist_CreatesFile()
    {
        string tempBase = Path.Combine(Path.GetTempPath(), "test_codex_" + Guid.NewGuid().ToString("N"));
        try
        {
            string configFile = Path.Combine(tempBase, ".codex", "config.toml");
            string mcpDir = "C:/Packages/UnityLeanMcp/MCP~/";
            string projectRoot = "C:/Projects/MyGame";

            AppendCodexMcpConfig(configFile, mcpDir, projectRoot + "/");

            Assert.True(File.Exists(configFile));
            string content = File.ReadAllText(configFile);
            Assert.Contains("[mcp_servers.unity-lean-mcp]", content);
            Assert.Contains("command = \"dotnet\"", content);
            Assert.Contains($"args = [\"UnityLeanMcp.Mcp.dll\", \"--project\", \"{projectRoot}\"]", content);
            Assert.Contains($"cwd = \"{mcpDir}\"", content);
        }
        finally
        {
            if (Directory.Exists(tempBase)) Directory.Delete(tempBase, true);
        }
    }

    [Fact]
    public void AppendCodexMcpConfig_WhenFileExists_AppendsAtEnd()
    {
        string tempBase = Path.Combine(Path.GetTempPath(), "test_codex_" + Guid.NewGuid().ToString("N"));
        try
        {
            string configFile = Path.Combine(tempBase, ".codex", "config.toml");
            Directory.CreateDirectory(Path.GetDirectoryName(configFile)!);
            File.WriteAllText(configFile, "[model]\nname = \"o3-mini\"\n");

            string mcpDir = "C:/Packages/UnityLeanMcp/MCP~/";
            string projectRoot = "C:/Projects/MyGame";
            AppendCodexMcpConfig(configFile, mcpDir, projectRoot);

            string content = File.ReadAllText(configFile);
            Assert.StartsWith("[model]\nname = \"o3-mini\"", content);
            Assert.Contains("[mcp_servers.unity-lean-mcp]", content);
            Assert.Contains($"args = [\"UnityLeanMcp.Mcp.dll\", \"--project\", \"{projectRoot}\"]", content);
            Assert.Contains($"cwd = \"{mcpDir}\"", content);
        }
        finally
        {
            if (Directory.Exists(tempBase)) Directory.Delete(tempBase, true);
        }
    }


    [Fact]
    public void AppendCodexMcpConfig_WhenExactSameConfig_LeavesContentUnchanged()
    {
        string tempBase = Path.Combine(Path.GetTempPath(), "test_codex_" + Guid.NewGuid().ToString("N"));
        try
        {
            string configFile = Path.Combine(tempBase, ".codex", "config.toml");
            Directory.CreateDirectory(Path.GetDirectoryName(configFile)!);
            string mcpDir = "C:/SamePath/MCP~/";
            string projectRoot = "C:/SameProject";
            AppendCodexMcpConfig(configFile, mcpDir, projectRoot);
            string original = File.ReadAllText(configFile);

            // Re-run with same configuration
            AppendCodexMcpConfig(configFile, mcpDir, projectRoot);
            string second = File.ReadAllText(configFile);

            Assert.Equal(original, second);
        }
        finally
        {
            if (Directory.Exists(tempBase)) Directory.Delete(tempBase, true);
        }
    }

    [Fact]
    public void AppendCodexMcpConfig_WithFilenameOnlyPath_CreatesFile()
    {
        string configFile = $"codex_test_{Guid.NewGuid():N}.toml";
        try
        {
            AppendCodexMcpConfig(configFile, "C:/Packages/UnityLeanMcp/MCP~/", "C:/Projects/MyGame");

            Assert.True(File.Exists(configFile));
            string content = File.ReadAllText(configFile);
            Assert.Contains("[mcp_servers.unity-lean-mcp]", content);
            Assert.DoesNotContain("\r\n", content);
        }
        finally
        {
            if (File.Exists(configFile)) File.Delete(configFile);
        }
    }

    [Fact]
    public void AppendCodexMcpConfig_WithQuotesInMcpDirAndProjectRoot_EscapesTomlString()
    {
        string tempBase = Path.Combine(Path.GetTempPath(), "test_codex_" + Guid.NewGuid().ToString("N"));
        try
        {
            string configFile = Path.Combine(tempBase, ".codex", "config.toml");
            string mcpDir = "/tmp/my \"quoted\" dir/MCP~/";
            string projectRoot = "/tmp/my \"quoted\" project";

            AppendCodexMcpConfig(configFile, mcpDir, projectRoot);

            string content = File.ReadAllText(configFile);
            Assert.Contains("args = [\"UnityLeanMcp.Mcp.dll\", \"--project\", \"/tmp/my \\\"quoted\\\" project\"]", content);
            Assert.Contains("cwd = \"/tmp/my \\\"quoted\\\" dir/MCP~/\"", content);
        }
        finally
        {
            if (Directory.Exists(tempBase)) Directory.Delete(tempBase, true);
        }
    }

    [Fact]
    public void AppendCodexMcpConfig_IgnoresCommentedAndSubTableHeaders_AppendsNewSection()
    {
        string tempBase = Path.Combine(Path.GetTempPath(), "test_codex_" + Guid.NewGuid().ToString("N"));
        try
        {
            string configFile = Path.Combine(tempBase, ".codex", "config.toml");
            Directory.CreateDirectory(Path.GetDirectoryName(configFile)!);
            string existing = "# [mcp_servers.unity-lean-mcp]\n[mcp_servers.unity-lean-mcp.env]\nFOO = \"bar\"\n";
            File.WriteAllText(configFile, existing);

            AppendCodexMcpConfig(configFile, "C:/Packages/UnityLeanMcp/MCP~/", "C:/Projects/MyGame");

            string content = File.ReadAllText(configFile);
            Assert.StartsWith(existing, content);
            Assert.Contains("\n[mcp_servers.unity-lean-mcp]\n", content);
            Assert.DoesNotContain("\r\n", content);
        }
        finally
        {
            if (Directory.Exists(tempBase)) Directory.Delete(tempBase, true);
        }
    }

    [Fact]
    public void AppendCodexMcpConfig_ReplacesAnchoredSectionWithLfOnly()
    {
        string tempBase = Path.Combine(Path.GetTempPath(), "test_codex_" + Guid.NewGuid().ToString("N"));
        try
        {
            string configFile = Path.Combine(tempBase, ".codex", "config.toml");
            Directory.CreateDirectory(Path.GetDirectoryName(configFile)!);
            string existing =
                "[model]\nname = \"o3-mini\"\n\n" +
                "  [mcp_servers.unity-lean-mcp] # inline comment\n" +
                "cwd = \"C:/Old/MCP~/\"\n\n" +
                "[other]\nvalue = 1\n";
            File.WriteAllText(configFile, existing);

            AppendCodexMcpConfig(configFile, "C:/New/MCP~/", "C:/New/Project");

            string content = File.ReadAllText(configFile);
            Assert.Contains("args = [\"UnityLeanMcp.Mcp.dll\", \"--project\", \"C:/New/Project\"]", content);
            Assert.Contains("cwd = \"C:/New/MCP~/\"", content);
            Assert.DoesNotContain("C:/Old/MCP~/", content);
            Assert.Contains("[other]\nvalue = 1\n", content);
            Assert.DoesNotContain("\r\n", content);
        }
        finally
        {
            if (Directory.Exists(tempBase)) Directory.Delete(tempBase, true);
        }
    }

    [Fact]
    public void AppendCodexMcpConfig_WhenNextTableHeaderIsIndented_PreservesRemainderOfFile()
    {
        string tempBase = Path.Combine(Path.GetTempPath(), "test_codex_" + Guid.NewGuid().ToString("N"));
        try
        {
            string configFile = Path.Combine(tempBase, ".codex", "config.toml");
            Directory.CreateDirectory(Path.GetDirectoryName(configFile)!);
            string existing =
                "[mcp_servers.unity-lean-mcp]\n" +
                "cwd = \"C:/Old/MCP~/\"\n\n" +
                "  [mcp_servers.other]\n" +
                "command = \"node\"\n\n" +
                "\t[profiles.default]\n" +
                "model = \"o3\"\n";
            File.WriteAllText(configFile, existing);

            AppendCodexMcpConfig(configFile, "C:/New/MCP~/", "C:/New/Project");

            string content = File.ReadAllText(configFile);
            Assert.Contains("args = [\"UnityLeanMcp.Mcp.dll\", \"--project\", \"C:/New/Project\"]", content);
            Assert.Contains("cwd = \"C:/New/MCP~/\"", content);
            Assert.DoesNotContain("C:/Old/MCP~/", content);
            Assert.Contains("  [mcp_servers.other]\ncommand = \"node\"\n", content);
            Assert.Contains("\t[profiles.default]\nmodel = \"o3\"\n", content);
            Assert.DoesNotContain("\r\n", content);
        }
        finally
        {
            if (Directory.Exists(tempBase)) Directory.Delete(tempBase, true);
        }
    }

    [Fact]
    public void AppendCodexMcpConfig_WhenExistingFileLacksTrailingNewline_UsesLfOnly()
    {
        string tempBase = Path.Combine(Path.GetTempPath(), "test_codex_" + Guid.NewGuid().ToString("N"));
        try
        {
            string configFile = Path.Combine(tempBase, ".codex", "config.toml");
            Directory.CreateDirectory(Path.GetDirectoryName(configFile)!);
            File.WriteAllText(configFile, "[model]\nname = \"o3-mini\"");

            AppendCodexMcpConfig(configFile, "C:/Packages/UnityLeanMcp/MCP~/", "C:/Projects/MyGame");

            string content = File.ReadAllText(configFile);
            Assert.StartsWith("[model]\nname = \"o3-mini\"\n\n[mcp_servers.unity-lean-mcp]\n", content);
            Assert.DoesNotContain("\r\n", content);
        }
        finally
        {
            if (Directory.Exists(tempBase)) Directory.Delete(tempBase, true);
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("   \n\t  ")]
    public void AppendCodexMcpConfig_WhenFileIsEmptyOrWhitespace_DoesNotPrependBlankLines(string initialContent)
    {
        string tempBase = Path.Combine(Path.GetTempPath(), "test_codex_empty_" + Guid.NewGuid().ToString("N"));
        try
        {
            string configFile = Path.Combine(tempBase, ".codex", "config.toml");
            Directory.CreateDirectory(Path.GetDirectoryName(configFile)!);
            File.WriteAllBytes(configFile, System.Text.Encoding.UTF8.GetBytes(initialContent));

            AppendCodexMcpConfig(configFile, "C:/Packages/UnityLeanMcp/MCP~/", "C:/Projects/MyGame");

            string content = File.ReadAllText(configFile);
            Assert.StartsWith("[mcp_servers.unity-lean-mcp]\n", content);
            Assert.DoesNotContain("\r\n", content);
        }
        finally
        {
            if (Directory.Exists(tempBase)) Directory.Delete(tempBase, true);
        }
    }

    [Fact]
    public void AppendCodexMcpConfig_WithTomlControlCharactersInMcpDirAndProjectRoot_EscapesTomlBasicString()
    {
        string tempBase = Path.Combine(Path.GetTempPath(), "test_codex_escape_" + Guid.NewGuid().ToString("N"));
        try
        {
            string configFile = Path.Combine(tempBase, ".codex", "config.toml");
            string mcpDir = "/tmp/a\bb\tc\nd\fe\rf\u0001g\u007Fh\"i/MCP~/";
            string projectRoot = "/tmp/proj\t\"name\"";

            AppendCodexMcpConfig(configFile, mcpDir, projectRoot);

            string content = File.ReadAllText(configFile);
            Assert.Contains("args = [\"UnityLeanMcp.Mcp.dll\", \"--project\", \"/tmp/proj\\t\\\"name\\\"\"]", content);
            Assert.Contains("cwd = \"/tmp/a\\bb\\tc\\nd\\fe\\rf\\u0001g\\u007Fh\\\"i/MCP~/\"", content);
        }
        finally
        {
            if (Directory.Exists(tempBase)) Directory.Delete(tempBase, true);
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void ConfigWriters_WhenProjectRootIsMissing_ThrowArgumentException(string? projectRoot)
    {
        string tempBase = Path.Combine(Path.GetTempPath(), "test_missing_proj_" + Guid.NewGuid().ToString("N"));
        string jsonPath = Path.Combine(tempBase, ".cursor", "mcp.json");
        string tomlPath = Path.Combine(tempBase, ".codex", "config.toml");
        Assert.Throws<ArgumentException>(() => UpdateOrWriteMcpConfig(jsonPath, "C:/MCP~/", projectRoot!));
        Assert.Throws<ArgumentException>(() => AppendCodexMcpConfig(tomlPath, "C:/MCP~/", projectRoot!));
    }

    [Fact]
    public void TrackedMcpConfig_VsCode_UsesWorkspaceFolderVariableAndMcpDll()
    {
        string repositoryRoot = McpTestClient.GetRepoRoot();
        string configPath = Path.Combine(repositoryRoot, ".vscode", "mcp.json");

        Assert.True(File.Exists(configPath), $"Expected tracked MCP config at {configPath}");

        using var document = JsonDocument.Parse(File.ReadAllText(configPath));
        JsonElement server = document.RootElement
            .GetProperty("servers")
            .GetProperty("unity-lean-mcp");

        Assert.Equal("dotnet", server.GetProperty("command").GetString());
        string[] args = server.GetProperty("args").EnumerateArray().Select(value => value.GetString()!).ToArray();
        Assert.Equal(new[] { "UnityLeanMcp.Mcp.dll", "--project", "${workspaceFolder}/src/UnityLeanMcp.Unity3d" }, args);
        Assert.True(server.TryGetProperty("cwd", out JsonElement cwdElement));
        string cwd = cwdElement.GetString()!;
        Assert.StartsWith("${workspaceFolder}/", cwd);
        Assert.EndsWith("/MCP~/", cwd);
        Assert.DoesNotContain("C:/Users/perev/", File.ReadAllText(configPath), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void TrackedMcpConfig_Claude_UsesClaudeProjectDirVariableAndMcpDll()
    {
        string repositoryRoot = McpTestClient.GetRepoRoot();
        string configPath = Path.Combine(repositoryRoot, ".mcp.json");

        Assert.True(File.Exists(configPath), $"Expected tracked MCP config at {configPath}");

        using var document = JsonDocument.Parse(File.ReadAllText(configPath));
        JsonElement server = document.RootElement
            .GetProperty("mcpServers")
            .GetProperty("unity-lean-mcp");

        Assert.Equal("dotnet", server.GetProperty("command").GetString());
        string[] args = server.GetProperty("args").EnumerateArray().Select(value => value.GetString()!).ToArray();
        Assert.Equal(3, args.Length);
        Assert.StartsWith("${CLAUDE_PROJECT_DIR:-.}/", args[0]);
        Assert.EndsWith("/MCP~/UnityLeanMcp.Mcp.dll", args[0]);
        Assert.Equal("--project", args[1]);
        Assert.Equal("${CLAUDE_PROJECT_DIR:-.}/src/UnityLeanMcp.Unity3d", args[2]);
        Assert.False(server.TryGetProperty("cwd", out _));
        Assert.DoesNotContain("C:/Users/perev/", File.ReadAllText(configPath), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void McpInstaller_Install_GeneratesHashedAntigravityPluginAndAllClientConfigs()
    {
        string tempBase = Path.Combine(Path.GetTempPath(), "mcp_install_all_" + Guid.NewGuid().ToString("N"));
        string workspaceRoot = Path.Combine(tempBase, "repo");
        string projectRoot = Path.Combine(workspaceRoot, "src", "UnityLeanMcp.Unity3d");
        string mcpDirectory = Path.Combine(projectRoot, "Packages", "com.pereviader.unityleanmcp", "MCP~");
        Directory.CreateDirectory(Path.Combine(projectRoot, "Assets"));
        Directory.CreateDirectory(Path.Combine(projectRoot, "ProjectSettings"));
        Directory.CreateDirectory(mcpDirectory);
        try
        {
            McpInstallResult result = McpInstaller.Install(workspaceRoot, projectRoot, mcpDirectory);

            string expectedHash = McpConfigurationPaths.GetAntigravityServerKey(projectRoot);
            Assert.Equal(expectedHash, result.AntigravityServerKey);
            Assert.Matches("^[0-9a-f]{8}$", expectedHash);

            string pluginJsonPath = Path.Combine(workspaceRoot, ".agents", "plugins", "unity-lean-mcp", "plugin.json");
            Assert.True(File.Exists(pluginJsonPath));
            using (var pluginDoc = JsonDocument.Parse(File.ReadAllText(pluginJsonPath)))
            {
                Assert.Equal("unity-lean-mcp", pluginDoc.RootElement.GetProperty("name").GetString());
            }

            string agyConfigPath = Path.Combine(workspaceRoot, ".agents", "plugins", "unity-lean-mcp", "mcp_config.json");
            Assert.True(File.Exists(agyConfigPath));
            using (var agyDoc = JsonDocument.Parse(File.ReadAllText(agyConfigPath)))
            {
                JsonElement servers = agyDoc.RootElement.GetProperty("mcpServers");
                Assert.False(servers.TryGetProperty("unity-lean-mcp", out _));
                JsonElement server = servers.GetProperty(expectedHash);
                Assert.Equal("dotnet", server.GetProperty("command").GetString());
                string[] args = server.GetProperty("args").EnumerateArray().Select(v => v.GetString()!).ToArray();
                Assert.Equal(
                    new[]
                    {
                        "${PLUGIN_ROOT}/../../../src/UnityLeanMcp.Unity3d/Packages/com.pereviader.unityleanmcp/MCP~/UnityLeanMcp.Mcp.dll",
                        "--project",
                        "${PLUGIN_ROOT}/../../../src/UnityLeanMcp.Unity3d"
                    },
                    args);
                Assert.False(server.TryGetProperty("cwd", out _));
            }

            Assert.True(File.Exists(Path.Combine(workspaceRoot, ".vscode", "mcp.json")));
            Assert.True(File.Exists(Path.Combine(workspaceRoot, ".cursor", "mcp.json")));
            Assert.True(File.Exists(Path.Combine(workspaceRoot, ".mcp.json")));
            Assert.True(File.Exists(Path.Combine(workspaceRoot, ".codex", "config.toml")));
            Assert.Equal(5, result.InstalledConfigPaths.Count);
        }
        finally
        {
            if (Directory.Exists(tempBase)) Directory.Delete(tempBase, true);
        }
    }

    [Fact]
    public void McpConfigurationPaths_GetAntigravityServerKey_DistinguishesProjectsAndWorktrees()
    {
        string tempBase = Path.Combine(Path.GetTempPath(), "mcp_hash_wt_" + Guid.NewGuid().ToString("N"));
        string worktreeA = Path.Combine(tempBase, "repo-main", "src", "UnityLeanMcp.Unity3d");
        string worktreeB = Path.Combine(tempBase, "repo-feature", "src", "UnityLeanMcp.Unity3d");
        Directory.CreateDirectory(worktreeA);
        Directory.CreateDirectory(worktreeB);
        try
        {
            string keyA = McpConfigurationPaths.GetAntigravityServerKey(worktreeA);
            string keyB = McpConfigurationPaths.GetAntigravityServerKey(worktreeB);

            Assert.Matches("^[0-9a-f]{8}$", keyA);
            Assert.Matches("^[0-9a-f]{8}$", keyB);
            Assert.NotEqual(keyA, keyB);
        }
        finally
        {
            if (Directory.Exists(tempBase)) Directory.Delete(tempBase, true);
        }
    }

    [Fact]
    public void McpConfigurationPaths_GetAntigravityServerKey_IsDeterministicAcrossEquivalentSpellings()
    {
        string tempBase = Path.Combine(Path.GetTempPath(), "mcp_hash_norm_" + Guid.NewGuid().ToString("N"));
        string projectRoot = Path.Combine(tempBase, "MyUnityProject");
        Directory.CreateDirectory(projectRoot);
        try
        {
            string keyBase = McpConfigurationPaths.GetAntigravityServerKey(projectRoot);
            string keyTrailingSlash = McpConfigurationPaths.GetAntigravityServerKey(projectRoot + Path.DirectorySeparatorChar);
            string keyForwardSlashes = McpConfigurationPaths.GetAntigravityServerKey(projectRoot.Replace('\\', '/') + "/");

            Assert.Equal(keyBase, keyTrailingSlash);
            Assert.Equal(keyBase, keyForwardSlashes);

            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                Assert.Equal(keyBase, McpConfigurationPaths.GetAntigravityServerKey(projectRoot.ToLowerInvariant()));
                Assert.Equal(keyBase, McpConfigurationPaths.GetAntigravityServerKey(projectRoot.ToUpperInvariant()));
            }
        }
        finally
        {
            if (Directory.Exists(tempBase)) Directory.Delete(tempBase, true);
        }
    }

    [Fact]
    public void UpdateOrWriteMcpConfig_Antigravity_RemovesLegacyUnityLeanMcpKeyPreservingOthers()
    {
        string tempBase = Path.Combine(Path.GetTempPath(), "mcp_agy_upgrade_" + Guid.NewGuid().ToString("N"));
        string workspaceRoot = Path.Combine(tempBase, "repo");
        string projectRoot = Path.Combine(workspaceRoot, "UnityProject");
        string mcpDirectory = Path.Combine(projectRoot, "Packages", "com.example.mcp", "MCP~");
        string configPath = Path.Combine(workspaceRoot, ".agents", "plugins", "unity-lean-mcp", "mcp_config.json");
        Directory.CreateDirectory(Path.GetDirectoryName(configPath)!);
        Directory.CreateDirectory(mcpDirectory);
        try
        {
            File.WriteAllText(
                configPath,
                "{\n  \"mcpServers\": {\n    \"unity-lean-mcp\": { \"command\": \"old\" },\n    \"custom\": { \"command\": \"keep\" }\n  }\n}");

            UpdateOrWriteMcpConfig(configPath, mcpDirectory, projectRoot, "mcpServers", workspaceRoot);

            string expectedHash = McpConfigurationPaths.GetAntigravityServerKey(projectRoot);
            using var doc = JsonDocument.Parse(File.ReadAllText(configPath));
            JsonElement servers = doc.RootElement.GetProperty("mcpServers");
            Assert.False(servers.TryGetProperty("unity-lean-mcp", out _));
            Assert.True(servers.TryGetProperty("custom", out _));
            Assert.True(servers.TryGetProperty(expectedHash, out _));
        }
        finally
        {
            if (Directory.Exists(tempBase)) Directory.Delete(tempBase, true);
        }
    }

    [Fact]
    public void Program_TryResolveInstallPaths_DefaultsWorkspaceToCwdAndProjectToWorkspace()
    {
        string unityProject = CreateTempUnityProject();
        try
        {
            bool ok = Program.TryResolveInstallPaths(
                Array.Empty<string>(),
                unityProject,
                out string? workspaceRoot,
                out string? projectRoot,
                out string? error);

            Assert.True(ok, error);
            Assert.Equal(Path.GetFullPath(unityProject), workspaceRoot);
            Assert.Equal(Path.GetFullPath(unityProject), projectRoot);
            Assert.Null(error);
        }
        finally
        {
            if (Directory.Exists(unityProject)) Directory.Delete(unityProject, true);
        }
    }

    [Fact]
    public void Program_TryResolveInstallPaths_WhenExplicitWorkspaceAndNestedProject_ResolvesBoth()
    {
        string tempBase = Path.Combine(Path.GetTempPath(), "mcp_resolve_nested_" + Guid.NewGuid().ToString("N"));
        string nestedProject = Path.Combine(tempBase, "src", "UnityGame");
        Directory.CreateDirectory(Path.Combine(nestedProject, "Assets"));
        Directory.CreateDirectory(Path.Combine(nestedProject, "ProjectSettings"));
        try
        {
            bool ok = Program.TryResolveInstallPaths(
                new[] { "--workspace", tempBase, "--project", nestedProject },
                Path.GetTempPath(),
                out string? workspaceRoot,
                out string? projectRoot,
                out string? error);

            Assert.True(ok, error);
            Assert.Equal(Path.GetFullPath(tempBase), workspaceRoot);
            Assert.Equal(Path.GetFullPath(nestedProject), projectRoot);
            Assert.Null(error);
        }
        finally
        {
            if (Directory.Exists(tempBase)) Directory.Delete(tempBase, true);
        }
    }

    [Fact]
    public void Program_TryResolveInstallPaths_WhenWorkspaceIsNotUnityProjectAndNoProjectFlag_ReturnsHintedError()
    {
        string nonUnityDir = Path.Combine(Path.GetTempPath(), "mcp_non_unity_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(nonUnityDir);
        try
        {
            bool ok = Program.TryResolveInstallPaths(
                Array.Empty<string>(),
                nonUnityDir,
                out string? workspaceRoot,
                out string? projectRoot,
                out string? error);

            Assert.False(ok);
            Assert.Null(workspaceRoot);
            Assert.Null(projectRoot);
            Assert.Contains("--project", error);
        }
        finally
        {
            if (Directory.Exists(nonUnityDir)) Directory.Delete(nonUnityDir, true);
        }
    }

    [Fact]
    public void CliInstall_Subprocess_InstallsConfigsUsingDefaultsAndFailsOnInvalidArgs()
    {
        string mcpDll = Path.Combine(AppContext.BaseDirectory, "UnityLeanMcp.Mcp.dll");
        Assert.True(File.Exists(mcpDll), $"Expected MCP host DLL at {mcpDll}");

        string unityProject = CreateTempUnityProject();
        try
        {
            var (exitCode, stdout, stderr) = RunMcpHostCli(mcpDll, "install", unityProject);
            Assert.Equal(0, exitCode);
            Assert.Contains(".agents/plugins/unity-lean-mcp/mcp_config.json", stdout);
            Assert.True(string.IsNullOrWhiteSpace(stderr), stderr);

            string agyConfigPath = Path.Combine(unityProject, ".agents", "plugins", "unity-lean-mcp", "mcp_config.json");
            Assert.True(File.Exists(agyConfigPath));
            string expectedHash = McpConfigurationPaths.GetAntigravityServerKey(unityProject);
            using var doc = JsonDocument.Parse(File.ReadAllText(agyConfigPath));
            Assert.True(doc.RootElement.GetProperty("mcpServers").TryGetProperty(expectedHash, out _));

            var (failCode, _, failErr) = RunMcpHostCli(mcpDll, "install --unknown-flag", unityProject);
            Assert.NotEqual(0, failCode);
            Assert.Contains("Unknown option", failErr);
        }
        finally
        {
            if (Directory.Exists(unityProject)) Directory.Delete(unityProject, true);
        }
    }

    private static (int ExitCode, string Stdout, string Stderr) RunMcpHostCli(string mcpDll, string subArgs, string workingDirectory)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "dotnet",
            Arguments = $"\"{mcpDll}\" {subArgs}",
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        using var process = Process.Start(psi)!;
        string stdout = process.StandardOutput.ReadToEnd();
        string stderr = process.StandardError.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, stdout, stderr);
    }

    [Fact]
    public void GeneratedMcpConfig_Cursor_UsesAbsoluteCwdAndMcpDll()
    {
        string tempBase = Path.Combine(Path.GetTempPath(), "cursor_config_" + Guid.NewGuid().ToString("N"));
        string repositoryRoot = Path.Combine(tempBase, "repository");
        string projectRoot = Path.Combine(repositoryRoot, "src", "UnityLeanMcp.Unity3d");
        string mcpDirectory = Path.Combine(projectRoot, "Packages", "com.example.mcp", "MCP~");
        string configPath = Path.Combine(repositoryRoot, ".cursor", "mcp.json");

        Directory.CreateDirectory(mcpDirectory);
        try
        {
            UpdateOrWriteMcpConfig(configPath, mcpDirectory, projectRoot);

            using var document = JsonDocument.Parse(File.ReadAllText(configPath));
            JsonElement server = document.RootElement
                .GetProperty("mcpServers")
                .GetProperty("unity-lean-mcp");

            Assert.Equal("dotnet", server.GetProperty("command").GetString());
            string[] args = server.GetProperty("args").EnumerateArray().Select(value => value.GetString()!).ToArray();
            string expectedProject = McpConfigurationPaths.FormatProjectRootPath(projectRoot);
            Assert.Equal(new[] { "UnityLeanMcp.Mcp.dll", "--project", expectedProject }, args);
            Assert.True(server.TryGetProperty("cwd", out JsonElement cwdElement));
            string cwd = cwdElement.GetString()!;
            Assert.True(Path.IsPathRooted(cwd));
            Assert.EndsWith("/MCP~/", cwd);
            Assert.True(Directory.Exists(cwd.TrimEnd('/')));
        }
        finally
        {
            if (Directory.Exists(tempBase)) Directory.Delete(tempBase, true);
        }
    }

    [Fact]
    public void GeneratedMcpConfig_Codex_UsesAbsoluteCwdProjectAndTimeout()
    {
        string tempBase = Path.Combine(Path.GetTempPath(), "codex_config_" + Guid.NewGuid().ToString("N"));
        string repositoryRoot = Path.Combine(tempBase, "repository");
        string projectRoot = Path.Combine(repositoryRoot, "src", "UnityLeanMcp.Unity3d");
        string mcpDirectory = Path.Combine(projectRoot, "Packages", "com.example.mcp", "MCP~");
        string configPath = Path.Combine(repositoryRoot, ".codex", "config.toml");

        Directory.CreateDirectory(mcpDirectory);
        try
        {
            AppendCodexMcpConfig(configPath, mcpDirectory, projectRoot);

            string content = File.ReadAllText(configPath);
            string expectedProject = McpConfigurationPaths.FormatProjectRootPath(projectRoot);
            string expectedCwd = mcpDirectory.Replace('\\', '/').TrimEnd('/') + "/";
            Assert.Contains("[mcp_servers.unity-lean-mcp]", content);
            Assert.Contains("command = \"dotnet\"", content);
            Assert.Contains($"args = [\"UnityLeanMcp.Mcp.dll\", \"--project\", \"{expectedProject}\"]", content);
            Assert.Contains($"cwd = \"{expectedCwd}\"", content);
            Assert.Contains("tool_timeout_sec = 1800", content);
        }
        finally
        {
            if (Directory.Exists(tempBase)) Directory.Delete(tempBase, true);
        }
    }

    [Fact]
    public void McpConfigurationPaths_TryGetWorkspaceRootVariable_IdentifiesSupportedClients()
    {
        Assert.True(McpConfigurationPaths.TryGetWorkspaceRootVariable(".vscode/mcp.json", out string? vsVar));
        Assert.Equal("${workspaceFolder}", vsVar);

        Assert.True(McpConfigurationPaths.TryGetWorkspaceRootVariable("C:/repo/.vscode/mcp.json", out string? vsVarAbs));
        Assert.Equal("${workspaceFolder}", vsVarAbs);

        Assert.True(McpConfigurationPaths.TryGetWorkspaceRootVariable(".mcp.json", out string? claudeVar));
        Assert.Equal("${CLAUDE_PROJECT_DIR:-.}", claudeVar);

        Assert.True(McpConfigurationPaths.TryGetWorkspaceRootVariable("C:/repo/.mcp.json", out string? claudeVarAbs));
        Assert.Equal("${CLAUDE_PROJECT_DIR:-.}", claudeVarAbs);

        Assert.True(McpConfigurationPaths.TryGetWorkspaceRootVariable(".agents/plugins/unity-lean-mcp/mcp_config.json", out string? agyVar));
        Assert.Equal("${PLUGIN_ROOT}/../../..", agyVar);

        Assert.True(McpConfigurationPaths.TryGetWorkspaceRootVariable("C:/repo/.agents/plugins/unity-lean-mcp/mcp_config.json", out string? agyVarAbs));
        Assert.Equal("${PLUGIN_ROOT}/../../..", agyVarAbs);

        Assert.False(McpConfigurationPaths.TryGetWorkspaceRootVariable(".cursor/mcp.json", out _));
        Assert.False(McpConfigurationPaths.TryGetWorkspaceRootVariable(".codex/config.toml", out _));
    }

    [Fact]
    public void McpConfigurationPaths_UsesDllPathArgument_IdentifiesClaudeAndAntigravity()
    {
        Assert.True(McpConfigurationPaths.UsesDllPathArgument(".mcp.json"));
        Assert.True(McpConfigurationPaths.UsesDllPathArgument("C:/repo/.mcp.json"));
        Assert.True(McpConfigurationPaths.UsesDllPathArgument(".agents/plugins/unity-lean-mcp/mcp_config.json"));
        Assert.True(McpConfigurationPaths.UsesDllPathArgument("C:\\repo\\.agents\\plugins\\unity-lean-mcp\\mcp_config.json"));

        Assert.False(McpConfigurationPaths.UsesDllPathArgument(".vscode/mcp.json"));
        Assert.False(McpConfigurationPaths.UsesDllPathArgument(".cursor/mcp.json"));
        Assert.False(McpConfigurationPaths.UsesDllPathArgument(".codex/config.toml"));
    }

    [Fact]
    public void McpConfigurationPaths_TryGetWorkspaceRelativePath_WhenInsideRepositoryAndPreservingTrailingSlash_ReturnsFormattedVariablePath()
    {
        string repositoryRoot = Path.Combine(Path.GetTempPath(), "mcp_paths_" + Guid.NewGuid().ToString("N"));
        string mcpDirectory = Path.Combine(repositoryRoot, "src", "UnityProject", "Packages", "com.example.mcp", "MCP~") + "/";

        try
        {
            bool vsSuccess = McpConfigurationPaths.TryGetWorkspaceRelativePath(
                repositoryRoot,
                mcpDirectory,
                Path.Combine(repositoryRoot, ".vscode", "mcp.json"),
                preserveTrailingSlash: true,
                out string? vsPath);
            Assert.True(vsSuccess);
            Assert.Equal("${workspaceFolder}/src/UnityProject/Packages/com.example.mcp/MCP~/", vsPath);

            bool claudeSuccess = McpConfigurationPaths.TryGetWorkspaceRelativePath(
                repositoryRoot,
                mcpDirectory,
                Path.Combine(repositoryRoot, ".mcp.json"),
                preserveTrailingSlash: true,
                out string? claudePath);
            Assert.True(claudeSuccess);
            Assert.Equal("${CLAUDE_PROJECT_DIR:-.}/src/UnityProject/Packages/com.example.mcp/MCP~/", claudePath);

            bool agySuccess = McpConfigurationPaths.TryGetWorkspaceRelativePath(
                repositoryRoot,
                mcpDirectory,
                Path.Combine(repositoryRoot, ".agents", "plugins", "unity-lean-mcp", "mcp_config.json"),
                preserveTrailingSlash: true,
                out string? agyPath);
            Assert.True(agySuccess);
            Assert.Equal("${PLUGIN_ROOT}/../../../src/UnityProject/Packages/com.example.mcp/MCP~/", agyPath);

            bool cursorSuccess = McpConfigurationPaths.TryGetWorkspaceRelativePath(
                repositoryRoot,
                mcpDirectory,
                Path.Combine(repositoryRoot, ".cursor", "mcp.json"),
                preserveTrailingSlash: true,
                out _);
            Assert.False(cursorSuccess);
        }
        finally
        {
            if (Directory.Exists(repositoryRoot)) Directory.Delete(repositoryRoot, true);
        }
    }

    [Theory]
    [InlineData(".mcp.json", "${CLAUDE_PROJECT_DIR:-.}/src/UnityProject/Packages/com.example.mcp/MCP~/UnityLeanMcp.Mcp.dll", "${CLAUDE_PROJECT_DIR:-.}/src/UnityProject")]
    [InlineData(".agents/plugins/unity-lean-mcp/mcp_config.json", "${PLUGIN_ROOT}/../../../src/UnityProject/Packages/com.example.mcp/MCP~/UnityLeanMcp.Mcp.dll", "${PLUGIN_ROOT}/../../../src/UnityProject")]
    public void UpdateOrWriteMcpConfig_ForClaudeAndAntigravity_InRepo_UsesAnchoredDllArgWithoutCwd(
        string relativeConfigPath,
        string expectedDllArg,
        string expectedProjectArg)
    {
        string tempBase = Path.Combine(Path.GetTempPath(), "mcp_arg_inrepo_" + Guid.NewGuid().ToString("N"));
        string repositoryRoot = Path.Combine(tempBase, "repository");
        string projectRoot = Path.Combine(repositoryRoot, "src", "UnityProject");
        string mcpDirectory = Path.Combine(projectRoot, "Packages", "com.example.mcp", "MCP~");
        string configPath = Path.Combine(repositoryRoot, relativeConfigPath.Replace('/', Path.DirectorySeparatorChar));

        Directory.CreateDirectory(mcpDirectory);
        try
        {
            UpdateOrWriteMcpConfig(configPath, mcpDirectory, projectRoot, "mcpServers", repositoryRoot);

            string expectedServerKey = McpConfigurationPaths.IsAntigravityConfigPath(configPath)
                ? McpConfigurationPaths.GetAntigravityServerKey(projectRoot)
                : McpConfigurationPaths.DefaultServerKey;

            using var document = JsonDocument.Parse(File.ReadAllText(configPath));
            JsonElement server = document.RootElement
                .GetProperty("mcpServers")
                .GetProperty(expectedServerKey);

            Assert.Equal("dotnet", server.GetProperty("command").GetString());
            string[] args = server.GetProperty("args").EnumerateArray().Select(value => value.GetString()!).ToArray();
            Assert.Equal(new[] { expectedDllArg, "--project", expectedProjectArg }, args);
            Assert.False(server.TryGetProperty("cwd", out _));
        }
        finally
        {
            if (Directory.Exists(tempBase)) Directory.Delete(tempBase, true);
        }
    }

    [Theory]
    [InlineData(".mcp.json", "${CLAUDE_PROJECT_DIR:-.}/src/UnityProject")]
    [InlineData(".agents/plugins/unity-lean-mcp/mcp_config.json", "${PLUGIN_ROOT}/../../../src/UnityProject")]
    public void UpdateOrWriteMcpConfig_ForClaudeAndAntigravity_OutsideRepo_UsesAbsoluteDllArgAndAnchoredProjectArgWithoutCwd(
        string relativeConfigPath,
        string expectedProjectArg)
    {
        string tempBase = Path.Combine(Path.GetTempPath(), "mcp_arg_ext_" + Guid.NewGuid().ToString("N"));
        string repositoryRoot = Path.Combine(tempBase, "repository");
        string projectRoot = Path.Combine(repositoryRoot, "src", "UnityProject");
        string externalMcpDir = Path.Combine(tempBase, "external-package", "MCP~");
        string configPath = Path.Combine(repositoryRoot, relativeConfigPath.Replace('/', Path.DirectorySeparatorChar));

        Directory.CreateDirectory(externalMcpDir);
        try
        {
            UpdateOrWriteMcpConfig(configPath, externalMcpDir, projectRoot, "mcpServers", repositoryRoot);

            string expectedServerKey = McpConfigurationPaths.IsAntigravityConfigPath(configPath)
                ? McpConfigurationPaths.GetAntigravityServerKey(projectRoot)
                : McpConfigurationPaths.DefaultServerKey;

            using var document = JsonDocument.Parse(File.ReadAllText(configPath));
            JsonElement server = document.RootElement
                .GetProperty("mcpServers")
                .GetProperty(expectedServerKey);

            Assert.Equal("dotnet", server.GetProperty("command").GetString());
            string[] args = server.GetProperty("args").EnumerateArray().Select(value => value.GetString()!).ToArray();
            string expectedArg = externalMcpDir.Replace('\\', '/').TrimEnd('/') + "/UnityLeanMcp.Mcp.dll";
            Assert.Equal(new[] { expectedArg, "--project", expectedProjectArg }, args);
            Assert.False(server.TryGetProperty("cwd", out _));
        }
        finally
        {
            if (Directory.Exists(tempBase)) Directory.Delete(tempBase, true);
        }
    }

    [Fact]
    public void McpConfigurationPaths_TryGetWorkspaceRelativePath_WithoutTrailingSlash_CoversAllCases()
    {
        string repositoryRoot = Path.Combine(Path.GetTempPath(), "mcp_proj_paths_" + Guid.NewGuid().ToString("N"));
        string subProject = Path.Combine(repositoryRoot, "src", "UnityProject");
        string externalProject = Path.Combine(Path.GetTempPath(), "mcp_ext_proj_" + Guid.NewGuid().ToString("N"));

        try
        {
            Assert.True(McpConfigurationPaths.TryGetWorkspaceRelativePath(
                repositoryRoot, subProject, Path.Combine(repositoryRoot, ".vscode", "mcp.json"), preserveTrailingSlash: false, out string? vsSub));
            Assert.Equal("${workspaceFolder}/src/UnityProject", vsSub);

            Assert.True(McpConfigurationPaths.TryGetWorkspaceRelativePath(
                repositoryRoot, repositoryRoot, Path.Combine(repositoryRoot, ".mcp.json"), preserveTrailingSlash: false, out string? claudeRoot));
            Assert.Equal("${CLAUDE_PROJECT_DIR:-.}", claudeRoot);

            Assert.True(McpConfigurationPaths.TryGetWorkspaceRelativePath(
                repositoryRoot, subProject, Path.Combine(repositoryRoot, ".agents", "plugins", "unity-lean-mcp", "mcp_config.json"), preserveTrailingSlash: false, out string? agySub));
            Assert.Equal("${PLUGIN_ROOT}/../../../src/UnityProject", agySub);

            Assert.False(McpConfigurationPaths.TryGetWorkspaceRelativePath(
                repositoryRoot, externalProject, Path.Combine(repositoryRoot, ".vscode", "mcp.json"), preserveTrailingSlash: false, out _));

            Assert.False(McpConfigurationPaths.TryGetWorkspaceRelativePath(
                repositoryRoot, subProject, Path.Combine(repositoryRoot, ".cursor", "mcp.json"), preserveTrailingSlash: false, out _));
        }
        finally
        {
            if (Directory.Exists(repositoryRoot)) Directory.Delete(repositoryRoot, true);
        }
    }

    [Fact]
    public void McpConfigurationPaths_FormatProjectRootPath_NormalizesSlashesAndPreservesRoots()
    {
        Assert.Equal("C:/Projects/MyGame", McpConfigurationPaths.FormatProjectRootPath(@"C:\Projects\MyGame\"));
        Assert.Equal("C:/", McpConfigurationPaths.FormatProjectRootPath(@"C:\"));
        Assert.Equal("/", McpConfigurationPaths.FormatProjectRootPath("///"));
        Assert.Equal("/tmp/game", McpConfigurationPaths.FormatProjectRootPath("/tmp/game///"));
        Assert.Equal(string.Empty, McpConfigurationPaths.FormatProjectRootPath("   "));
    }

    [Fact]
    public void TryResolveProjectRoot_WhenMissingCliAndEnv_ReturnsFalse()
    {
        bool ok = Program.TryResolveProjectRoot(Array.Empty<string>(), null, out string? resolved, out string? error);
        Assert.False(ok);
        Assert.Null(resolved);
        Assert.Contains("--project", error);
        Assert.Contains("UNITY_LEAN_MCP_PROJECT_ROOT", error);
    }

    [Theory]
    [InlineData("--project")]
    [InlineData("-p")]
    [InlineData("--project", "   ")]
    [InlineData("-p", "")]
    [InlineData("--project=")]
    [InlineData("--project=   ")]
    [InlineData("-p=")]
    public void TryResolveProjectRoot_WhenCliFlagHasMissingOrEmptyValue_ReturnsFalseWithoutEnvFallback(params string[] cliArgs)
    {
        string tempProject = CreateTempUnityProject();
        try
        {
            bool ok = Program.TryResolveProjectRoot(cliArgs, tempProject, out string? resolved, out string? error);
            Assert.False(ok);
            Assert.Null(resolved);
            Assert.False(string.IsNullOrWhiteSpace(error));
        }
        finally
        {
            if (Directory.Exists(tempProject)) Directory.Delete(tempProject, true);
        }
    }

    [Fact]
    public void TryResolveProjectRoot_CliForms_SucceedAndOverrideEnv()
    {
        string cliProject = CreateTempUnityProject();
        string envProject = CreateTempUnityProject();
        try
        {
            string expected = Path.GetFullPath(cliProject);
            string[][] variants =
            {
                new[] { "--project", cliProject },
                new[] { "-p", cliProject },
                new[] { $"--project={cliProject}" },
                new[] { $"-p={cliProject}" }
            };

            foreach (string[] variant in variants)
            {
                bool ok = Program.TryResolveProjectRoot(variant, envProject, out string? resolved, out string? error);
                Assert.True(ok, error);
                Assert.Equal(expected, resolved);
                Assert.Null(error);
            }
        }
        finally
        {
            if (Directory.Exists(cliProject)) Directory.Delete(cliProject, true);
            if (Directory.Exists(envProject)) Directory.Delete(envProject, true);
        }
    }

    [Fact]
    public void TryResolveProjectRoot_WhenEnvProvidedWithoutCli_Succeeds()
    {
        string envProject = CreateTempUnityProject();
        try
        {
            bool ok = Program.TryResolveProjectRoot(Array.Empty<string>(), envProject, out string? resolved, out string? error);
            Assert.True(ok, error);
            Assert.Equal(Path.GetFullPath(envProject), resolved);
            Assert.Null(error);
        }
        finally
        {
            if (Directory.Exists(envProject)) Directory.Delete(envProject, true);
        }
    }

    [Fact]
    public void TryResolveProjectRoot_WhenDirectoryDoesNotExist_ReturnsFalse()
    {
        string missingPath = Path.Combine(Path.GetTempPath(), "missing_unity_proj_" + Guid.NewGuid().ToString("N"));
        bool ok = Program.TryResolveProjectRoot(new[] { "--project", missingPath }, null, out string? resolved, out string? error);
        Assert.False(ok);
        Assert.Null(resolved);
        Assert.Contains("does not exist", error);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void TryResolveProjectRoot_WhenDirectoryMissingAssetsOrProjectSettings_ReturnsFalse(bool createAssets, bool createProjectSettings)
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "invalid_unity_proj_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        if (createAssets) Directory.CreateDirectory(Path.Combine(tempDir, "Assets"));
        if (createProjectSettings) Directory.CreateDirectory(Path.Combine(tempDir, "ProjectSettings"));
        try
        {
            bool ok = Program.TryResolveProjectRoot(new[] { "--project", tempDir }, null, out string? resolved, out string? error);
            Assert.False(ok);
            Assert.Null(resolved);
            Assert.Contains("Assets", error);
            Assert.Contains("ProjectSettings", error);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    private static string CreateTempUnityProject()
    {
        string projectDir = Path.Combine(Path.GetTempPath(), "valid_unity_proj_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(projectDir, "Assets"));
        Directory.CreateDirectory(Path.Combine(projectDir, "ProjectSettings"));
        return projectDir;
    }

    [Fact]
    public void McpConfigurationPaths_TryGetWorkspaceRelativePath_WhenOutsideRepository_ReturnsFalse()
    {
        string repositoryRoot = Path.Combine(Path.GetTempPath(), "mcp_paths_" + Guid.NewGuid().ToString("N"));
        string externalPackage = Path.Combine(Path.GetTempPath(), "mcp_package_" + Guid.NewGuid().ToString("N"), "MCP~") + "/";

        bool success = McpConfigurationPaths.TryGetWorkspaceRelativePath(
            repositoryRoot,
            externalPackage,
            Path.Combine(repositoryRoot, ".vscode", "mcp.json"),
            preserveTrailingSlash: true,
            out _);

        Assert.False(success);
    }

    [Fact]
    public void McpConfigurationPaths_TryGetRepositoryRelativePath_WhenTargetIsInsideRepository_ReturnsRelativePath()
    {
        string repositoryRoot = Path.Combine(Path.GetTempPath(), "mcp_paths_" + Guid.NewGuid().ToString("N"));
        string targetPath = Path.Combine(repositoryRoot, "src", "UnityProject", "Packages", "com.example.mcp", "MCP~", "UnityLeanMcp.Mcp.dll");

        bool success = McpConfigurationPaths.TryGetRepositoryRelativePath(
            repositoryRoot,
            targetPath,
            out string? relativePath);

        Assert.True(success);
        Assert.Equal("src/UnityProject/Packages/com.example.mcp/MCP~/UnityLeanMcp.Mcp.dll", relativePath);
    }

    [Fact]
    public void McpConfigurationPaths_TryGetRepositoryRelativePath_WhenTargetIsRepositoryRoot_UsesDotPath()
    {
        string repositoryRoot = Path.Combine(Path.GetTempPath(), "mcp_paths_" + Guid.NewGuid().ToString("N"));

        bool success = McpConfigurationPaths.TryGetRepositoryRelativePath(
            repositoryRoot,
            repositoryRoot,
            out string? relativePath);

        Assert.True(success);
        Assert.Equal(".", relativePath);
    }

    [Fact]
    public void McpConfigurationPaths_TryGetRepositoryRelativePath_WhenTargetIsOutsideRepository_ReturnsFalse()
    {
        string repositoryRoot = Path.Combine(Path.GetTempPath(), "mcp_paths_" + Guid.NewGuid().ToString("N"));
        string externalPackage = Path.Combine(Path.GetTempPath(), "mcp_package_" + Guid.NewGuid().ToString("N"), "MCP~");

        bool success = McpConfigurationPaths.TryGetRepositoryRelativePath(
            repositoryRoot,
            externalPackage,
            out _);

        Assert.False(success);
    }

    [Fact]
    public void McpConfigurationPaths_MakeRelativePath_PreservesHashAndPercentSequences()
    {
        string repositoryRoot = Path.Combine(Path.GetTempPath(), "mcp#paths_%20_" + Guid.NewGuid().ToString("N"));
        string targetPath = Path.Combine(repositoryRoot, "C#Projects", "My%20App", "config#1.json");

        string makeRelative = McpConfigurationPaths.MakeRelativePath(repositoryRoot, targetPath);
        Assert.Equal("C#Projects/My%20App/config#1.json", makeRelative);

        bool relativeSuccess = McpConfigurationPaths.TryGetRepositoryRelativePath(
            repositoryRoot,
            targetPath,
            out string? relativePath);
        Assert.True(relativeSuccess);
        Assert.Equal("C#Projects/My%20App/config#1.json", relativePath);
    }

    [Fact]
    public void McpConfigurationPaths_TryGetRepositoryRelativePath_RespectsOsCasingRules()
    {
        string baseTemp = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string unique = "mcp_case_" + Guid.NewGuid().ToString("N");
        string repoUpper = Path.Combine(baseTemp, unique, "RepoRoot");
        string repoLower = Path.Combine(baseTemp, unique, "reporoot");
        string targetPath = Path.Combine(repoLower, "SubFolder", "file.json");

        bool success = McpConfigurationPaths.TryGetRepositoryRelativePath(
            repoUpper,
            targetPath,
            out string? relativePath);

        bool isCaseInsensitiveOs = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);

        if (isCaseInsensitiveOs)
        {
            Assert.True(success);
            Assert.Equal("SubFolder/file.json", relativePath);
            Assert.Equal("SubFolder/file.json", McpConfigurationPaths.MakeRelativePath(repoUpper, targetPath));
        }
        else
        {
            Assert.False(success);
            Assert.Equal("../reporoot/SubFolder/file.json", McpConfigurationPaths.MakeRelativePath(repoUpper, targetPath));
        }
    }

    public static IEnumerable<object[]> PathComparisonPlatforms()
    {
        yield return new object[] { OSPlatform.Windows, StringComparison.OrdinalIgnoreCase };
        yield return new object[] { OSPlatform.OSX, StringComparison.Ordinal };
        yield return new object[] { OSPlatform.Linux, StringComparison.Ordinal };
    }

    [Theory]
    [MemberData(nameof(PathComparisonPlatforms))]
    public void McpConfigurationPaths_GetPathComparison_UsesOrdinalExceptOnWindows(
        OSPlatform platform,
        StringComparison expected)
    {
        StringComparison actual = McpConfigurationPaths.GetPathComparison(
            candidate => candidate == platform);

        Assert.Equal(expected, actual);
    }

    [Fact]
    public void McpConfigurationPaths_GetPathComparison_MatchesCurrentPlatform()
    {
        StringComparison expected = RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        Assert.Equal(expected, McpConfigurationPaths.GetPathComparison());
    }

    [Fact]
    public void McpConfigurationPaths_MakeRelativePath_WhenSiblingOrPrefixSimilar_ReturnsDotDotPath()
    {
        string baseTemp = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string repo = Path.Combine(baseTemp, "repo");
        string sibling = Path.Combine(baseTemp, "repo2", "file.txt");

        Assert.Equal("../repo2/file.txt", McpConfigurationPaths.MakeRelativePath(repo, sibling));
        Assert.False(McpConfigurationPaths.TryGetRepositoryRelativePath(repo, sibling, out _));
    }

    [Fact]
    public void McpConfigurationPaths_MakeRelativePath_WhenRootsDiffer_ReturnsAbsoluteTargetWithForwardSlashes()
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            return;
        }

        string fromPath = @"C:\Repo\Project";
        string toPath = @"D:\Other\file.txt";

        Assert.Equal("D:/Other/file.txt", McpConfigurationPaths.MakeRelativePath(fromPath, toPath));
        Assert.False(McpConfigurationPaths.TryGetRepositoryRelativePath(fromPath, toPath, out _));
    }

    [Fact]
    public void UnityLeanMcpInstaller_FindMcpDllPath_WhenMcpUpperExists_ReturnsUpperMcpDll()
    {
        string tempPackage = Path.Combine(Path.GetTempPath(), "test_pkg_" + Guid.NewGuid().ToString("N"));
        string mcpDir = Path.Combine(tempPackage, "MCP~");
        Directory.CreateDirectory(mcpDir);
        try
        {
            string resolved = UnityLeanMcpInstaller.FindMcpDllPath(tempPackage);
            string expected = Path.Combine(Path.GetFullPath(tempPackage), "MCP~", "UnityLeanMcp.Mcp.dll");
            Assert.Equal(expected, resolved);
        }
        finally
        {
            if (Directory.Exists(tempPackage)) Directory.Delete(tempPackage, true);
        }
    }

    [Fact]
    public void UnityLeanMcpInstaller_FindMcpDllPath_WhenOnlyMcpLowerExists_ReturnsLowerMcpDll()
    {
        string tempPackage = Path.Combine(Path.GetTempPath(), "test_pkg_" + Guid.NewGuid().ToString("N"));
        string mcpLowerDir = Path.Combine(tempPackage, "mcp~");
        Directory.CreateDirectory(mcpLowerDir);
        try
        {
            string resolved = UnityLeanMcpInstaller.FindMcpDllPath(tempPackage);
            // On a case-insensitive filesystem the preferred uppercase candidate
            // resolves to this same directory. Detect filesystem behavior, not OS name.
            string candidate = Directory.Exists(Path.Combine(tempPackage, "MCP~"))
                ? Path.Combine(Path.GetFullPath(tempPackage), "MCP~")
                : Path.Combine(Path.GetFullPath(tempPackage), "mcp~");
            string expected = Path.Combine(candidate, "UnityLeanMcp.Mcp.dll");
            Assert.Equal(expected, resolved);
        }
        finally
        {
            if (Directory.Exists(tempPackage)) Directory.Delete(tempPackage, true);
        }
    }

    [Fact]
    public void UnityLeanMcpInstaller_FindMcpDllPath_WhenNeitherExists_ReturnsDefaultUpperMcpDll()
    {
        string tempPackage = Path.Combine(Path.GetTempPath(), "test_pkg_" + Guid.NewGuid().ToString("N"));
        string expected = Path.Combine(Path.GetFullPath(tempPackage), "MCP~", "UnityLeanMcp.Mcp.dll");

        string resolved = UnityLeanMcpInstaller.FindMcpDllPath(tempPackage);
        Assert.Equal(expected, resolved);
    }
}
