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

        if (string.Equals(subcommand, "add", StringComparison.OrdinalIgnoreCase))
        {
            if (subArgs.Contains("--help") || subArgs.Contains("-h"))
            {
                WriteAddHelp(Console.Out);
                return 0;
            }

            if (!TryParseAddArgs(subArgs, workingDirectory, out WorktreeAddOptions? options, out string? errorMessage))
            {
                Console.Error.WriteLine($"[UnityLeanMcp] {errorMessage}");
                return 1;
            }

            return await ExecuteWithCancellationAsync(
                async ct =>
                {
                    var manager = new UnityWorktreeManager();
                    WorktreeOperationResult result = await manager.AddAsync(options!, ct).ConfigureAwait(false);
                    Console.WriteLine(UnityWorktreeManager.FormatSummary(result));
                }).ConfigureAwait(false);
        }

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

    internal static bool TryParseAddArgs(
        string[] args,
        string workingDirectory,
        out WorktreeAddOptions? options,
        out string? errorMessage)
    {
        options = null;
        errorMessage = null;

        string? newBranch = null;
        bool forceNewBranch = false;
        bool detach = false;
        string? sourcePath = null;
        string? projectPath = null;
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

            if (arg == "-d" || arg == "--detach")
            {
                detach = true;
                continue;
            }

            if (arg == "--skip-lfs")
            {
                skipLfs = true;
                continue;
            }

            if (!Program.TryParseOptionValue(args, ref i, "-b", "-b", "branch name", out bool matchedNewBranch, out string? newBranchValue, out errorMessage))
            {
                return false;
            }
            if (matchedNewBranch)
            {
                if (forceNewBranch)
                {
                    errorMessage = "Options '-b' and '-B' cannot be used together.";
                    return false;
                }
                newBranch = newBranchValue;
                continue;
            }

            if (!Program.TryParseOptionValue(args, ref i, "-B", "-B", "branch name", out bool matchedForceBranch, out string? forceBranchValue, out errorMessage))
            {
                return false;
            }
            if (matchedForceBranch)
            {
                if (newBranch != null && !forceNewBranch)
                {
                    errorMessage = "Options '-b' and '-B' cannot be used together.";
                    return false;
                }
                newBranch = forceBranchValue;
                forceNewBranch = true;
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
                errorMessage = $"Unknown option '{arg}'. Run 'UnityLeanMcp.Mcp worktree add --help' for usage.";
                return false;
            }

            positionals.Add(arg);
        }

        if (detach && newBranch != null)
        {
            errorMessage = "Option '--detach' cannot be combined with '-b' or '-B'.";
            return false;
        }

        if (positionals.Count == 0)
        {
            errorMessage = "Missing required <path> argument. Run 'UnityLeanMcp.Mcp worktree add --help' for usage.";
            return false;
        }

        if (positionals.Count > 2)
        {
            errorMessage = $"Unexpected argument '{positionals[2]}'. Run 'UnityLeanMcp.Mcp worktree add --help' for usage.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(positionals[0]))
        {
            errorMessage = "Target worktree <path> cannot be empty.";
            return false;
        }

        string? commitish = positionals.Count == 2 ? positionals[1] : null;
        if (commitish != null && string.IsNullOrWhiteSpace(commitish))
        {
            errorMessage = "Optional <commit-ish> argument cannot be empty.";
            return false;
        }

        options = new WorktreeAddOptions(
            TargetPath: positionals[0],
            Commitish: commitish,
            NewBranch: newBranch,
            ForceNewBranch: forceNewBranch,
            Detach: detach,
            SourcePath: sourcePath,
            ProjectPath: projectPath,
            SkipLfs: skipLfs,
            WorkingDirectory: workingDirectory);
        return true;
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
        writer.WriteLine("  UnityLeanMcp.Mcp worktree <subcommand> [options]");
        writer.WriteLine();
        writer.WriteLine("Subcommands:");
        writer.WriteLine("  add      Create a new git worktree and hydrate it from an existing checkout.");
        writer.WriteLine("  hydrate  Hydrate an already-created git worktree from an existing checkout.");
        writer.WriteLine();
        writer.WriteLine("Run 'UnityLeanMcp.Mcp worktree <subcommand> --help' for details.");
    }

    private static void WriteAddHelp(TextWriter writer)
    {
        writer.WriteLine("Create a new Unity git worktree and hydrate Library/ (CoW) and Git LFS from an existing checkout.");
        writer.WriteLine();
        writer.WriteLine("Usage:");
        writer.WriteLine("  UnityLeanMcp.Mcp worktree add <path> [<commit-ish>] [options]");
        writer.WriteLine();
        writer.WriteLine("Arguments:");
        writer.WriteLine("  <path>                Destination directory for the new git worktree.");
        writer.WriteLine("  <commit-ish>          Optional branch, tag, or commit to check out (or base commit with -b/-B).");
        writer.WriteLine();
        writer.WriteLine("Options:");
        writer.WriteLine("  -b <new-branch>       Create a new branch and check it out in the new worktree.");
        writer.WriteLine("  -B <new-branch>       Create or reset a branch and check it out in the new worktree.");
        writer.WriteLine("  -d, --detach          Detach HEAD in the new worktree.");
        writer.WriteLine("  -s, --source <path>   Existing checkout root to run git worktree add from and seed Library/ from.");
        writer.WriteLine("                        Defaults to the current worktree (or another worktree with Library/).");
        writer.WriteLine("  -p, --project <path>  Unity project directory relative to the repo root or inside the source worktree.");
        writer.WriteLine("                        Defaults to the repo root or nearest Unity project ancestor of cwd.");
        writer.WriteLine("  --skip-lfs            Skip Git LFS hydration and bypass LFS smudge during worktree add.");
        writer.WriteLine("  -h, --help            Show help for 'worktree add'.");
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
