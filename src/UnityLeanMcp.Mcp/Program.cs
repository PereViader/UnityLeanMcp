using System;
using System.IO;
using System.Linq;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;
using UnityLeanMcp.Mcp;
using UnityLeanMcp.Mcp.Installer;

Console.OutputEncoding = System.Text.Encoding.UTF8;
Console.InputEncoding = System.Text.Encoding.UTF8;

if (args.Length > 0 && string.Equals(args[0], "install", StringComparison.OrdinalIgnoreCase))
{
    return Program.RunInstallCommand(args.Skip(1).ToArray());
}

if (args.Contains("--help") || args.Contains("-h"))
{
    Console.WriteLine("UnityLeanMcp MCP Server");
    Console.WriteLine("Exposes Unity Editor control and testing tools via Model Context Protocol (MCP).");
    Console.WriteLine();
    Console.WriteLine("Usage:");
    Console.WriteLine("  UnityLeanMcp.Mcp [options]");
    Console.WriteLine("  UnityLeanMcp.Mcp install [--workspace <path>] [--project <path>]");
    Console.WriteLine();
    Console.WriteLine("Options:");
    Console.WriteLine("  -p, --project <path>    Required (or set UNITY_LEAN_MCP_PROJECT_ROOT). Path to Unity project root directory.");
    Console.WriteLine("  -h, --help              Show command line help.");
    Console.WriteLine();
    Console.WriteLine("Commands:");
    Console.WriteLine("  install                 Generate or update MCP client configs (Antigravity, VS Code, Cursor, Claude Code, Codex).");
    Console.WriteLine("                          Run 'UnityLeanMcp.Mcp install --help' for details.");
    Console.WriteLine();
    Console.WriteLine("Environment variables:");
    Console.WriteLine("  UNITY_LEAN_MCP_PROJECT_ROOT  Required (or pass --project / -p). Path to Unity project root directory.");
    Console.WriteLine("  UNITY_PATH                   Path to Unity Editor executable.");
    Console.WriteLine("  UNITY_EDITOR                 Path to Unity Editor executable.");
    Console.WriteLine("  UNITY_BATCHMODE              Auto-start Unity in headless batchmode (true/1).");
    Console.WriteLine("  UNITY_LEAN_MCP_POLL_INTERVAL_MS  Polling interval backoff cap in milliseconds (default 500).");
    return 0;
}

if (!Program.TryResolveProjectRoot(
        args,
        Environment.GetEnvironmentVariable("UNITY_LEAN_MCP_PROJECT_ROOT"),
        out string? resolvedProjectRoot,
        out string? projectResolutionError))
{
    Console.Error.WriteLine($"[UnityLeanMcp] {projectResolutionError}");
    return 1;
}

var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings { Args = args });

// Direct all console logging to stderr to prevent log pollution on stdout (used by MCP stdio transport)
builder.Logging.AddConsole(o => o.LogToStandardErrorThreshold = LogLevel.Trace);

builder.Services.AddSingleton<IUnityPathResolver>(new UnityPathResolver(resolvedProjectRoot!));
builder.Services.AddSingleton<IUnityExecutableLocator, UnityExecutableLocator>();
builder.Services.AddSingleton<IUnityLogScanner, UnityLogScanner>();
builder.Services.AddSingleton<IUnitySocketTransport, UnitySocketTransport>();
builder.Services.AddSingleton<IUnityProcessManager, UnityProcessManager>();
builder.Services.AddSingleton<IOperationPoller, OperationPoller>();
int defaultPollInterval = 500;
if (int.TryParse(Environment.GetEnvironmentVariable("UNITY_LEAN_MCP_POLL_INTERVAL_MS"), out int envPollInterval) && envPollInterval > 0)
{
    defaultPollInterval = envPollInterval;
}
builder.Services.AddSingleton(new UnityClientOptions(PollIntervalMs: defaultPollInterval));
builder.Services.AddSingleton<IUnityClient, UnityClient>();
builder.Services.AddSingleton<IDiagnosticFormatter, DiagnosticFormatter>();
builder.Services.AddSingleton<UnityToolOutputFormatter>();
builder.Services.AddSingleton<UnityTools>();
builder.Services.AddSingleton<UnityResources>();

