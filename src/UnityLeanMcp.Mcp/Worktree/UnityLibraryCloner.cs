using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;

namespace UnityLeanMcp.Mcp.Worktree;

public sealed record LibraryCloneResult(
    string SourceLibraryPath,
    string TargetLibraryPath,
    int ClonedWithCowCount,
    int CopiedFallbackCount,
    int RecreatedRelativeSymlinkCount,
    int ExcludedCount,
    int SkippedExternalLinkCount,
    string PrimaryMechanism,
    bool SourceEditorAppearedRunning);

public static class UnityLibraryExclusionRules
{
    private static readonly string[] s_ExcludedRootDirectories =
    {
        "UnityLeanMcp",
        "Temp",
        "Logs"
    };

    private static readonly string[] s_ExcludedRootFiles =
    {
        "EditorInstance.json",
        "ArtifactDB-lock",
        "SourceAssetDB-lock"
    };

    private static readonly string[] s_ExcludedFileNames =
    {
        "UnityLockfile"
    };

    private static readonly string[] s_ExcludedFileSuffixes =
    {
        ".lock",
        ".lck",
        ".db-lock",
        ".pid",
        ".sock",
        ".socket"
    };

    public static bool IsExcludedDirectory(string relativePath)
    {
        string normalized = NormalizeRelativePath(relativePath);
        if (string.IsNullOrEmpty(normalized))
        {
            return false;
        }

        int slashIndex = normalized.IndexOf('/');
        string firstSegment = slashIndex >= 0 ? normalized.Substring(0, slashIndex) : normalized;
        foreach (string excluded in s_ExcludedRootDirectories)
        {
            if (string.Equals(firstSegment, excluded, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    public static bool IsExcludedFile(string relativePath)
    {
        string normalized = NormalizeRelativePath(relativePath);
        if (string.IsNullOrEmpty(normalized))
        {
            return false;
        }

        int slashIndex = normalized.IndexOf('/');
        if (slashIndex >= 0)
        {
            string parent = normalized.Substring(0, slashIndex);
            if (IsExcludedDirectory(parent))
            {
                return true;
            }
        }
        else
        {
            foreach (string excludedRootFile in s_ExcludedRootFiles)
            {
                if (string.Equals(normalized, excludedRootFile, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        int lastSlash = normalized.LastIndexOf('/');
        string fileName = lastSlash >= 0 ? normalized.Substring(lastSlash + 1) : normalized;

        foreach (string excludedFileName in s_ExcludedFileNames)
        {
            if (string.Equals(fileName, excludedFileName, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        foreach (string suffix in s_ExcludedFileSuffixes)
        {
            if (fileName.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static string NormalizeRelativePath(string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
        {
            return string.Empty;
        }

        return relativePath.Replace('\\', '/').Trim('/');
    }
}

public sealed class UnityLibraryCloner
{
    private readonly IFileCloner _fileCloner;

    public UnityLibraryCloner(IFileCloner? fileCloner = null)
    {
        _fileCloner = fileCloner ?? new NativeCopyOnWriteFileCloner();
    }

    public LibraryCloneResult CloneLibrary(
        string sourceProjectRoot,
        string targetProjectRoot,
        bool force,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sourceProjectRoot))
        {
            throw new ArgumentException("Source project root cannot be null or empty.", nameof(sourceProjectRoot));
        }

        if (string.IsNullOrWhiteSpace(targetProjectRoot))
        {
            throw new ArgumentException("Target project root cannot be null or empty.", nameof(targetProjectRoot));
        }

        string normalizedSourceProject = RealPathResolver.Normalize(sourceProjectRoot);
        string normalizedTargetProject = RealPathResolver.Normalize(targetProjectRoot);
        if (RealPathResolver.PathsEqual(normalizedSourceProject, normalizedTargetProject))
        {
            throw new InvalidOperationException($"Source and target Unity projects resolve to the same directory: '{normalizedTargetProject}'.");
        }

        string sourceLibraryPath = Path.Combine(normalizedSourceProject, "Library");
        if (!Directory.Exists(sourceLibraryPath))
        {
            throw new DirectoryNotFoundException($"Source Unity project does not contain a 'Library/' directory: '{sourceLibraryPath}'.");
        }

        string sourceLibraryFull = RealPathResolver.TrimTrailingSeparators(Path.GetFullPath(sourceLibraryPath));
        string sourceLibraryCanonical = RealPathResolver.Normalize(sourceLibraryPath);
        string targetLibraryPath = Path.Combine(normalizedTargetProject, "Library");

        EnsureTargetNotLocked(normalizedTargetProject);

        if (Directory.Exists(targetLibraryPath) && !force)
        {
            throw new InvalidOperationException(
                $"Target Unity project already has a 'Library/' directory: '{targetLibraryPath}'. Pass '--force' to replace it atomically.");
        }

        bool sourceEditorRunning = DoesSourceEditorAppearRunning(normalizedSourceProject);
        string stageDir = Path.Combine(normalizedTargetProject, $".unity-lean-mcp-library-stage.{Guid.NewGuid():N}");
        string backupDir = Path.Combine(normalizedTargetProject, $".unity-lean-mcp-library-backup.{Guid.NewGuid():N}");

        int cowCount = 0;
        int fallbackCount = 0;
        int recreatedSymlinks = 0;
        int excludedCount = 0;
        int skippedExternalLinks = 0;
        string? cowMechanism = null;
        string? fallbackMechanism = null;

        try
        {
            Directory.CreateDirectory(stageDir);

            var stack = new Stack<(string SrcDir, string DstDir, string RelDir)>();
            stack.Push((sourceLibraryPath, stageDir, string.Empty));

            var enumOptions = new EnumerationOptions
            {
                AttributesToSkip = FileAttributes.None,
                IgnoreInaccessible = false,
                RecurseSubdirectories = false,
                ReturnSpecialDirectories = false
            };

            while (stack.Count > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                (string srcDir, string dstDir, string relDir) = stack.Pop();

                foreach (FileSystemInfo entry in new DirectoryInfo(srcDir).EnumerateFileSystemInfos("*", enumOptions))
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    string childRel = string.IsNullOrEmpty(relDir)
                        ? entry.Name
                        : relDir + "/" + entry.Name;
                    string dstPath = Path.Combine(dstDir, entry.Name);
                    bool isDirectory = (entry.Attributes & FileAttributes.Directory) != 0;
                    bool isLink = entry.LinkTarget != null || (entry.Attributes & FileAttributes.ReparsePoint) != 0;

                    if (isDirectory)
                    {
                        if (UnityLibraryExclusionRules.IsExcludedDirectory(childRel))
                        {
                            excludedCount++;
                            continue;
                        }
                    }
                    else
                    {
                        if (UnityLibraryExclusionRules.IsExcludedFile(childRel))
                        {
                            excludedCount++;
                            continue;
                        }
                    }

                    if (isLink)
                    {
                        HandleLinkEntry(
                            entry,
                            isDirectory,
                            dstPath,
                            sourceLibraryFull,
                            sourceLibraryCanonical,
                            cancellationToken,
                            ref cowCount,
                            ref fallbackCount,
                            ref recreatedSymlinks,
                            ref skippedExternalLinks,
                            ref cowMechanism,
                            ref fallbackMechanism);
                        continue;
                    }

                    if (isDirectory)
                    {
                        Directory.CreateDirectory(dstPath);
                        stack.Push((entry.FullName, dstPath, childRel));
                    }
                    else
                    {
                        FileCloneOutcome outcome = _fileCloner.CloneFile(entry.FullName, dstPath, cancellationToken);
                        RecordCloneOutcome(outcome, ref cowCount, ref fallbackCount, ref cowMechanism, ref fallbackMechanism);
                    }
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            EnsureTargetNotLocked(normalizedTargetProject);

            if (!Directory.Exists(targetLibraryPath))
            {
                Directory.Move(stageDir, targetLibraryPath);
            }
            else
            {
                Directory.Move(targetLibraryPath, backupDir);
                try
                {
                    Directory.Move(stageDir, targetLibraryPath);
                }
                catch
                {
                    try
                    {
                        if (!Directory.Exists(targetLibraryPath) && Directory.Exists(backupDir))
                        {
                            Directory.Move(backupDir, targetLibraryPath);
                        }
                    }
                    catch
                    {
                        throw new IOException(
                            $"Failed to publish staged Library directory and failed to restore previous Library backup retained at '{backupDir}'.");
                    }

                    throw;
                }

                DeleteDirectoryRobust(backupDir);
            }

            string primaryMechanism = cowMechanism ?? fallbackMechanism ?? NativeCopyOnWriteFileCloner.FallbackMechanism;
            return new LibraryCloneResult(
                sourceLibraryPath,
                targetLibraryPath,
                cowCount,
                fallbackCount,
                recreatedSymlinks,
                excludedCount,
                skippedExternalLinks,
                primaryMechanism,
                sourceEditorRunning);
        }
        finally
        {
            if (Directory.Exists(stageDir))
            {
                DeleteDirectoryRobust(stageDir);
            }
        }
    }

    private void HandleLinkEntry(
        FileSystemInfo entry,
        bool isDirectory,
        string dstPath,
        string sourceLibraryFull,
        string sourceLibraryCanonical,
        CancellationToken cancellationToken,
        ref int cowCount,
        ref int fallbackCount,
        ref int recreatedSymlinks,
        ref int skippedExternalLinks,
        ref string? cowMechanism,
        ref string? fallbackMechanism)
    {
        string? linkTarget = entry.LinkTarget;
        if (!string.IsNullOrEmpty(linkTarget) && !RealPathResolver.IsPathRootedCrossPlatform(linkTarget))
        {
            string? parentDir = Path.GetDirectoryName(entry.FullName);
            if (!string.IsNullOrEmpty(parentDir))
            {
                string lexicalTarget = Path.GetFullPath(Path.Combine(parentDir, linkTarget));
                string canonicalTarget = RealPathResolver.Normalize(lexicalTarget);
                if (IsWithinDirectory(lexicalTarget, sourceLibraryFull) &&
                    IsWithinDirectory(canonicalTarget, sourceLibraryCanonical))
                {
                    try
                    {
                        if (isDirectory)
                        {
                            Directory.CreateSymbolicLink(dstPath, linkTarget);
                        }
                        else
                        {
                            File.CreateSymbolicLink(dstPath, linkTarget);
                        }

                        recreatedSymlinks++;
                        return;
                    }
                    catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
                    {
                        // Windows without symlink privilege: materialize file targets if possible, skip directory links.
                    }
                }
            }
        }

        if (!isDirectory)
        {
            string? resolvedFile = ResolveExistingFileTarget(entry.FullName);
            if (resolvedFile != null)
            {
                FileCloneOutcome outcome = _fileCloner.CloneFile(resolvedFile, dstPath, cancellationToken);
                RecordCloneOutcome(outcome, ref cowCount, ref fallbackCount, ref cowMechanism, ref fallbackMechanism);
                return;
            }
        }

        skippedExternalLinks++;
    }

    private static string? ResolveExistingFileTarget(string linkPath)
    {
        try
        {
            FileSystemInfo? target = File.ResolveLinkTarget(linkPath, returnFinalTarget: true);
            if (target != null && File.Exists(target.FullName))
            {
                return target.FullName;
            }

            if (File.Exists(linkPath))
            {
                string canonical = RealPathResolver.Normalize(linkPath);
                if (File.Exists(canonical))
                {
                    return canonical;
                }
            }
        }
        catch
        {
            // Broken or inaccessible link target.
        }

        return null;
    }

    private static bool IsWithinDirectory(string candidatePath, string directoryRoot)
    {
        string normCandidate = RealPathResolver.TrimTrailingSeparators(candidatePath).Replace('\\', '/');
        string normRoot = RealPathResolver.TrimTrailingSeparators(directoryRoot).Replace('\\', '/');
        return normCandidate.Equals(normRoot, RealPathResolver.PathComparison) ||
               normCandidate.StartsWith(normRoot + "/", RealPathResolver.PathComparison);
    }

    private static void RecordCloneOutcome(
        FileCloneOutcome outcome,
        ref int cowCount,
        ref int fallbackCount,
        ref string? cowMechanism,
        ref string? fallbackMechanism)
    {
        if (outcome.Method == FileCloneMethod.CopyOnWrite)
        {
            cowCount++;
            cowMechanism ??= outcome.Mechanism;
        }
        else
        {
            fallbackCount++;
            fallbackMechanism ??= outcome.Mechanism;
        }
    }

    private static void EnsureTargetNotLocked(string targetProjectRoot)
    {
        string tempDir = Path.Combine(targetProjectRoot, IpcFileNames.TempDirectory);
        string[] lockCandidates =
        {
            Path.Combine(tempDir, "UnityLockfile"),
            Path.Combine(tempDir, "UnityLockFile"),
            Path.Combine(tempDir, "unity_lean_mcp_startup.lock")
        };

        foreach (string candidate in lockCandidates)
        {
            if (File.Exists(candidate) && FileIoRetryHelper.IsFileLocked(candidate))
            {
                throw new InvalidOperationException(
                    $"Target Unity project appears to be open or starting (held lockfile '{candidate}'). Close Unity in the target worktree before hydrating 'Library/'.");
            }
        }
    }

    private static bool DoesSourceEditorAppearRunning(string sourceProjectRoot)
    {
        if (File.Exists(Path.Combine(sourceProjectRoot, "Library", "EditorInstance.json")))
        {
            return true;
        }

        string tempDir = Path.Combine(sourceProjectRoot, IpcFileNames.TempDirectory);
        string[] lockCandidates =
        {
            Path.Combine(tempDir, "UnityLockfile"),
            Path.Combine(tempDir, "UnityLockFile")
        };

        foreach (string candidate in lockCandidates)
        {
            if (File.Exists(candidate) && FileIoRetryHelper.IsFileLocked(candidate))
            {
                return true;
            }
        }

        return false;
    }

    internal static void DeleteDirectoryRobust(string directoryPath)
    {
        try
        {
            if (!Directory.Exists(directoryPath))
            {
                return;
            }

            ClearReadOnlyAttributesRecursive(directoryPath);
            Directory.Delete(directoryPath, recursive: true);
        }
        catch
        {
            // Best-effort cleanup; never hide the primary operation outcome.
        }
    }

    private static void ClearReadOnlyAttributesRecursive(string rootDirectory)
    {
        var enumOptions = new EnumerationOptions
        {
            AttributesToSkip = FileAttributes.None,
            IgnoreInaccessible = true,
            RecurseSubdirectories = false,
            ReturnSpecialDirectories = false
        };

        var stack = new Stack<string>();
        stack.Push(rootDirectory);

        while (stack.Count > 0)
        {
            string current = stack.Pop();
            try
            {
                FileAttributes dirAttrs = File.GetAttributes(current);
                if ((dirAttrs & FileAttributes.ReadOnly) != 0)
                {
                    File.SetAttributes(current, dirAttrs & ~FileAttributes.ReadOnly);
                }

                if ((dirAttrs & FileAttributes.ReparsePoint) != 0)
                {
                    continue;
                }

                foreach (FileSystemInfo entry in new DirectoryInfo(current).EnumerateFileSystemInfos("*", enumOptions))
                {
                    try
                    {
                        FileAttributes attrs = entry.Attributes;
                        if ((attrs & FileAttributes.ReparsePoint) != 0 || entry.LinkTarget != null)
                        {
                            continue;
                        }

                        if ((attrs & FileAttributes.ReadOnly) != 0)
                        {
                            File.SetAttributes(entry.FullName, attrs & ~FileAttributes.ReadOnly);
                        }

                        if ((attrs & FileAttributes.Directory) != 0)
                        {
                            stack.Push(entry.FullName);
                        }
                    }
                    catch
                    {
                        // Best-effort attribute clearing.
                    }
                }
            }
            catch
            {
                // Best-effort attribute clearing.
            }
        }
    }
}
