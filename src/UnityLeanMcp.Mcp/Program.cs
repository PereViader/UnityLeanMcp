using System;
using System.IO;
using System.Linq;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;
using UnityLeanMcp.Mcp;

Console.OutputEncoding = System.Text.Encoding.UTF8;
Console.InputEncoding = System.Text.Encoding.UTF8;

if (args.Contains("--help") || args.Contains("-h"))
{
    Console.WriteLine("UnityLeanMcp MCP Server");
    Console.WriteLine("Exposes Unity Editor control and testing tools via Model Context Protocol (MCP).");
    Console.WriteLine();
    Console.WriteLine("Usage:");
    Console.WriteLine("  UnityLeanMcp.Mcp [options]");
    Console.WriteLine();
    Console.WriteLine("Options:");
    Console.WriteLine("  -p, --project <path>    Required (or set UNITY_LEAN_MCP_PROJECT_ROOT). Path to Unity project root directory.");
    Console.WriteLine("  -h, --help              Show command line help.");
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
