using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using UnityLeanMcp.Mcp.Installer;

namespace UnityLeanMcp.Mcp.Worktree;

public sealed record WorktreeAddOptions(
    string TargetPath,
    string? Commitish,
    string? NewBranch,
    bool ForceNewBranch,
    bool Detach,
    string? SourcePath,
    string? ProjectPath,
    bool SkipLfs,
    string WorkingDirectory);

public sealed record WorktreeHydrateOptions(
    string? TargetPath,
    string? SourcePath,
    string? ProjectPath,
    bool Force,
    bool SkipLfs,
    string WorkingDirectory);

public sealed record WorktreeOperationResult(
    string Action,
    string TargetWorktreeRoot,
    string TargetProjectRoot,
    string RelativeProjectPath,
    string SourceWorktreeRoot,
    string SourceProjectRoot,
    LibraryCloneResult Library,
    GitLfsHydrationResult Lfs,
    string? SuggestedInstallCommand);

public sealed class UnityWorktreeManager
{
    private readonly GitWorktreeClient _gitClient;
    private readonly UnityLibraryCloner _libraryCloner;
    private readonly GitLfsHydrator _lfsHydrator;

    public UnityWorktreeManager(
        IExternalProcessRunner? processRunner = null,
        IFileCloner? fileCloner = null)
    {
        IExternalProcessRunner runner = processRunner ?? new SystemExternalProcessRunner();
        IFileCloner cloner = fileCloner ?? new NativeCopyOnWriteFileCloner();
        _gitClient = new GitWorktreeClient(runner);
        _libraryCloner = new UnityLibraryCloner(cloner);
        _lfsHydrator = new GitLfsHydrator(runner, _gitClient, cloner);
    }

    public async Task<WorktreeOperationResult> AddAsync(
        WorktreeAddOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (string.IsNullOrWhiteSpace(options.TargetPath))
        {
            throw new ArgumentException("Target worktree path cannot be null or empty.", nameof(options));
        }

        string workingDirectory = Path.GetFullPath(options.WorkingDirectory);
        string anchorDirectory = options.SourcePath != null
            ? ResolvePathAgainstBase(options.SourcePath, workingDirectory)
            : workingDirectory;

        if (!Directory.Exists(anchorDirectory))
        {
            throw new DirectoryNotFoundException($"Source directory does not exist: '{anchorDirectory}'.");
        }

        string? anchorWorktreeRoot = await _gitClient.TryGetWorktreeRootAsync(anchorDirectory, cancellationToken).ConfigureAwait(false);
        if (anchorWorktreeRoot == null)
        {
            throw new InvalidOperationException($"Directory '{anchorDirectory}' is not inside a git worktree.");
        }

        string relativeProjectPath = ResolveRelativeProjectPath(
            anchorWorktreeRoot,
            alternateWorktreeRoot: null,
            options.ProjectPath,
            workingDirectory,
            anchorDirectory);

        (string sourceWorktreeRoot, string sourceProjectRoot) = await ResolveAddSourceAsync(
            anchorWorktreeRoot,
            relativeProjectPath,
            explicitSource: options.SourcePath != null,
            cancellationToken).ConfigureAwait(false);

        string targetPath = ResolvePathAgainstBase(options.TargetPath, workingDirectory);
        string normalizedSourceRoot = RealPathResolver.Normalize(sourceWorktreeRoot);
        string normalizedTargetPath = RealPathResolver.Normalize(targetPath);
        if (RealPathResolver.PathsEqual(normalizedTargetPath, normalizedSourceRoot))
        {
            throw new InvalidOperationException($"Target worktree path matches the source worktree: '{sourceWorktreeRoot}'.");
        }

        if (File.Exists(targetPath))
        {
            throw new InvalidOperationException($"Target path already exists and is a file: '{targetPath}'.");
        }

        if (Directory.Exists(targetPath) && Directory.EnumerateFileSystemEntries(targetPath).Any())
        {
            throw new InvalidOperationException(
                $"Target directory already exists and is not empty: '{targetPath}'. Run 'UnityLeanMcp.Mcp worktree hydrate \"{targetPath}\"' to hydrate an existing worktree.");
        }

        await _gitClient.AddWorktreeAsync(
            anchorWorktreeRoot,
            targetPath,
            options.Commitish,
            options.NewBranch,
            options.ForceNewBranch,
            options.Detach,
            options.SkipLfs,
            cancellationToken).ConfigureAwait(false);

        string targetWorktreeRoot = await _gitClient.TryGetWorktreeRootAsync(targetPath, cancellationToken).ConfigureAwait(false)
            ?? Path.GetFullPath(targetPath);
        string targetProjectRoot = CombineProjectPath(targetWorktreeRoot, relativeProjectPath);

        if (!IsUnityProjectRoot(targetProjectRoot))
        {
            throw new InvalidOperationException(
                $"Git worktree was created at '{targetWorktreeRoot}', but '{targetProjectRoot}' is not a valid Unity project root (expected both 'Assets' and 'ProjectSettings').");
        }

        LibraryCloneResult libraryResult = _libraryCloner.CloneLibrary(
            sourceProjectRoot,
            targetProjectRoot,
            force: false,
            cancellationToken);

        string? targetCommonDir = await _gitClient.TryGetGitCommonDirAsync(targetWorktreeRoot, cancellationToken).ConfigureAwait(false);
        string? sourceCommonDir = await _gitClient.TryGetGitCommonDirAsync(sourceWorktreeRoot, cancellationToken).ConfigureAwait(false);

        GitLfsHydrationResult lfsResult = await _lfsHydrator.HydrateAsync(
            targetWorktreeRoot,
            targetCommonDir,
            sourceCommonDir,
            options.SkipLfs,
            cancellationToken).ConfigureAwait(false);

        string? suggestedInstall = BuildSuggestedInstallCommand(targetWorktreeRoot, targetProjectRoot, relativeProjectPath);
        return new WorktreeOperationResult(
            Action: "add",
            TargetWorktreeRoot: targetWorktreeRoot,
            TargetProjectRoot: targetProjectRoot,
            RelativeProjectPath: relativeProjectPath,
            SourceWorktreeRoot: sourceWorktreeRoot,
            SourceProjectRoot: sourceProjectRoot,
            Library: libraryResult,
            Lfs: lfsResult,
            SuggestedInstallCommand: suggestedInstall);
    }

