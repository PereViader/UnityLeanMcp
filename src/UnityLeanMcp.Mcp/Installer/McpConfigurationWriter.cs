using System;
using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace UnityLeanMcp.Mcp.Installer;

internal static class McpConfigurationWriter
{
    private static readonly UTF8Encoding s_Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private static readonly JsonSerializerOptions s_SerializerOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static readonly JsonDocumentOptions s_ParseDocumentOptions = new()
    {
        AllowTrailingCommas = false,
        CommentHandling = JsonCommentHandling.Disallow
    };

    public static string FindRepositoryRoot(string startPath)
    {
        var dir = new DirectoryInfo(startPath);
        while (dir != null)
        {
            string gitDir = Path.Combine(dir.FullName, ".git");
            if (Directory.Exists(gitDir) || File.Exists(gitDir))
            {
                return dir.FullName;
            }
            dir = dir.Parent;
        }

        string fullStart = Path.GetFullPath(startPath);
        if (Directory.Exists(Path.Combine(fullStart, "Assets")))
        {
            return fullStart;
        }

        return Path.GetFullPath(Path.Combine(fullStart, ".."));
    }

    public static void UpdateOrWriteMcpConfig(
        string configPath,
        string mcpDir,
        string projectRoot,
        string rootKey = "mcpServers",
        string? repositoryRoot = null,
        string? serverKey = null)
    {
        if (string.IsNullOrWhiteSpace(projectRoot))
        {
            throw new ArgumentException("Project root cannot be null or empty.", nameof(projectRoot));
        }

        string normalizedPath = configPath.Replace('\\', '/');
        if (normalizedPath.EndsWith("/.vscode/mcp.json", StringComparison.OrdinalIgnoreCase) ||
            normalizedPath.Equals(".vscode/mcp.json", StringComparison.OrdinalIgnoreCase))
        {
            rootKey = "servers";
        }

        bool isAntigravity = McpConfigurationPaths.IsAntigravityConfigPath(normalizedPath);
        string effectiveServerKey = !string.IsNullOrWhiteSpace(serverKey)
            ? serverKey
            : isAntigravity
                ? McpConfigurationPaths.GetAntigravityServerKey(projectRoot)
                : McpConfigurationPaths.DefaultServerKey;

        string? existing = File.Exists(configPath) ? File.ReadAllText(configPath, Encoding.UTF8) : null;
        JsonObject document;
        if (string.IsNullOrWhiteSpace(existing))
        {
            document = new JsonObject();
        }
        else
        {
            JsonNode? parsed = JsonNode.Parse(existing, new JsonNodeOptions(), s_ParseDocumentOptions);
            if (parsed is not JsonObject parsedObject)
            {
                throw new FormatException("The MCP configuration root must be a JSON object.");
            }
            document = parsedObject;
        }

        JsonObject servers;
        if (document.TryGetPropertyValue(rootKey, out JsonNode? serversNode))
        {
            if (serversNode is not JsonObject existingServers)
            {
                throw new FormatException("The MCP server section must be a JSON object.");
            }
            servers = existingServers;
        }
        else
        {
            servers = new JsonObject();
            document[rootKey] = servers;
        }

        if (isAntigravity &&
            !string.Equals(effectiveServerKey, McpConfigurationPaths.DefaultServerKey, StringComparison.Ordinal))
        {
            servers.Remove(McpConfigurationPaths.DefaultServerKey);
        }

        string resolvedMcpDir = mcpDir.Replace('\\', '/').TrimEnd('/') + "/";
        if (McpConfigurationPaths.TryGetWorkspaceRelativeMcpPath(repositoryRoot, resolvedMcpDir, configPath, out string? relative) &&
            relative != null)
        {
            resolvedMcpDir = relative;
        }

        string resolvedProjectRoot = McpConfigurationPaths.FormatProjectRootPath(projectRoot);
        if (McpConfigurationPaths.TryGetWorkspaceRelativeProjectPath(repositoryRoot, resolvedProjectRoot, configPath, out string? relativeProject) &&
            relativeProject != null)
        {
            resolvedProjectRoot = relativeProject;
        }

        JsonObject serverEntry;
        if (McpConfigurationPaths.UsesDllPathArgument(configPath))
        {
            serverEntry = new JsonObject
            {
                ["command"] = "dotnet",
                ["args"] = new JsonArray(resolvedMcpDir + "UnityLeanMcp.Mcp.dll", "--project", resolvedProjectRoot)
            };
        }
        else
        {
            serverEntry = new JsonObject
            {
                ["command"] = "dotnet",
                ["args"] = new JsonArray("UnityLeanMcp.Mcp.dll", "--project", resolvedProjectRoot),
                ["cwd"] = resolvedMcpDir
            };
        }

        servers[effectiveServerKey] = serverEntry;
        WriteAtomic(configPath, document.ToJsonString(s_SerializerOptions));
    }

