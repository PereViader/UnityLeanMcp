using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace UnityLeanMcp.Mcp.Worktree;

public sealed record GitWorktreeEntry(string Path, bool IsBare, bool IsPrunable, string? Branch);

public sealed class GitWorktreeClient
{
    private readonly IExternalProcessRunner _processRunner;

    public GitWorktreeClient(IExternalProcessRunner processRunner)
    {
        _processRunner = processRunner ?? throw new ArgumentNullException(nameof(processRunner));
    }

    public async Task<string?> TryGetWorktreeRootAsync(string directory, CancellationToken cancellationToken = default)
    {
        ExternalProcessResult result = await _processRunner.RunAsync(
            "git",
            new[] { "rev-parse", "--show-toplevel" },
            directory,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        if (result.ExitCode != 0)
        {
            return null;
        }

        string trimmed = result.StandardOutput.Trim();
        return string.IsNullOrEmpty(trimmed) ? null : Path.GetFullPath(trimmed);
    }

    public async Task<string?> TryGetGitCommonDirAsync(string directory, CancellationToken cancellationToken = default)
    {
        ExternalProcessResult result = await _processRunner.RunAsync(
            "git",
            new[] { "rev-parse", "--git-common-dir" },
            directory,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        if (result.ExitCode != 0)
        {
            return null;
        }

        string raw = result.StandardOutput.Trim();
        if (string.IsNullOrEmpty(raw))
        {
            return null;
        }

        return Path.GetFullPath(Path.Combine(directory, raw));
    }

    public async Task<IReadOnlyList<GitWorktreeEntry>> ListWorktreesAsync(
        string repositoryDirectory,
        CancellationToken cancellationToken = default)
    {
        ExternalProcessResult result = await _processRunner.RunAsync(
            "git",
            new[] { "worktree", "list", "--porcelain" },
            repositoryDirectory,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"Failed to list git worktrees in '{repositoryDirectory}': {FormatGitError(result)}");
        }

        return ParseWorktreeListPorcelain(result.StandardOutput);
    }

    public async Task AddWorktreeAsync(
        string repositoryDirectory,
        string targetPath,
        string? commitish,
        string? newBranch,
        bool forceNewBranch,
        bool detach,
        bool skipLfsSmudge,
        CancellationToken cancellationToken = default)
    {
        var args = new List<string>();
        Dictionary<string, string?>? envOverrides = null;

        if (skipLfsSmudge)
        {
            args.Add("-c");
            args.Add("filter.lfs.smudge=");
            args.Add("-c");
            args.Add("filter.lfs.process=");
            args.Add("-c");
            args.Add("filter.lfs.required=false");
            envOverrides = new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["GIT_LFS_SKIP_SMUDGE"] = "1"
            };
        }

        args.Add("worktree");
        args.Add("add");

        if (detach)
        {
            args.Add("--detach");
        }
        else if (!string.IsNullOrEmpty(newBranch))
        {
            args.Add(forceNewBranch ? "-B" : "-b");
            args.Add(newBranch);
        }

        args.Add("--");
        args.Add(targetPath);

        if (!string.IsNullOrEmpty(commitish))
        {
            args.Add(commitish);
        }

        ExternalProcessResult result = await _processRunner.RunAsync(
            "git",
            args,
            repositoryDirectory,
            envOverrides,
            cancellationToken).ConfigureAwait(false);

        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException($"git worktree add failed: {FormatGitError(result)}");
        }
    }

    public async Task<IReadOnlyList<string>> ListTrackedGitAttributesFilesAsync(
        string worktreeRoot,
        CancellationToken cancellationToken = default)
    {
        ExternalProcessResult result = await _processRunner.RunAsync(
            "git",
            new[] { "ls-files", "-z", "--", ".gitattributes", "*/.gitattributes" },
            worktreeRoot,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        if (result.ExitCode != 0 || string.IsNullOrEmpty(result.StandardOutput))
        {
            return Array.Empty<string>();
        }

        string[] parts = result.StandardOutput.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        var files = new List<string>(parts.Length);
        foreach (string relative in parts)
        {
            files.Add(Path.GetFullPath(Path.Combine(worktreeRoot, relative)));
        }

        return files;
    }

    internal static IReadOnlyList<GitWorktreeEntry> ParseWorktreeListPorcelain(string output)
    {
        var entries = new List<GitWorktreeEntry>();
        if (string.IsNullOrWhiteSpace(output))
        {
            return entries;
        }

        string? currentPath = null;
        bool isBare = false;
        bool isPrunable = false;
        string? branch = null;

        void Flush()
        {
            if (currentPath != null)
            {
                entries.Add(new GitWorktreeEntry(Path.GetFullPath(currentPath), isBare, isPrunable, branch));
                currentPath = null;
                isBare = false;
                isPrunable = false;
                branch = null;
            }
        }

        string[] lines = output.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None);
        foreach (string line in lines)
        {
            if (string.IsNullOrEmpty(line))
            {
                Flush();
                continue;
            }

            if (line.StartsWith("worktree ", StringComparison.Ordinal))
            {
                Flush();
                currentPath = line.Substring("worktree ".Length);
            }
            else if (line == "bare")
            {
                isBare = true;
            }
            else if (line == "prunable" || line.StartsWith("prunable ", StringComparison.Ordinal))
            {
                isPrunable = true;
            }
            else if (line.StartsWith("branch ", StringComparison.Ordinal))
            {
                branch = line.Substring("branch ".Length);
            }
        }

        Flush();
        return entries;
    }

    internal static string FormatGitError(ExternalProcessResult result)
    {
        string stderr = result.StandardError.Trim();
        if (!string.IsNullOrEmpty(stderr))
        {
            return stderr;
        }

        string stdout = result.StandardOutput.Trim();
        if (!string.IsNullOrEmpty(stdout))
        {
            return stdout;
        }

        return $"git exited with code {result.ExitCode}.";
    }
}