builder.Services
    .AddMcpServer()
    .WithRequestFilters(filters =>
    {
        filters.AddCallToolFilter(next => async (request, cancellationToken) =>
        {
            if (request?.Params != null)
            {
                UnityTools.NormalizeToolArguments(request.Params);
            }
            return await next(request!, cancellationToken);
        });
    })

    .WithStdioServerTransport()
    .WithTools<UnityTools>()
    .WithResources<UnityResources>();




var app = builder.Build();
await app.RunAsync();
return 0;

internal partial class Program
{
    internal static int RunInstallCommand(string[] installArgs)
    {
        if (installArgs.Contains("--help") || installArgs.Contains("-h"))
        {
            Console.WriteLine("UnityLeanMcp MCP Configuration Installer");
            Console.WriteLine("Generates or updates MCP client configurations for Antigravity, VS Code, Cursor, Claude Code, and Codex.");
            Console.WriteLine();
            Console.WriteLine("Usage:");
            Console.WriteLine("  UnityLeanMcp.Mcp install [options]");
            Console.WriteLine();
            Console.WriteLine("Options:");
            Console.WriteLine("  -w, --workspace <path>  Optional. Repository or workspace root where MCP configs are written. Defaults to current working directory.");
            Console.WriteLine("  -p, --project <path>    Optional. Unity project root directory (containing Assets and ProjectSettings). Defaults to workspace root.");
            Console.WriteLine("  -h, --help              Show install command help.");
            return 0;
        }

        if (!TryResolveInstallPaths(
                installArgs,
                Directory.GetCurrentDirectory(),
                out string? workspaceRoot,
                out string? projectRoot,
                out string? errorMessage))
        {
            Console.Error.WriteLine($"[UnityLeanMcp] {errorMessage}");
            return 1;
        }

        try
        {
            string mcpDir = McpConfigurationPaths.NormalizeDirectoryPath(AppContext.BaseDirectory);
            McpInstallResult result = McpInstaller.Install(workspaceRoot!, projectRoot!, mcpDir);
            Console.WriteLine(McpInstaller.FormatSummary(result));
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[UnityLeanMcp] Failed to install MCP configurations: {ex.Message}");
            return 1;
        }
    }

    internal static bool TryResolveInstallPaths(
        string[] args,
        string workingDirectory,
        out string? resolvedWorkspaceRoot,
        out string? resolvedProjectRoot,
        out string? errorMessage)
    {
        resolvedWorkspaceRoot = null;
        resolvedProjectRoot = null;
        errorMessage = null;

        string? cliWorkspacePath = null;
        string? cliProjectPath = null;

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (arg == "--workspace" || arg == "-w")
            {
                if (i + 1 >= args.Length || string.IsNullOrWhiteSpace(args[i + 1]))
                {
                    errorMessage = $"Option '{arg}' requires a non-empty workspace root path.";
                    return false;
                }

                cliWorkspacePath = args[++i];
            }
            else if (arg.StartsWith("--workspace=", StringComparison.Ordinal))
            {
                string value = arg.Substring("--workspace=".Length);
                if (string.IsNullOrWhiteSpace(value))
                {
                    errorMessage = "Option '--workspace=' requires a non-empty workspace root path.";
                    return false;
                }

                cliWorkspacePath = value;
            }
            else if (arg.StartsWith("-w=", StringComparison.Ordinal))
            {
                string value = arg.Substring("-w=".Length);
                if (string.IsNullOrWhiteSpace(value))
                {
                    errorMessage = "Option '-w=' requires a non-empty workspace root path.";
                    return false;
                }

                cliWorkspacePath = value;
            }
            else if (arg == "--project" || arg == "-p")
            {
                if (i + 1 >= args.Length || string.IsNullOrWhiteSpace(args[i + 1]))
                {
                    errorMessage = $"Option '{arg}' requires a non-empty Unity project root path.";
                    return false;
                }

                cliProjectPath = args[++i];
            }
            else if (arg.StartsWith("--project=", StringComparison.Ordinal))
            {
                string value = arg.Substring("--project=".Length);
                if (string.IsNullOrWhiteSpace(value))
                {
                    errorMessage = "Option '--project=' requires a non-empty Unity project root path.";
                    return false;
                }

                cliProjectPath = value;
            }
            else if (arg.StartsWith("-p=", StringComparison.Ordinal))
            {
                string value = arg.Substring("-p=".Length);
                if (string.IsNullOrWhiteSpace(value))
                {
                    errorMessage = "Option '-p=' requires a non-empty Unity project root path.";
                    return false;
                }

                cliProjectPath = value;
            }
            else
            {
                errorMessage = $"Unknown option or argument '{arg}'. Run 'UnityLeanMcp.Mcp install --help' for usage.";
                return false;
            }
        }