    internal static void WriteAtomic(string path, string content)
    {
        string fullPath = Path.GetFullPath(path);
        string? directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        string tempPath = Path.Combine(
            directory ?? string.Empty,
            $"{Path.GetFileName(fullPath)}.{Guid.NewGuid():N}.tmp");

        try
        {
            File.WriteAllText(tempPath, content, s_Utf8NoBom);
            File.Move(tempPath, fullPath, overwrite: true);
        }
        catch
        {
            try
            {
                if (File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }
            }
            catch
            {
            }
            throw;
        }
    }

    public static void AppendCodexMcpConfig(string configPath, string mcpDir, string projectRoot)
    {
        if (string.IsNullOrWhiteSpace(projectRoot))
        {
            throw new ArgumentException("Project root cannot be null or empty.", nameof(projectRoot));
        }

        string formattedMcpDir = mcpDir.Replace('\\', '/');
        if (!formattedMcpDir.EndsWith("/", StringComparison.Ordinal))
        {
            formattedMcpDir += "/";
        }
        formattedMcpDir = EscapeTomlBasicString(formattedMcpDir);

        string formattedProjectRoot = EscapeTomlBasicString(McpConfigurationPaths.FormatProjectRootPath(projectRoot));

        string codexTomlSnippet =
            "[mcp_servers.unity-lean-mcp]\n" +
            "command = \"dotnet\"\n" +
            $"args = [\"UnityLeanMcp.Mcp.dll\", \"--project\", \"{formattedProjectRoot}\"]\n" +
            $"cwd = \"{formattedMcpDir}\"\n" +
            "tool_timeout_sec = 1800\n";

        if (!File.Exists(configPath))
        {
            WriteAtomic(configPath, codexTomlSnippet);
            return;
        }

        string existing = File.ReadAllText(configPath, Encoding.UTF8);
        if (string.IsNullOrWhiteSpace(existing))
        {
            WriteAtomic(configPath, codexTomlSnippet);
            return;
        }

        var headerMatch = Regex.Match(
            existing,
            @"(?m)^[ \t]*\[mcp_servers\.unity-lean-mcp\][ \t]*(#.*)?(\r?\n|$)");

        if (headerMatch.Success)
        {
            int afterHeaderIndex = headerMatch.Index + headerMatch.Length;
            int nextSectionIndex = -1;
            var nextMatch = Regex.Match(
                existing.Substring(afterHeaderIndex),
                @"(?m)^[ \t]*\[");
            if (nextMatch.Success)
            {
                nextSectionIndex = afterHeaderIndex + nextMatch.Index;
            }

            string before = existing.Substring(0, headerMatch.Index);
            string after = nextSectionIndex != -1 ? existing.Substring(nextSectionIndex) : string.Empty;

            var sbReplace = new StringBuilder();
            sbReplace.Append(before);
            sbReplace.Append(codexTomlSnippet);
            if (!string.IsNullOrEmpty(after))
            {
                if (!sbReplace.ToString().EndsWith("\n\n", StringComparison.Ordinal))
                {
                    sbReplace.Append('\n');
                }
                sbReplace.Append(after.TrimStart('\r', '\n'));
            }

            string newText = sbReplace.ToString();
            if (newText != existing)
            {
                WriteAtomic(configPath, newText);
            }
            return;
        }

        var sb = new StringBuilder();
        sb.Append(existing);
        if (!existing.EndsWith("\n", StringComparison.Ordinal))
        {
            sb.Append('\n');
        }
        sb.Append('\n');
        sb.Append(codexTomlSnippet);
        WriteAtomic(configPath, sb.ToString());
    }

    private static string EscapeTomlBasicString(string value)
    {
        var sb = new StringBuilder(value.Length);
        foreach (char c in value)
        {
            switch (c)
            {
                case '\\':
                    sb.Append("\\\\");
                    break;
                case '"':
                    sb.Append("\\\"");
                    break;
                case '\b':
                    sb.Append("\\b");
                    break;
                case '\t':
                    sb.Append("\\t");
                    break;
                case '\n':
                    sb.Append("\\n");
                    break;
                case '\f':
                    sb.Append("\\f");
                    break;
                case '\r':
                    sb.Append("\\r");
                    break;
                default:
                    if (c < 0x20 || c == 0x7F)
                    {
                        sb.Append("\\u");
                        sb.Append(((int)c).ToString("X4"));
                    }
                    else
                    {
                        sb.Append(c);
                    }
                    break;
            }
        }
        return sb.ToString();
    }
}
