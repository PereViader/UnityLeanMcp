using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace UnityLeanMcp.Mcp.Worktree;

public enum GitLfsHydrationStatus
{
    SkippedByOption,
    NotDetected,
    AlreadyHydrated,
    HydratedFromLocalCache,
    HydratedWithRemotePull
}

public sealed record GitLfsHydrationResult(
    GitLfsHydrationStatus Status,
    int TotalLfsFiles,
    int HydratedCount,
    int SeededFromSourceObjectsCount,
    string Summary);

public sealed record GitLfsFileEntry(string Oid, bool IsHydrated, string RelativePath);

public sealed class GitLfsHydrator
{
    private readonly IExternalProcessRunner _processRunner;
    private readonly GitWorktreeClient _gitClient;
    private readonly IFileCloner _fileCloner;

    public GitLfsHydrator(
        IExternalProcessRunner processRunner,
        GitWorktreeClient gitClient,
        IFileCloner? fileCloner = null)
    {
        _processRunner = processRunner ?? throw new ArgumentNullException(nameof(processRunner));
        _gitClient = gitClient ?? throw new ArgumentNullException(nameof(gitClient));
        _fileCloner = fileCloner ?? new NativeCopyOnWriteFileCloner();
    }

    public async Task<GitLfsHydrationResult> HydrateAsync(
        string targetWorktreeRoot,
        string? targetGitCommonDir,
        string? sourceGitCommonDir,
        bool skipLfs,
        CancellationToken cancellationToken = default)
    {
        if (skipLfs)
        {
            return new GitLfsHydrationResult(
                GitLfsHydrationStatus.SkippedByOption,
                TotalLfsFiles: 0,
                HydratedCount: 0,
                SeededFromSourceObjectsCount: 0,
                Summary: "skipped (--skip-lfs)");
        }

        bool detected = await DetectGitLfsUsageAsync(targetWorktreeRoot, targetGitCommonDir, cancellationToken).ConfigureAwait(false);
        if (!detected)
        {
            return new GitLfsHydrationResult(
                GitLfsHydrationStatus.NotDetected,
                TotalLfsFiles: 0,
                HydratedCount: 0,
                SeededFromSourceObjectsCount: 0,
                Summary: "not detected (skipped)");
        }

        await EnsureGitLfsInstalledAsync(targetWorktreeRoot, cancellationToken).ConfigureAwait(false);

        IReadOnlyList<GitLfsFileEntry> initialEntries = await ListLfsFilesAsync(targetWorktreeRoot, cancellationToken).ConfigureAwait(false);
        if (initialEntries.Count == 0)
        {
            return new GitLfsHydrationResult(
                GitLfsHydrationStatus.AlreadyHydrated,
                TotalLfsFiles: 0,
                HydratedCount: 0,
                SeededFromSourceObjectsCount: 0,
                Summary: "detected, 0 LFS files in checkout");
        }

        List<GitLfsFileEntry> unhydrated = initialEntries.Where(static e => !e.IsHydrated).ToList();
        if (unhydrated.Count == 0)
        {
            return new GitLfsHydrationResult(
                GitLfsHydrationStatus.AlreadyHydrated,
                TotalLfsFiles: initialEntries.Count,
                HydratedCount: 0,
                SeededFromSourceObjectsCount: 0,
                Summary: $"{initialEntries.Count}/{initialEntries.Count} file(s) already hydrated");
        }

        int seededCount = SeedLocalObjectsFromSource(unhydrated, sourceGitCommonDir, targetGitCommonDir, cancellationToken);

        var unsetSkipSmudge = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["GIT_LFS_SKIP_SMUDGE"] = null
        };

        ExternalProcessResult checkoutResult = await _processRunner.RunAsync(
            "git",
            new[] { "lfs", "checkout" },
            targetWorktreeRoot,
            unsetSkipSmudge,
            cancellationToken).ConfigureAwait(false);
        if (checkoutResult.ExitCode != 0)
        {
            throw new InvalidOperationException($"Git LFS checkout failed: {GitWorktreeClient.FormatGitError(checkoutResult)}");
        }

        IReadOnlyList<GitLfsFileEntry> afterCheckout = await ListLfsFilesAsync(targetWorktreeRoot, cancellationToken).ConfigureAwait(false);
        List<GitLfsFileEntry> remaining = afterCheckout.Where(static e => !e.IsHydrated).ToList();
        if (remaining.Count == 0)
        {
            string seedNote = seededCount > 0 ? $", seeded {seededCount} object(s) from source cache" : string.Empty;
            return new GitLfsHydrationResult(
                GitLfsHydrationStatus.HydratedFromLocalCache,
                TotalLfsFiles: initialEntries.Count,
                HydratedCount: unhydrated.Count,
                SeededFromSourceObjectsCount: seededCount,
                Summary: $"hydrated {unhydrated.Count}/{initialEntries.Count} file(s) from local cache (.git/lfs/objects){seedNote}");
        }