        string rawWorkspace = cliWorkspacePath ?? workingDirectory;
        string fullWorkspace;
        try
        {
            fullWorkspace = Path.GetFullPath(rawWorkspace.Trim());
        }
        catch (Exception ex)
        {
            errorMessage = $"Invalid workspace root path '{rawWorkspace}': {ex.Message}";
            return false;
        }

        if (!Directory.Exists(fullWorkspace))
        {
            errorMessage = $"Workspace root directory does not exist: '{fullWorkspace}'.";
            return false;
        }

        string rawProject = cliProjectPath ?? fullWorkspace;
        string fullProject;
        try
        {
            fullProject = Path.GetFullPath(rawProject.Trim());
        }
        catch (Exception ex)
        {
            errorMessage = $"Invalid Unity project root path '{rawProject}': {ex.Message}";
            return false;
        }

        if (!Directory.Exists(fullProject))
        {
            errorMessage = $"Unity project root directory does not exist: '{fullProject}'.";
            return false;
        }

        string assetsDir = Path.Combine(fullProject, "Assets");
        string projectSettingsDir = Path.Combine(fullProject, "ProjectSettings");
        if (!Directory.Exists(assetsDir) || !Directory.Exists(projectSettingsDir))
        {
            string hint = cliProjectPath == null
                ? " Pass '--project <path>' if the Unity project is in a subdirectory."
                : string.Empty;
            errorMessage = $"Directory '{fullProject}' is not a valid Unity project root (expected both 'Assets' and 'ProjectSettings' subdirectories).{hint}";
            return false;
        }

        resolvedWorkspaceRoot = fullWorkspace;
        resolvedProjectRoot = fullProject;
        return true;
    }

    internal static bool TryResolveProjectRoot(
        string[] args,
        string? envProjectRoot,
        out string? resolvedProjectRoot,
        out string? errorMessage)
    {
        resolvedProjectRoot = null;
        errorMessage = null;

        bool hasProjectFlag = false;
        string? cliProjectPath = null;

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (arg == "--project" || arg == "-p")
            {
                hasProjectFlag = true;
                if (i + 1 >= args.Length || string.IsNullOrWhiteSpace(args[i + 1]))
                {
                    errorMessage = $"Option '{arg}' requires a non-empty Unity project root path.";
                    return false;
                }

                cliProjectPath = args[++i];
            }
            else if (arg.StartsWith("--project=", StringComparison.Ordinal))
            {
                hasProjectFlag = true;
                string value = arg.Substring("--project=".Length);
                if (string.IsNullOrWhiteSpace(value))
                {
                    errorMessage = "Option '--project=' requires a non-empty Unity project root path.";
                    return false;
                }

                cliProjectPath = value;
            }
            else if (arg.StartsWith("-p=", StringComparison.Ordinal))
            {
                hasProjectFlag = true;
                string value = arg.Substring("-p=".Length);
                if (string.IsNullOrWhiteSpace(value))
                {
                    errorMessage = "Option '-p=' requires a non-empty Unity project root path.";
                    return false;
                }

                cliProjectPath = value;
            }
        }

        string? projectPath = hasProjectFlag ? cliProjectPath : envProjectRoot;
        if (string.IsNullOrWhiteSpace(projectPath))
        {
            errorMessage = "A Unity project root path is required. Pass '--project <path>' (or '-p <path>') or set the 'UNITY_LEAN_MCP_PROJECT_ROOT' environment variable.";
            return false;
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(projectPath.Trim());
        }
        catch (Exception ex)
        {
            errorMessage = $"Invalid Unity project root path '{projectPath}': {ex.Message}";
            return false;
        }

        if (!Directory.Exists(fullPath))
        {
            errorMessage = $"Unity project root directory does not exist: '{fullPath}'.";
            return false;
        }

        string assetsDir = Path.Combine(fullPath, "Assets");
        string projectSettingsDir = Path.Combine(fullPath, "ProjectSettings");
        if (!Directory.Exists(assetsDir) || !Directory.Exists(projectSettingsDir))
        {
            errorMessage = $"Directory '{fullPath}' is not a valid Unity project root (expected both 'Assets' and 'ProjectSettings' subdirectories).";
            return false;
        }

        resolvedProjectRoot = fullPath;
        return true;
    }
}
