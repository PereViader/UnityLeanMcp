using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace UnityLeanMcp.Mcp.Installer;

public sealed record McpInstallResult(
    string WorkspaceRoot,
    string ProjectRoot,
    string McpDirectory,
    string AntigravityServerKey,
    IReadOnlyList<string> InstalledConfigPaths);

public static class McpInstaller
{
    public static McpInstallResult Install(string workspaceRoot, string projectRoot, string mcpDirectory)
    {
        if (string.IsNullOrWhiteSpace(workspaceRoot))
        {
            throw new ArgumentException("Workspace root cannot be null or empty.", nameof(workspaceRoot));
        }

        if (string.IsNullOrWhiteSpace(projectRoot))
        {
            throw new ArgumentException("Project root cannot be null or empty.", nameof(projectRoot));
        }

        if (string.IsNullOrWhiteSpace(mcpDirectory))
        {
            throw new ArgumentException("MCP directory cannot be null or empty.", nameof(mcpDirectory));
        }

        string fullWorkspaceRoot = Path.GetFullPath(workspaceRoot);
        string fullProjectRoot = Path.GetFullPath(projectRoot);
        string normalizedMcpDir = McpConfigurationPaths.NormalizeDirectoryPath(mcpDirectory);
        string antigravityServerKey = McpConfigurationPaths.GetAntigravityServerKey(fullProjectRoot);

        string pluginDir = Path.Combine(fullWorkspaceRoot, ".agents", "plugins", McpConfigurationPaths.AntigravityPluginName);
        string pluginJsonPath = Path.Combine(pluginDir, "plugin.json");
        if (!File.Exists(pluginJsonPath))
        {
            FileIoRetryHelper.WriteTextAtomically(
                pluginJsonPath,
                $"{{\n  \"name\": \"{McpConfigurationPaths.AntigravityPluginName}\"\n}}\n");
        }

        string[] targetConfigs =
        {
            Path.Combine(pluginDir, "mcp_config.json"),
            Path.Combine(fullWorkspaceRoot, ".vscode", "mcp.json"),
            Path.Combine(fullWorkspaceRoot, ".cursor", "mcp.json"),
            Path.Combine(fullWorkspaceRoot, ".mcp.json")
        };

        var installedPaths = new List<string>(targetConfigs.Length + 1);
        foreach (string configPath in targetConfigs)
        {
            McpConfigurationWriter.UpdateOrWriteMcpConfig(
                configPath,
                normalizedMcpDir,
                fullProjectRoot,
                rootKey: "mcpServers",
                repositoryRoot: fullWorkspaceRoot);
            installedPaths.Add(McpConfigurationPaths.MakeRelativePath(fullWorkspaceRoot, configPath).Replace('\\', '/'));
        }

        string codexConfigPath = Path.Combine(fullWorkspaceRoot, ".codex", "config.toml");
        McpConfigurationWriter.AppendCodexMcpConfig(codexConfigPath, normalizedMcpDir, fullProjectRoot);
        installedPaths.Add(McpConfigurationPaths.MakeRelativePath(fullWorkspaceRoot, codexConfigPath).Replace('\\', '/'));

        return new McpInstallResult(
            fullWorkspaceRoot,
            fullProjectRoot,
            normalizedMcpDir,
            antigravityServerKey,
            installedPaths);
    }

    public static string FormatSummary(McpInstallResult result)
    {
        var sb = new StringBuilder();
        sb.AppendLine("Installed MCP configuration to:");
        foreach (string path in result.InstalledConfigPaths)
        {
            sb.AppendLine($"• {path}");
        }
        return sb.ToString().TrimEnd();
    }
}