        ExternalProcessResult pullResult = await _processRunner.RunAsync(
            "git",
            new[] { "lfs", "pull" },
            targetWorktreeRoot,
            unsetSkipSmudge,
            cancellationToken).ConfigureAwait(false);
        if (pullResult.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"Git LFS pull failed while hydrating {remaining.Count} uncached file(s): {GitWorktreeClient.FormatGitError(pullResult)}");
        }

        IReadOnlyList<GitLfsFileEntry> afterPull = await ListLfsFilesAsync(targetWorktreeRoot, cancellationToken).ConfigureAwait(false);
        List<GitLfsFileEntry> stillUnhydrated = afterPull.Where(static e => !e.IsHydrated).ToList();
        if (stillUnhydrated.Count > 0)
        {
            string samples = string.Join(", ", stillUnhydrated.Take(5).Select(static e => e.RelativePath));
            throw new InvalidOperationException(
                $"Git LFS hydration completed but {stillUnhydrated.Count} pointer file(s) remain unhydrated: {samples}.");
        }

        string pullSeedNote = seededCount > 0 ? $", seeded {seededCount} object(s) from source cache" : string.Empty;
        return new GitLfsHydrationResult(
            GitLfsHydrationStatus.HydratedWithRemotePull,
            TotalLfsFiles: initialEntries.Count,
            HydratedCount: unhydrated.Count,
            SeededFromSourceObjectsCount: seededCount,
            Summary: $"hydrated {unhydrated.Count}/{initialEntries.Count} file(s) (pulled {remaining.Count} uncached file(s) from remote{pullSeedNote})");
    }

    private async Task<bool> DetectGitLfsUsageAsync(
        string targetWorktreeRoot,
        string? targetGitCommonDir,
        CancellationToken cancellationToken)
    {
        if (File.Exists(Path.Combine(targetWorktreeRoot, ".lfsconfig")))
        {
            return true;
        }

        var candidateAttributeFiles = new HashSet<string>(RealPathResolver.PathComparer);
        IReadOnlyList<string> trackedAttributes = await _gitClient
            .ListTrackedGitAttributesFilesAsync(targetWorktreeRoot, cancellationToken)
            .ConfigureAwait(false);
        foreach (string path in trackedAttributes)
        {
            candidateAttributeFiles.Add(path);
        }

        candidateAttributeFiles.Add(Path.Combine(targetWorktreeRoot, ".gitattributes"));
        if (!string.IsNullOrEmpty(targetGitCommonDir))
        {
            candidateAttributeFiles.Add(Path.Combine(targetGitCommonDir, "info", "attributes"));
        }

        foreach (string filePath in candidateAttributeFiles)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!File.Exists(filePath))
            {
                continue;
            }

            string content = File.ReadAllText(filePath, Encoding.UTF8);
            if (ContainsLfsFilterAttribute(content))
            {
                return true;
            }
        }

        return false;
    }

    private async Task EnsureGitLfsInstalledAsync(string workingDirectory, CancellationToken cancellationToken)
    {
        ExternalProcessResult result;
        try
        {
            result = await _processRunner.RunAsync(
                "git",
                new[] { "lfs", "version" },
                workingDirectory,
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (ExternalProcessStartException ex)
        {
            throw new InvalidOperationException(
                $"This repository uses Git LFS, but 'git-lfs' is not installed or not available on PATH ({ex.Message}). Install Git LFS or pass '--skip-lfs' to skip LFS hydration.",
                ex);
        }

        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException(
                "This repository uses Git LFS, but 'git-lfs' is not installed or not available on PATH. Install Git LFS or pass '--skip-lfs' to skip LFS hydration.");
        }
    }

    private async Task<IReadOnlyList<GitLfsFileEntry>> ListLfsFilesAsync(string targetWorktreeRoot, CancellationToken cancellationToken)
    {
        ExternalProcessResult result = await _processRunner.RunAsync(
            "git",
            new[] { "lfs", "ls-files", "--long" },
            targetWorktreeRoot,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException($"Git LFS ls-files failed: {GitWorktreeClient.FormatGitError(result)}");
        }

        return ParseLsFilesLong(result.StandardOutput);
    }

    private int SeedLocalObjectsFromSource(
        IReadOnlyList<GitLfsFileEntry> unhydratedEntries,
        string? sourceGitCommonDir,
        string? targetGitCommonDir,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(sourceGitCommonDir) || string.IsNullOrEmpty(targetGitCommonDir))
        {
            return 0;
        }

        string normalizedSourceCommon = RealPathResolver.Normalize(sourceGitCommonDir);
        string normalizedTargetCommon = RealPathResolver.Normalize(targetGitCommonDir);
        if (RealPathResolver.PathsEqual(normalizedSourceCommon, normalizedTargetCommon))
        {
            return 0;
        }

        string sourceObjectsRoot = Path.Combine(normalizedSourceCommon, "lfs", "objects");
        if (!Directory.Exists(sourceObjectsRoot))
        {
            return 0;
        }

        string targetObjectsRoot = Path.Combine(normalizedTargetCommon, "lfs", "objects");
        int seededCount = 0;
        var seenOids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (GitLfsFileEntry entry in unhydratedEntries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!IsValidHexOid(entry.Oid) || !seenOids.Add(entry.Oid))
            {
                continue;
            }

            string prefix1 = entry.Oid.Substring(0, 2);
            string prefix2 = entry.Oid.Substring(2, 2);
            string srcObject = Path.Combine(sourceObjectsRoot, prefix1, prefix2, entry.Oid);
            string dstObjectDir = Path.Combine(targetObjectsRoot, prefix1, prefix2);
            string dstObject = Path.Combine(dstObjectDir, entry.Oid);

            if (!File.Exists(srcObject) || File.Exists(dstObject))
            {
                continue;
            }

            Directory.CreateDirectory(dstObjectDir);
            string tempObject = Path.Combine(dstObjectDir, $".{entry.Oid}.{Guid.NewGuid():N}.tmp");
            try
            {
                _fileCloner.CloneFile(srcObject, tempObject, cancellationToken);
                try
                {
                    File.Move(tempObject, dstObject, overwrite: false);
                    seededCount++;
                }
                catch (IOException) when (File.Exists(dstObject))
                {
                    // Another process already placed the object in cache.
                }
            }
            finally
            {
                try
                {
                    if (File.Exists(tempObject))
                    {
                        File.Delete(tempObject);
                    }
                }
                catch
                {
                    // Best-effort temp cleanup.
                }
            }
        }

        return seededCount;
    }

    internal static bool ContainsLfsFilterAttribute(string content)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return false;
        }

        string[] lines = content.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None);
        foreach (string rawLine in lines)
        {
            string line = rawLine.Trim();
            if (string.IsNullOrEmpty(line) || line.StartsWith('#'))
            {
                continue;
            }

            string[] tokens = SplitAttributesLine(line);
            for (int i = 1; i < tokens.Length; i++)
            {
                if (string.Equals(tokens[i], "filter=lfs", StringComparison.Ordinal))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static string[] SplitAttributesLine(string line)
    {
        // Quoted patterns (e.g. "my dir/*.png" filter=lfs) start with '"' in .gitattributes.
        if (line[0] == '"')
        {
            int closeQuote = -1;
            for (int i = 1; i < line.Length; i++)
            {
                if (line[i] == '\\')
                {
                    i++;
                    continue;
                }

                if (line[i] == '"')
                {
                    closeQuote = i;
                    break;
                }
            }

            if (closeQuote > 0)
            {
                string pattern = line.Substring(0, closeQuote + 1);
                string[] attrs = line.Substring(closeQuote + 1).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                var result = new string[attrs.Length + 1];
                result[0] = pattern;
                Array.Copy(attrs, 0, result, 1, attrs.Length);
                return result;
            }
        }

        return line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
    }

    internal static IReadOnlyList<GitLfsFileEntry> ParseLsFilesLong(string output)
    {
        var entries = new List<GitLfsFileEntry>();
        if (string.IsNullOrWhiteSpace(output))
        {
            return entries;
        }

        string[] lines = output.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries);
        foreach (string rawLine in lines)
        {
            string line = rawLine.TrimEnd();
            int firstSpace = line.IndexOf(' ');
            if (firstSpace <= 0)
            {
                continue;
            }

            string oid = line.Substring(0, firstSpace);
            int idx = firstSpace;
            while (idx < line.Length && line[idx] == ' ')
            {
                idx++;
            }

            if (idx >= line.Length)
            {
                continue;
            }

            char marker = line[idx];
            if (marker != '*' && marker != '-')
            {
                continue;
            }

            idx++;
            while (idx < line.Length && line[idx] == ' ')
            {
                idx++;
            }

            string relativePath = idx < line.Length ? line.Substring(idx) : string.Empty;
            if (!string.IsNullOrEmpty(relativePath))
            {
                entries.Add(new GitLfsFileEntry(oid, IsHydrated: marker == '*', relativePath));
            }
        }

        return entries;
    }

    private static bool IsValidHexOid(string oid)
    {
        if (string.IsNullOrEmpty(oid) || oid.Length < 4)
        {
            return false;
        }

        foreach (char c in oid)
        {
            bool isHex = (c >= '0' && c <= '9') ||
                         (c >= 'a' && c <= 'f') ||
                         (c >= 'A' && c <= 'F');
            if (!isHex)
            {
                return false;
            }
        }

        return true;
    }
}
