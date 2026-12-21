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
    Console.WriteLine("  -p, --project <path>    Path to Unity project root directory.");
    Console.WriteLine("  -h, --help              Show command line help.");
    Console.WriteLine();
    Console.WriteLine("Environment variables:");
    Console.WriteLine("  UNITY_LEAN_MCP_PROJECT_ROOT  Path to Unity project root directory.");
    Console.WriteLine("  UNITY_PATH                   Path to Unity Editor executable.");
    Console.WriteLine("  UNITY_EDITOR                 Path to Unity Editor executable.");
    Console.WriteLine("  UNITY_BATCHMODE              Auto-start Unity in headless batchmode (true/1).");
    Console.WriteLine("  UNITY_LEAN_MCP_POLL_INTERVAL_MS  Polling interval backoff cap in milliseconds (default 500).");
    return 0;
}

string? projectPath = null;
for (int i = 0; i < args.Length; i++)
{
    if ((args[i] == "--project" || args[i] == "-p") && i + 1 < args.Length)
    {
        projectPath = args[++i];
    }
}

if (string.IsNullOrWhiteSpace(projectPath))
{
    projectPath = Environment.GetEnvironmentVariable("UNITY_LEAN_MCP_PROJECT_ROOT");
}

if (string.IsNullOrWhiteSpace(projectPath))
{
    projectPath = Program.ResolveProjectRoot();
}

string resolvedProjectRoot = Path.GetFullPath(projectPath);

var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings { Args = args });

// Direct all console logging to stderr to prevent log pollution on stdout (used by MCP stdio transport)
builder.Logging.AddConsole(o => o.LogToStandardErrorThreshold = LogLevel.Trace);

builder.Services.AddSingleton<IUnityPathResolver>(new UnityPathResolver(resolvedProjectRoot));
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
    internal static string ResolveProjectRoot(string? currentDirectory = null, string? baseDirectory = null)
    {
        string current = string.IsNullOrWhiteSpace(currentDirectory)
            ? Directory.GetCurrentDirectory()
            : currentDirectory;

        if (TryFindUnityProjectRoot(current, out string? currentProjectRoot))
        {
            return currentProjectRoot!;
        }

        string fallbackBase = string.IsNullOrWhiteSpace(baseDirectory)
            ? AppContext.BaseDirectory
            : baseDirectory;

        if (TryFindUnityProjectRoot(fallbackBase, out string? baseProjectRoot))
        {
            return baseProjectRoot!;
        }

        return current;
    }

    private static bool TryFindUnityProjectRoot(string startDirectory, out string? projectRoot)
    {
        projectRoot = null;
        if (string.IsNullOrWhiteSpace(startDirectory))
        {
            return false;
        }

        var dir = new DirectoryInfo(startDirectory);
        while (dir != null)
        {
            if (Directory.Exists(Path.Combine(dir.FullName, "Assets")) &&
                Directory.Exists(Path.Combine(dir.FullName, "ProjectSettings")))
            {
                projectRoot = dir.FullName;
                return true;
            }

            string candidate = Path.Combine(dir.FullName, "src", "UnityLeanMcp.Unity3d");
            if (Directory.Exists(Path.Combine(candidate, "Assets")) &&
                Directory.Exists(Path.Combine(candidate, "ProjectSettings")))
            {
                projectRoot = candidate;
                return true;
            }

            dir = dir.Parent;
        }

        return false;
    }
}
