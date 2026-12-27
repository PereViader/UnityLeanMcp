using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using UnityEditor;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace UnityLeanMcp
{
    public static class UnityLeanMcpInstaller
    {
        [MenuItem("Tools/UnityLeanMcp/Install MCP Configurations")]
        private static void InstallFromMenu()
        {
            Install(true);
        }

        public static bool Install(bool showDialog)
        {
            try
            {
                string packagePath = FindPackagePath();
                if (string.IsNullOrEmpty(packagePath))
                {
                    ReportError("Could not find package information for assembly. Installation aborted.", showDialog);
                    return false;
                }

                string dllPath = FindMcpDllPath(packagePath);
                if (string.IsNullOrEmpty(dllPath) || !File.Exists(dllPath))
                {
                    ReportError(
                        $"UnityLeanMcp.Mcp.dll was not found at '{dllPath}'. Ensure the MCP server binary is built or published.",
                        showDialog);
                    return false;
                }

                string assetsPath = Application.dataPath;
                string projectRoot = Path.GetFullPath(Path.Combine(assetsPath, ".."));
                string workspaceRoot = FindRepositoryRoot(projectRoot);

                string arguments = string.Join(
                    " ",
                    QuoteArgument(dllPath),
                    "install",
                    "--workspace",
                    QuoteArgument(workspaceRoot),
                    "--project",
                    QuoteArgument(projectRoot));

                if (!TryRunDotNet(arguments, workspaceRoot, out int exitCode, out string stdout, out string stderr, out string startError))
                {
                    ReportError($"Failed to run dotnet installer: {startError}", showDialog);
                    return false;
                }

                if (exitCode != 0)
                {
                    string details = !string.IsNullOrWhiteSpace(stderr)
                        ? stderr.Trim()
                        : !string.IsNullOrWhiteSpace(stdout)
                            ? stdout.Trim()
                            : $"dotnet exited with code {exitCode}.";
                    ReportError($"Failed to install MCP configurations:\n{details}", showDialog);
                    return false;
                }

                string summary = string.IsNullOrWhiteSpace(stdout)
                    ? "Installed MCP configurations."
                    : stdout.Trim();
                Debug.Log($"[UnityLeanMcp] {summary}");
                if (showDialog && !Application.isBatchMode)
                {
                    EditorUtility.DisplayDialog("UnityLeanMcp Success", summary, "OK");
                }
                return true;
            }
            catch (Exception ex)
            {
                Debug.LogError($"[UnityLeanMcp] Failed to install MCP configurations: {ex.Message}");
                Debug.LogException(ex);
                if (showDialog && !Application.isBatchMode)
                {
                    EditorUtility.DisplayDialog("UnityLeanMcp Error", $"Failed to install MCP configurations:\n{ex.Message}", "OK");
                }
                return false;
            }
        }

        public static string FindPackagePath()
        {
            // 1. Try PackageManager PackageInfo for the assembly (resolves absolute path regardless of location)
            try
            {
                var packageInfo = UnityEditor.PackageManager.PackageInfo.FindForAssembly(typeof(UnityLeanMcpInstaller).Assembly);
                if (packageInfo != null && !string.IsNullOrWhiteSpace(packageInfo.resolvedPath))
                {
                    return Path.GetFullPath(packageInfo.resolvedPath);
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[UnityLeanMcp] PackageInfo.FindForAssembly failed: {ex.Message}");
            }

            // 2. Try locating via MonoScript asset (handles cases where assembly is not recognized as package)
            try
            {
                string[] guids = AssetDatabase.FindAssets("UnityLeanMcpInstaller t:MonoScript");
                if (guids == null || guids.Length == 0)
                {
                    guids = AssetDatabase.FindAssets("UnityLeanMcpInstaller");
                }

                if (guids != null)
                {
                    foreach (string guid in guids)
                    {
                        string assetPath = AssetDatabase.GUIDToAssetPath(guid);
                        if (!string.IsNullOrEmpty(assetPath) && assetPath.EndsWith("UnityLeanMcpInstaller.cs", StringComparison.OrdinalIgnoreCase))
                        {
                            string fullPath = Path.GetFullPath(assetPath);
                            var dir = new DirectoryInfo(Path.GetDirectoryName(fullPath));
                            while (dir != null)
                            {
                                if (Directory.Exists(Path.Combine(dir.FullName, "MCP~")) ||
                                    Directory.Exists(Path.Combine(dir.FullName, "mcp~")) ||
                                    File.Exists(Path.Combine(dir.FullName, "package.json")))
                                {
                                    return dir.FullName;
                                }
                                dir = dir.Parent;
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[UnityLeanMcp] AssetDatabase search for package path failed: {ex.Message}");
            }

            // 3. Fallback: probe standard embedded package location relative to Assets
            string projectRoot = Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
            string standardEmbedded = Path.Combine(projectRoot, "Packages", "com.pereviader.unityleanmcp");
            if (Directory.Exists(standardEmbedded))
            {
                return standardEmbedded;
            }

            // 4. Fallback: probe Library/PackageCache
            string packageCache = Path.Combine(projectRoot, "Library", "PackageCache");
            if (Directory.Exists(packageCache))
            {
                string[] matches = Directory.GetDirectories(packageCache, "com.pereviader.unityleanmcp*");
                if (matches != null && matches.Length > 0)
                {
                    return Path.GetFullPath(matches[0]);
                }
            }

            return null;
        }

        internal static string FindMcpDllPath(string packagePath)
        {
            string fullPackagePath = Path.GetFullPath(packagePath);
            string upperDir = Path.Combine(fullPackagePath, "MCP~");
            if (Directory.Exists(upperDir))
            {
                return Path.Combine(upperDir, "UnityLeanMcp.Mcp.dll");
            }

            string lowerDir = Path.Combine(fullPackagePath, "mcp~");
            if (Directory.Exists(lowerDir))
            {
                return Path.Combine(lowerDir, "UnityLeanMcp.Mcp.dll");
            }

            return Path.Combine(upperDir, "UnityLeanMcp.Mcp.dll");
        }

        internal static string FindRepositoryRoot(string projectRoot)
        {
            var dir = new DirectoryInfo(projectRoot);
            while (dir != null)
            {
                string gitPath = Path.Combine(dir.FullName, ".git");
                if (Directory.Exists(gitPath) || File.Exists(gitPath))
                {
                    return dir.FullName;
                }
                dir = dir.Parent;
            }

            return Path.GetFullPath(projectRoot);
        }

        private static bool TryRunDotNet(
            string arguments,
            string workingDirectory,
            out int exitCode,
            out string stdout,
            out string stderr,
            out string startError)
        {
            exitCode = -1;
            stdout = string.Empty;
            stderr = string.Empty;
            startError = string.Empty;

            foreach (string candidate in GetDotNetCandidates())
            {
                var startInfo = new ProcessStartInfo
                {
                    FileName = candidate,
                    Arguments = arguments,
                    WorkingDirectory = workingDirectory,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8,
                    StandardErrorEncoding = Encoding.UTF8
                };

                try
                {
                    using (var process = new Process { StartInfo = startInfo })
                    {
                        var stdoutBuilder = new StringBuilder();
                        var stderrBuilder = new StringBuilder();
                        process.OutputDataReceived += (_, e) =>
                        {
                            if (e.Data != null)
                            {
                                lock (stdoutBuilder)
                                {
                                    stdoutBuilder.AppendLine(e.Data);
                                }
                            }
                        };
                        process.ErrorDataReceived += (_, e) =>
                        {
                            if (e.Data != null)
                            {
                                lock (stderrBuilder)
                                {
                                    stderrBuilder.AppendLine(e.Data);
                                }
                            }
                        };

                        if (!process.Start())
                        {
                            startError = $"Could not start '{candidate}'.";
                            continue;
                        }

                        process.BeginOutputReadLine();
                        process.BeginErrorReadLine();
                        process.WaitForExit();

                        exitCode = process.ExitCode;
                        stdout = stdoutBuilder.ToString();
                        stderr = stderrBuilder.ToString();
                        return true;
                    }
                }
                catch (Win32Exception ex)
                {
                    startError = $"Could not launch '{candidate}': {ex.Message}";
                }
            }

            if (string.IsNullOrEmpty(startError))
            {
                startError = "Could not locate a 'dotnet' executable on PATH or standard install locations.";
            }
            return false;
        }

        private static IEnumerable<string> GetDotNetCandidates()
        {
            yield return "dotnet";

            string exeName = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "dotnet.exe" : "dotnet";
            var seen = new HashSet<string>(
                RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

            string dotnetRoot = Environment.GetEnvironmentVariable("DOTNET_ROOT");
            if (!string.IsNullOrWhiteSpace(dotnetRoot))
            {
                string rootCandidate = Path.Combine(dotnetRoot.Trim(), exeName);
                if (File.Exists(rootCandidate) && seen.Add(rootCandidate))
                {
                    yield return rootCandidate;
                }
            }

            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                string[] unixCandidates =
                {
                    "/usr/local/share/dotnet/dotnet",
                    "/usr/share/dotnet/dotnet",
                    "/opt/homebrew/bin/dotnet",
                    string.IsNullOrEmpty(home) ? null : Path.Combine(home, ".dotnet", "dotnet")
                };

                foreach (string candidate in unixCandidates)
                {
                    if (!string.IsNullOrEmpty(candidate) && File.Exists(candidate) && seen.Add(candidate))
                    {
                        yield return candidate;
                    }
                }
            }
        }

        private static string QuoteArgument(string value)
        {
            if (string.IsNullOrEmpty(value))
            {
                return "\"\"";
            }

            var sb = new StringBuilder(value.Length + 2);
            sb.Append('"');
            int backslashes = 0;
            for (int i = 0; i < value.Length; i++)
            {
                char c = value[i];
                if (c == '\\')
                {
                    backslashes++;
                }
                else if (c == '"')
                {
                    sb.Append('\\', backslashes * 2 + 1);
                    sb.Append('"');
                    backslashes = 0;
                }
                else
                {
                    if (backslashes > 0)
                    {
                        sb.Append('\\', backslashes);
                        backslashes = 0;
                    }
                    sb.Append(c);
                }
            }

            if (backslashes > 0)
            {
                sb.Append('\\', backslashes * 2);
            }

            sb.Append('"');
            return sb.ToString();
        }

        private static void ReportError(string message, bool showDialog)
        {
            Debug.LogError($"[UnityLeanMcp] {message}");
            if (showDialog && !Application.isBatchMode)
            {
                EditorUtility.DisplayDialog("UnityLeanMcp Error", message, "OK");
            }
        }
    }
}
