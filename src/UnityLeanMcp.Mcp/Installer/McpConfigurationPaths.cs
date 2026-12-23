using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace UnityLeanMcp.Mcp.Installer;

/// <summary>
/// Resolves MCP server, Antigravity server key, and Unity project paths relative to a workspace when possible.
/// </summary>
public static class McpConfigurationPaths
{
    public const string DefaultServerKey = "unity-lean-mcp";
    public const string AntigravityPluginName = "unity-lean-mcp";

    public static string? FindMcpDirectory(string? packagePath)
    {
        if (string.IsNullOrWhiteSpace(packagePath))
        {
            return null;
        }

        string fullPackagePath = Path.GetFullPath(packagePath);

        // Check standard uppercase MCP~
        string mcpDir = Path.Combine(fullPackagePath, "MCP~");
        if (Directory.Exists(mcpDir))
        {
            return NormalizeDirectoryPath(mcpDir);
        }

        // Check lowercase mcp~ (case-sensitive Linux filesystem support)
        string lowerMcpDir = Path.Combine(fullPackagePath, "mcp~");
        if (Directory.Exists(lowerMcpDir))
        {
            return NormalizeDirectoryPath(lowerMcpDir);
        }

        return NormalizeDirectoryPath(mcpDir);
    }

    public static string NormalizeDirectoryPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return string.Empty;
        }

        string normalized = Path.GetFullPath(path).Replace('\\', '/');
        if (!normalized.EndsWith("/", StringComparison.Ordinal))
        {
            normalized += "/";
        }
        return normalized;
    }

    public static bool IsAntigravityConfigPath(string? configPath)
    {
        if (string.IsNullOrWhiteSpace(configPath))
        {
            return false;
        }

        string normalized = configPath.Replace('\\', '/');
        return normalized.Equals(".agents/plugins/unity-lean-mcp/mcp_config.json", StringComparison.OrdinalIgnoreCase) ||
            normalized.EndsWith("/.agents/plugins/unity-lean-mcp/mcp_config.json", StringComparison.OrdinalIgnoreCase);
    }

    public static string GetAntigravityServerKey(string projectRoot)
    {
        if (string.IsNullOrWhiteSpace(projectRoot))
        {
            throw new ArgumentException("Project root cannot be null or empty.", nameof(projectRoot));
        }

        string canonical = CanonicalizeProjectRootForHash(projectRoot);
        byte[] hashBytes = SHA256.HashData(Encoding.UTF8.GetBytes(canonical));
        return Convert.ToHexString(hashBytes, 0, 4).ToLowerInvariant();
    }

    internal static string CanonicalizeProjectRootForHash(string projectRoot)
    {
        string resolved = RealPathResolver.Normalize(projectRoot);
        string formatted = FormatProjectRootPath(resolved);
        return RealPathResolver.PathComparison == StringComparison.OrdinalIgnoreCase
            ? formatted.ToLowerInvariant()
            : formatted;
    }

    public static bool TryGetWorkspaceRootVariable(string? configPath, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out string? variable)
    {
        variable = null;
        if (string.IsNullOrWhiteSpace(configPath))
        {
            return false;
        }

        string normalized = configPath.Replace('\\', '/');
        if (normalized.Equals(".vscode/mcp.json", StringComparison.OrdinalIgnoreCase) ||
            normalized.EndsWith("/.vscode/mcp.json", StringComparison.OrdinalIgnoreCase))
        {
            variable = "${workspaceFolder}";
            return true;
        }

        if (normalized.Equals(".mcp.json", StringComparison.OrdinalIgnoreCase) ||
            normalized.EndsWith("/.mcp.json", StringComparison.OrdinalIgnoreCase))
        {
            variable = "${CLAUDE_PROJECT_DIR:-.}";
            return true;
        }

        if (IsAntigravityConfigPath(normalized))
        {
            variable = "${PLUGIN_ROOT}/../../..";
            return true;
        }

        return false;
    }

    public static bool UsesDllPathArgument(string? configPath)
    {
        if (string.IsNullOrWhiteSpace(configPath))
        {
            return false;
        }

        string normalized = configPath.Replace('\\', '/');
        return normalized.Equals(".mcp.json", StringComparison.OrdinalIgnoreCase) ||
            normalized.EndsWith("/.mcp.json", StringComparison.OrdinalIgnoreCase) ||
            IsAntigravityConfigPath(normalized);
    }

    public static bool TryGetWorkspaceRelativeMcpPath(
        string? repositoryRoot,
        string? mcpDirectory,
        string? configPath,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out string? workspaceRelativePath)
    {
        workspaceRelativePath = null;
        if (string.IsNullOrWhiteSpace(repositoryRoot) ||
            string.IsNullOrWhiteSpace(mcpDirectory) ||
            string.IsNullOrWhiteSpace(configPath))
        {
            return false;
        }

        if (!TryGetWorkspaceRootVariable(configPath, out string? variable) || variable == null)
        {
            return false;
        }

        if (!TryGetRepositoryRelativePath(repositoryRoot, mcpDirectory, out string? relativeMcpDir) || relativeMcpDir == null)
        {
            return false;
        }

        string formattedRelative = relativeMcpDir.Trim('/');
        if (string.IsNullOrEmpty(formattedRelative) || formattedRelative == ".")
        {
            workspaceRelativePath = variable;
        }
        else
        {
            workspaceRelativePath = $"{variable}/{formattedRelative}";
        }

        if (mcpDirectory.Replace('\\', '/').EndsWith("/", StringComparison.Ordinal))
        {
            workspaceRelativePath += "/";
        }

        return true;
    }

    public static bool TryGetWorkspaceRelativeProjectPath(
        string? repositoryRoot,
        string? projectRoot,
        string? configPath,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out string? workspaceRelativePath)
    {
        workspaceRelativePath = null;
        if (string.IsNullOrWhiteSpace(repositoryRoot) ||
            string.IsNullOrWhiteSpace(projectRoot) ||
            string.IsNullOrWhiteSpace(configPath))
        {
            return false;
        }

        if (!TryGetWorkspaceRootVariable(configPath, out string? variable) || variable == null)
        {
            return false;
        }

        if (!TryGetRepositoryRelativePath(repositoryRoot, projectRoot, out string? relativeProjectDir) || relativeProjectDir == null)
        {
            return false;
        }

        string formattedRelative = relativeProjectDir.Trim('/');
        workspaceRelativePath = string.IsNullOrEmpty(formattedRelative) || formattedRelative == "."
            ? variable
            : $"{variable}/{formattedRelative}";

        return true;
    }

    public static string FormatProjectRootPath(string? projectRoot)
    {
        if (string.IsNullOrWhiteSpace(projectRoot))
        {
            return string.Empty;
        }

        string normalized = projectRoot.Trim().Replace('\\', '/');
        while (normalized.Length > 1 && normalized.EndsWith("/", StringComparison.Ordinal))
        {
            if (normalized.Length == 3 && char.IsLetter(normalized[0]) && normalized[1] == ':')
            {
                break;
            }

            normalized = normalized.Substring(0, normalized.Length - 1);
        }

        return normalized;
    }

    public static bool TryGetRepositoryRelativePath(string? repositoryRoot, string? targetPath, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out string? relativePath)
    {
        relativePath = null;
        if (string.IsNullOrWhiteSpace(repositoryRoot) || string.IsNullOrWhiteSpace(targetPath))
        {
            return false;
        }

        try
        {
            string fullRepositoryRoot = Path.GetFullPath(repositoryRoot);
            string fullTargetPath = Path.GetFullPath(targetPath);
            string candidate = PathsEqual(fullRepositoryRoot, fullTargetPath)
                ? "."
                : MakeRelativePath(fullRepositoryRoot, fullTargetPath).Replace('\\', '/');

            if (string.IsNullOrWhiteSpace(candidate) ||
                IsAbsolutePath(candidate) ||
                candidate == ".." ||
                candidate.StartsWith("../", StringComparison.Ordinal))
            {
                return false;
            }

            relativePath = candidate;
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static bool PathsEqual(string left, string right) => RealPathResolver.PathsEqual(left, right);

    internal static StringComparison GetPathComparison() => RealPathResolver.PathComparison;

    internal static StringComparison GetPathComparison(Func<OSPlatform, bool>? isOSPlatform)
    {
        return isOSPlatform != null && isOSPlatform(OSPlatform.Windows)
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
    }

    private static bool IsAbsolutePath(string path)
    {
        return Path.IsPathRooted(path) ||
            path.StartsWith("//", StringComparison.Ordinal) ||
            path.StartsWith("\\\\", StringComparison.Ordinal) ||
            (path.Length >= 3 && char.IsLetter(path[0]) && path[1] == ':' && (path[2] == '/' || path[2] == '\\'));
    }

    internal static string MakeRelativePath(string fromPath, string toPath)
    {
        string fullFrom = Path.GetFullPath(fromPath);
        string fullTo = Path.GetFullPath(toPath);
        StringComparison comparison = GetPathComparison();

        string fromRoot = Path.GetPathRoot(fullFrom) ?? string.Empty;
        string toRoot = Path.GetPathRoot(fullTo) ?? string.Empty;
        if (!string.Equals(
                fromRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                toRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                comparison))
        {
            return fullTo.Replace('\\', '/');
        }

        char[] separators = { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar };
        string[] fromSegments = fullFrom.Substring(fromRoot.Length).Split(separators, StringSplitOptions.RemoveEmptyEntries);
        string[] toSegments = fullTo.Substring(toRoot.Length).Split(separators, StringSplitOptions.RemoveEmptyEntries);

        int minLength = Math.Min(fromSegments.Length, toSegments.Length);
        int commonCount = 0;
        while (commonCount < minLength &&
               string.Equals(fromSegments[commonCount], toSegments[commonCount], comparison))
        {
            commonCount++;
        }

        var relativeSegments = new List<string>();
        for (int i = commonCount; i < fromSegments.Length; i++)
        {
            relativeSegments.Add("..");
        }

        for (int i = commonCount; i < toSegments.Length; i++)
        {
            relativeSegments.Add(toSegments[i]);
        }

        return relativeSegments.Count == 0
            ? "."
            : string.Join("/", relativeSegments);
    }
}