    public async Task<WorktreeOperationResult> HydrateAsync(
        WorktreeHydrateOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);

        string workingDirectory = Path.GetFullPath(options.WorkingDirectory);
        string rawTarget = options.TargetPath != null
            ? ResolvePathAgainstBase(options.TargetPath, workingDirectory)
            : workingDirectory;

        if (!Directory.Exists(rawTarget))
        {
            throw new DirectoryNotFoundException($"Target worktree directory does not exist: '{rawTarget}'.");
        }

        string? targetWorktreeRoot = await _gitClient.TryGetWorktreeRootAsync(rawTarget, cancellationToken).ConfigureAwait(false);
        if (targetWorktreeRoot == null)
        {
            throw new InvalidOperationException($"Directory '{rawTarget}' is not inside a git worktree.");
        }

        string? explicitSourceRoot = null;
        if (options.SourcePath != null)
        {
            string rawSource = ResolvePathAgainstBase(options.SourcePath, workingDirectory);
            if (!Directory.Exists(rawSource))
            {
                throw new DirectoryNotFoundException($"Source checkout directory does not exist: '{rawSource}'.");
            }

            explicitSourceRoot = await _gitClient.TryGetWorktreeRootAsync(rawSource, cancellationToken).ConfigureAwait(false)
                ?? rawSource;
        }

        string relativeProjectPath = ResolveRelativeProjectPath(
            targetWorktreeRoot,
            alternateWorktreeRoot: explicitSourceRoot,
            options.ProjectPath,
            workingDirectory,
            rawTarget);

        string targetProjectRoot = CombineProjectPath(targetWorktreeRoot, relativeProjectPath);
        if (!IsUnityProjectRoot(targetProjectRoot))
        {
            string hint = options.ProjectPath == null
                ? " Pass '--project <relative-path>' if the Unity project is in a subdirectory."
                : string.Empty;
            throw new InvalidOperationException(
                $"Target directory '{targetProjectRoot}' is not a valid Unity project root (expected both 'Assets' and 'ProjectSettings').{hint}");
        }

