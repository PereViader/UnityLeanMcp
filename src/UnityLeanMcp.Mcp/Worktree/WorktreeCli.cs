using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace UnityLeanMcp.Mcp.Worktree;

internal static class WorktreeCli
{
    internal static async Task<int> RunAsync(string[] worktreeArgs)
    {
        if (worktreeArgs.Length == 0)
        {
            WriteWorktreeHelp(Console.Error);
            return 1;
        }

        string subcommand = worktreeArgs[0];
        if (IsHelpFlag(subcommand))
        {
            WriteWorktreeHelp(Console.Out);
            return 0;
        }

        string[] subArgs = worktreeArgs.Skip(1).ToArray();
        string workingDirectory = Directory.GetCurrentDirectory();

        if (string.Equals(subcommand, "hydrate", StringComparison.OrdinalIgnoreCase))
        {
            if (subArgs.Contains("--help") || subArgs.Contains("-h"))
            {
                WriteHydrateHelp(Console.Out);
                return 0;
            }

            if (!TryParseHydrateArgs(subArgs, workingDirectory, out WorktreeHydrateOptions? options, out string? errorMessage))
            {
                Console.Error.WriteLine($"[UnityLeanMcp] {errorMessage}");
                return 1;
            }

            return await ExecuteWithCancellationAsync(
                async ct =>
                {
                    var manager = new UnityWorktreeManager();
                    WorktreeOperationResult result = await manager.HydrateAsync(options!, ct).ConfigureAwait(false);
                    Console.WriteLine(UnityWorktreeManager.FormatSummary(result));
                }).ConfigureAwait(false);
        }

        Console.Error.WriteLine($"[UnityLeanMcp] Unknown worktree subcommand '{subcommand}'. Run 'UnityLeanMcp.Mcp worktree --help' for usage.");
        return 1;
    }

    internal static bool TryParseHydrateArgs(
        string[] args,
        string workingDirectory,
        out WorktreeHydrateOptions? options,
        out string? errorMessage)
    {
        options = null;
        errorMessage = null;

        string? targetOption = null;
        string? sourcePath = null;
        string? projectPath = null;
        bool force = false;
        bool skipLfs = false;
        var positionals = new List<string>();
        bool endOfOptions = false;

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (endOfOptions)
            {
                positionals.Add(arg);
                continue;
            }

            if (arg == "--")
            {
                endOfOptions = true;
                continue;
            }

            if (arg == "--force")
            {
                force = true;
                continue;
            }

            if (arg == "--skip-lfs")
            {
                skipLfs = true;
                continue;
            }

            if (!Program.TryParseOptionValue(args, ref i, "--target", "-t", "target worktree path", out bool matchedTarget, out string? targetValue, out errorMessage))
            {
                return false;
            }
            if (matchedTarget)
            {
                targetOption = targetValue;
                continue;
            }

            if (!Program.TryParseOptionValue(args, ref i, "--source", "-s", "source checkout path", out bool matchedSource, out string? sourceValue, out errorMessage))
            {
                return false;
            }
            if (matchedSource)
            {
                sourcePath = sourceValue;
                continue;
            }

            if (!Program.TryParseOptionValue(args, ref i, "--project", "-p", "Unity project path", out bool matchedProject, out string? projectValue, out errorMessage))
            {
                return false;
            }
            if (matchedProject)
            {
                projectPath = projectValue;
                continue;
            }

            if (arg.StartsWith("-", StringComparison.Ordinal))
            {
                errorMessage = $"Unknown option '{arg}'. Run 'UnityLeanMcp.Mcp worktree hydrate --help' for usage.";
                return false;
            }

            positionals.Add(arg);
        }

        if (positionals.Count > 1)
        {
            errorMessage = $"Unexpected argument '{positionals[1]}'. Run 'UnityLeanMcp.Mcp worktree hydrate --help' for usage.";
            return false;
        }

        if (positionals.Count == 1 && targetOption != null)
        {
            errorMessage = "Specify the target worktree either as a positional <target> argument or with '--target', not both.";
            return false;
        }

        string? resolvedTarget = targetOption ?? (positionals.Count == 1 ? positionals[0] : null);
        if (resolvedTarget != null && string.IsNullOrWhiteSpace(resolvedTarget))
        {
            errorMessage = "Target worktree path cannot be empty.";
            return false;
        }

        options = new WorktreeHydrateOptions(
            TargetPath: resolvedTarget,
            SourcePath: sourcePath,
            ProjectPath: projectPath,
            Force: force,
            SkipLfs: skipLfs,
            WorkingDirectory: workingDirectory);
        return true;
    }

    private static async Task<int> ExecuteWithCancellationAsync(Func<CancellationToken, Task> action)
    {
        using var cts = new CancellationTokenSource();
        ConsoleCancelEventHandler cancelHandler = (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
        };

        Console.CancelKeyPress += cancelHandler;
        try
        {
            await action(cts.Token).ConfigureAwait(false);
            return 0;
        }
        catch (OperationCanceledException)
        {
            Console.Error.WriteLine("[UnityLeanMcp] Worktree operation canceled.");
            return 130;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[UnityLeanMcp] {ex.Message}");
            return 1;
        }
        finally
        {
            Console.CancelKeyPress -= cancelHandler;
        }
    }

    private static bool IsHelpFlag(string arg) => arg == "--help" || arg == "-h";

    private static void WriteWorktreeHelp(TextWriter writer)
    {
        writer.WriteLine("UnityLeanMcp Unity Git Worktree Utility");
        writer.WriteLine("Seeds Unity Library/ caches via Copy-on-Write (with safe copy fallback) and hydrates Git LFS assets.");
        writer.WriteLine();
        writer.WriteLine("Usage:");
        writer.WriteLine("  UnityLeanMcp.Mcp worktree hydrate [<target>] [options]");
        writer.WriteLine();
        writer.WriteLine("Subcommands:");
        writer.WriteLine("  hydrate  Hydrate an already-created git worktree from an existing checkout.");
        writer.WriteLine();
        writer.WriteLine("Run 'UnityLeanMcp.Mcp worktree hydrate --help' for details.");
    }

    private static void WriteHydrateHelp(TextWriter writer)
    {
        writer.WriteLine("Hydrate an already-created Unity git worktree with Library/ (CoW) and Git LFS from an existing checkout.");
        writer.WriteLine();
        writer.WriteLine("Usage:");
        writer.WriteLine("  UnityLeanMcp.Mcp worktree hydrate [<target>] [options]");
        writer.WriteLine();
        writer.WriteLine("Arguments:");
        writer.WriteLine("  <target>              Optional target git worktree directory. Defaults to current worktree root.");
        writer.WriteLine();
        writer.WriteLine("Options:");
        writer.WriteLine("  -t, --target <path>   Target git worktree directory (alternative to positional <target>).");
        writer.WriteLine("  -s, --source <path>   Existing checkout root to seed Library/ from.");
        writer.WriteLine("                        Defaults to auto-discovering another worktree with Library/.");
        writer.WriteLine("  -p, --project <path>  Unity project directory relative to the repo root or inside the worktree.");
        writer.WriteLine("                        Defaults to the repo root or nearest Unity project ancestor.");
        writer.WriteLine("  --force               Atomically replace an existing target Library/ (refused if target is locked).");
        writer.WriteLine("  --skip-lfs            Skip Git LFS hydration even if the repository uses Git LFS.");
        writer.WriteLine("  -h, --help            Show help for 'worktree hydrate'.");
    }
}