        (string sourceWorktreeRoot, string sourceProjectRoot) = await ResolveHydrateSourceAsync(
            targetWorktreeRoot,
            targetProjectRoot,
            relativeProjectPath,
            explicitSourceRoot,
            workingDirectory,
            cancellationToken).ConfigureAwait(false);

        LibraryCloneResult libraryResult = _libraryCloner.CloneLibrary(
            sourceProjectRoot,
            targetProjectRoot,
            options.Force,
            cancellationToken);

        string? targetCommonDir = await _gitClient.TryGetGitCommonDirAsync(targetWorktreeRoot, cancellationToken).ConfigureAwait(false);
        string? sourceCommonDir = await _gitClient.TryGetGitCommonDirAsync(sourceWorktreeRoot, cancellationToken).ConfigureAwait(false);

        GitLfsHydrationResult lfsResult = await _lfsHydrator.HydrateAsync(
            targetWorktreeRoot,
            targetCommonDir,
            sourceCommonDir,
            options.SkipLfs,
            cancellationToken).ConfigureAwait(false);

        string? suggestedInstall = BuildSuggestedInstallCommand(targetWorktreeRoot, targetProjectRoot, relativeProjectPath);
        return new WorktreeOperationResult(
            Action: "hydrate",
            TargetWorktreeRoot: targetWorktreeRoot,
            TargetProjectRoot: targetProjectRoot,
            RelativeProjectPath: relativeProjectPath,
            SourceWorktreeRoot: sourceWorktreeRoot,
            SourceProjectRoot: sourceProjectRoot,
            Library: libraryResult,
            Lfs: lfsResult,
            SuggestedInstallCommand: suggestedInstall);
    }

    public static string FormatSummary(WorktreeOperationResult result)
    {
        var sb = new StringBuilder();
        string heading = string.Equals(result.Action, "add", StringComparison.OrdinalIgnoreCase)
            ? "Created and hydrated Unity git worktree:"
            : "Hydrated Unity git worktree:";
        sb.AppendLine(heading);
        sb.AppendLine($"• Worktree: {result.TargetWorktreeRoot}");
        sb.AppendLine($"• Project:  {result.TargetProjectRoot}");
        sb.AppendLine($"• Source:   {result.SourceProjectRoot}");

        LibraryCloneResult lib = result.Library;
        int totalFiles = lib.ClonedWithCowCount + lib.CopiedFallbackCount;
        var libDetails = new List<string>();
        if (lib.ClonedWithCowCount > 0)
        {
            libDetails.Add($"{lib.ClonedWithCowCount} CoW ({lib.PrimaryMechanism})");
        }
        if (lib.CopiedFallbackCount > 0)
        {
            libDetails.Add($"{lib.CopiedFallbackCount} copied");
        }
        if (lib.RecreatedRelativeSymlinkCount > 0)
        {
            libDetails.Add($"{lib.RecreatedRelativeSymlinkCount} relative symlink(s)");
        }
        if (lib.SkippedExternalLinkCount > 0)
        {
            libDetails.Add($"{lib.SkippedExternalLinkCount} external link(s) skipped");
        }
        libDetails.Add($"{lib.ExcludedCount} excluded");

        string breakdown = libDetails.Count > 0 ? string.Join(", ", libDetails) : "0 files";
        sb.AppendLine($"• Library:  {totalFiles} file(s) ({breakdown})");

        if (lib.SourceEditorAppearedRunning)
        {
            sb.AppendLine("• Note:     Source checkout appears to have an active or recently open Unity Editor; volatile locks/session state were excluded, though a running Editor may still be writing cache files.");
        }

        sb.AppendLine($"• Git LFS:  {result.Lfs.Summary}");

        if (!string.IsNullOrEmpty(result.SuggestedInstallCommand))
        {
            sb.AppendLine();
            sb.AppendLine("Next step (configure MCP for this worktree):");
            sb.AppendLine($"  {result.SuggestedInstallCommand}");
        }

        return sb.ToString().TrimEnd();
    }

    private async Task<(string SourceWorktreeRoot, string SourceProjectRoot)> ResolveAddSourceAsync(
        string anchorWorktreeRoot,
        string relativeProjectPath,
        bool explicitSource,
        CancellationToken cancellationToken)
    {
        string anchorProject = CombineProjectPath(anchorWorktreeRoot, relativeProjectPath);
        if (!IsUnityProjectRoot(anchorProject))
        {
            throw new InvalidOperationException(
                $"Source directory '{anchorProject}' is not a valid Unity project root (expected both 'Assets' and 'ProjectSettings').");
        }

        string anchorLibrary = Path.Combine(anchorProject, "Library");
        if (Directory.Exists(anchorLibrary))
        {
            return (anchorWorktreeRoot, anchorProject);
        }

        if (explicitSource)
        {
            throw new DirectoryNotFoundException(
                $"Source Unity project does not contain a 'Library/' directory: '{anchorLibrary}'. Open the source project once in Unity or pass '--source <path>' pointing at a hydrated checkout.");
        }

        IReadOnlyList<GitWorktreeEntry> worktrees = await _gitClient.ListWorktreesAsync(anchorWorktreeRoot, cancellationToken).ConfigureAwait(false);
        string normalizedAnchor = RealPathResolver.Normalize(anchorWorktreeRoot);
        var checkedPaths = new List<string> { anchorProject };

        foreach (GitWorktreeEntry entry in worktrees)
        {
            if (entry.IsBare || entry.IsPrunable || !Directory.Exists(entry.Path))
            {
                continue;
            }

            if (RealPathResolver.PathsEqual(RealPathResolver.Normalize(entry.Path), normalizedAnchor))
            {
                continue;
            }

            string candidateProject = CombineProjectPath(entry.Path, relativeProjectPath);
            checkedPaths.Add(candidateProject);
            if (IsUnityProjectRoot(candidateProject) && Directory.Exists(Path.Combine(candidateProject, "Library")))
            {
                return (entry.Path, candidateProject);
            }
        }

        throw new DirectoryNotFoundException(
            $"No existing worktree with a 'Library/' directory was found for '{relativeProjectPath}'. Checked: {string.Join(", ", checkedPaths)}. Pass '--source <path>' pointing at a hydrated checkout.");
    }

    private async Task<(string SourceWorktreeRoot, string SourceProjectRoot)> ResolveHydrateSourceAsync(
        string targetWorktreeRoot,
        string targetProjectRoot,
        string relativeProjectPath,
        string? explicitSourceRoot,
        string workingDirectory,
        CancellationToken cancellationToken)
    {
        if (explicitSourceRoot != null)
        {
            string sourceProject = CombineProjectPath(explicitSourceRoot, relativeProjectPath);
            if (RealPathResolver.PathsEqual(RealPathResolver.Normalize(sourceProject), RealPathResolver.Normalize(targetProjectRoot)))
            {
                throw new InvalidOperationException($"Source and target Unity projects resolve to the same directory: '{targetProjectRoot}'.");
            }

            if (!IsUnityProjectRoot(sourceProject))
            {
                throw new InvalidOperationException(
                    $"Source directory '{sourceProject}' is not a valid Unity project root (expected both 'Assets' and 'ProjectSettings').");
            }

            string sourceLibrary = Path.Combine(sourceProject, "Library");
            if (!Directory.Exists(sourceLibrary))
            {
                throw new DirectoryNotFoundException(
                    $"Source Unity project does not contain a 'Library/' directory: '{sourceLibrary}'.");
            }

            return (explicitSourceRoot, sourceProject);
        }

        IReadOnlyList<GitWorktreeEntry> worktrees = await _gitClient.ListWorktreesAsync(targetWorktreeRoot, cancellationToken).ConfigureAwait(false);
        string normalizedTarget = RealPathResolver.Normalize(targetWorktreeRoot);
        string? cwdWorktreeRoot = await _gitClient.TryGetWorktreeRootAsync(workingDirectory, cancellationToken).ConfigureAwait(false);
        string? normalizedCwdWorktree = cwdWorktreeRoot != null ? RealPathResolver.Normalize(cwdWorktreeRoot) : null;

        var candidates = new List<GitWorktreeEntry>();
        foreach (GitWorktreeEntry entry in worktrees)
        {
            if (entry.IsBare || entry.IsPrunable || !Directory.Exists(entry.Path))
            {
                continue;
            }

            if (RealPathResolver.PathsEqual(RealPathResolver.Normalize(entry.Path), normalizedTarget))
            {
                continue;
            }

            candidates.Add(entry);
        }

        if (normalizedCwdWorktree != null && !RealPathResolver.PathsEqual(normalizedCwdWorktree, normalizedTarget))
        {
            int cwdIndex = candidates.FindIndex(e =>
                RealPathResolver.PathsEqual(RealPathResolver.Normalize(e.Path), normalizedCwdWorktree));
            if (cwdIndex > 0)
            {
                GitWorktreeEntry preferred = candidates[cwdIndex];
                candidates.RemoveAt(cwdIndex);
                candidates.Insert(0, preferred);
            }
        }

        var checkedPaths = new List<string>();
        foreach (GitWorktreeEntry candidate in candidates)
        {
            string candidateProject = CombineProjectPath(candidate.Path, relativeProjectPath);
            checkedPaths.Add(candidateProject);
            if (IsUnityProjectRoot(candidateProject) && Directory.Exists(Path.Combine(candidateProject, "Library")))
            {
                return (candidate.Path, candidateProject);
            }
        }

        string details = checkedPaths.Count > 0
            ? $" Checked: {string.Join(", ", checkedPaths)}."
            : " No other worktrees were registered for this repository.";
        throw new DirectoryNotFoundException(
            $"Could not auto-discover a source worktree containing '{relativeProjectPath}/Library'.{details} Pass '--source <path>' pointing at an existing hydrated checkout.");
    }

    private static string ResolveRelativeProjectPath(
        string primaryWorktreeRoot,
        string? alternateWorktreeRoot,
        string? rawProjectOption,
        string workingDirectory,
        string defaultProjectProbeDirectory)
    {
        string normPrimary = RealPathResolver.Normalize(primaryWorktreeRoot);
        string? normAlternate = alternateWorktreeRoot != null ? RealPathResolver.Normalize(alternateWorktreeRoot) : null;

        if (!string.IsNullOrWhiteSpace(rawProjectOption))
        {
            string trimmed = rawProjectOption.Trim();
            if (Path.IsPathRooted(trimmed))
            {
                string fullCandidate = RealPathResolver.Normalize(trimmed);
                if (McpConfigurationPaths.TryGetRepositoryRelativePath(normPrimary, fullCandidate, out string? relPrimary))
                {
                    return relPrimary;
                }

                if (normAlternate != null &&
                    McpConfigurationPaths.TryGetRepositoryRelativePath(normAlternate, fullCandidate, out string? relAlternate))
                {
                    return relAlternate;
                }

                throw new InvalidOperationException(
                    $"Project path '{fullCandidate}' is not inside worktree '{primaryWorktreeRoot}'. Pass a path relative to the repository root or inside the worktree.");
            }

            string cwdCandidate = RealPathResolver.Normalize(Path.Combine(workingDirectory, trimmed));
            string rootCandidate = RealPathResolver.Normalize(Path.Combine(primaryWorktreeRoot, trimmed));

            bool cwdInRepo = McpConfigurationPaths.TryGetRepositoryRelativePath(normPrimary, cwdCandidate, out string? cwdRel);
            bool rootInRepo = McpConfigurationPaths.TryGetRepositoryRelativePath(normPrimary, rootCandidate, out string? rootRel);

            if (cwdInRepo && IsUnityProjectRoot(cwdCandidate))
            {
                return cwdRel!;
            }

            if (rootInRepo && IsUnityProjectRoot(rootCandidate))
            {
                return rootRel!;
            }

            if (cwdInRepo && Directory.Exists(cwdCandidate))
            {
                return cwdRel!;
            }

            if (rootInRepo)
            {
                return rootRel!;
            }

            if (cwdInRepo)
            {
                return cwdRel!;
            }

            throw new InvalidOperationException(
                $"Project path '{rawProjectOption}' resolves outside worktree '{primaryWorktreeRoot}'.");
        }

        if (IsUnityProjectRoot(primaryWorktreeRoot))
        {
            return ".";
        }

        string? foundFromProbe = FindUnityProjectRelativeToWorktree(normPrimary, RealPathResolver.Normalize(defaultProjectProbeDirectory));
        if (foundFromProbe != null)
        {
            return foundFromProbe;
        }

        string? foundFromCwd = FindUnityProjectRelativeToWorktree(normPrimary, RealPathResolver.Normalize(workingDirectory));
        if (foundFromCwd != null)
        {
            return foundFromCwd;
        }

        throw new InvalidOperationException(
            $"Directory '{primaryWorktreeRoot}' is not a Unity project root (expected both 'Assets' and 'ProjectSettings'). Pass '--project <path>' if the Unity project is in a subdirectory.");
    }

    private static string? FindUnityProjectRelativeToWorktree(string normWorktreeRoot, string normStartDirectory)
    {
        if (!McpConfigurationPaths.TryGetRepositoryRelativePath(normWorktreeRoot, normStartDirectory, out _))
        {
            return null;
        }

        var dir = new DirectoryInfo(normStartDirectory);
        while (dir != null)
        {
            string normCurrent = RealPathResolver.Normalize(dir.FullName);
            if (!McpConfigurationPaths.TryGetRepositoryRelativePath(normWorktreeRoot, normCurrent, out string? rel))
            {
                break;
            }

            if (IsUnityProjectRoot(normCurrent))
            {
                return rel;
            }

            if (RealPathResolver.PathsEqual(normCurrent, normWorktreeRoot))
            {
                break;
            }

            dir = dir.Parent;
        }

        return null;
    }

    private static string CombineProjectPath(string worktreeRoot, string relativeProjectPath)
    {
        if (string.IsNullOrEmpty(relativeProjectPath) || relativeProjectPath == ".")
        {
            return Path.GetFullPath(worktreeRoot);
        }

        return Path.GetFullPath(Path.Combine(worktreeRoot, relativeProjectPath));
    }

    private static string ResolvePathAgainstBase(string rawPath, string baseDirectory)
    {
        string trimmed = rawPath.Trim();
        return Path.IsPathRooted(trimmed)
            ? Path.GetFullPath(trimmed)
            : Path.GetFullPath(Path.Combine(baseDirectory, trimmed));
    }

    internal static bool IsUnityProjectRoot(string directory)
    {
        return Directory.Exists(Path.Combine(directory, "Assets")) &&
               Directory.Exists(Path.Combine(directory, "ProjectSettings"));
    }

    internal static string? BuildSuggestedInstallCommand(
        string targetWorktreeRoot,
        string targetProjectRoot,
        string relativeProjectPath)
    {
        string? dllPath = FindPackageMcpDll(targetProjectRoot);
        if (dllPath == null)
        {
            return null;
        }

        var sb = new StringBuilder();
        sb.Append("dotnet ");
        sb.Append(QuoteIfNeeded(dllPath));
        sb.Append(" install --workspace ");
        sb.Append(QuoteIfNeeded(targetWorktreeRoot));
        if (!string.IsNullOrEmpty(relativeProjectPath) && relativeProjectPath != ".")
        {
            sb.Append(" --project ");
            sb.Append(QuoteIfNeeded(targetProjectRoot));
        }

        return sb.ToString();
    }

    private static string? FindPackageMcpDll(string projectRoot)
    {
        string embeddedBase = Path.Combine(projectRoot, "Packages", "com.pereviader.unityleanmcp");
        string? embeddedDll = ProbeMcpDllInPackageDir(embeddedBase);
        if (embeddedDll != null)
        {
            return embeddedDll;
        }

        string packageCacheDir = Path.Combine(projectRoot, "Library", "PackageCache");
        if (!Directory.Exists(packageCacheDir))
        {
            return null;
        }

        string[] matches;
        try
        {
            matches = Directory.GetDirectories(packageCacheDir, "com.pereviader.unityleanmcp@*");
        }
        catch
        {
            return null;
        }

        Array.Sort(matches, StringComparer.Ordinal);
        foreach (string match in matches)
        {
            string? cachedDll = ProbeMcpDllInPackageDir(match);
            if (cachedDll != null)
            {
                return cachedDll;
            }
        }

        return null;
    }

    private static string? ProbeMcpDllInPackageDir(string packageDir)
    {
        if (!Directory.Exists(packageDir))
        {
            return null;
        }

        foreach (string folderName in new[] { "MCP~", "mcp~" })
        {
            string candidate = Path.Combine(packageDir, folderName, "UnityLeanMcp.Mcp.dll");
            if (File.Exists(candidate))
            {
                return Path.GetFullPath(candidate);
            }
        }

        return null;
    }

    private static string QuoteIfNeeded(string path)
    {
        return path.Any(char.IsWhiteSpace) ? $"\"{path}\"" : path;
    }
}
