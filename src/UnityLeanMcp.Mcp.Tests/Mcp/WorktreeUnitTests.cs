using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using UnityLeanMcp.Mcp.Worktree;
using Xunit;

namespace UnityLeanMcp.Mcp.Tests;

[Trait("Category", "Unit")]
public sealed class WorktreeUnitTests : IDisposable
{
    private readonly string _tempRoot;

    public WorktreeUnitTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "UnityLeanMcp_WorktreeUnit_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        UnityLibraryCloner.DeleteDirectoryRobust(_tempRoot);
    }

    // --- CLI parsing tests ---

    [Fact]
    public void TryParseAddArgs_ValidOptionsInAnyOrder_ParsesCorrectly()
    {
        bool ok = WorktreeCli.TryParseAddArgs(
            new[] { "--skip-lfs", "-p", "src/MyGame", "--source=/repo/main", "../new-wt", "-b", "feat/x", "main" },
            _tempRoot,
            out WorktreeAddOptions? options,
            out string? error);

        Assert.True(ok, error);
        Assert.NotNull(options);
        Assert.Equal("../new-wt", options!.TargetPath);
        Assert.Equal("main", options.Commitish);
        Assert.Equal("feat/x", options.NewBranch);
        Assert.False(options.ForceNewBranch);
        Assert.False(options.Detach);
        Assert.Equal("/repo/main", options.SourcePath);
        Assert.Equal("src/MyGame", options.ProjectPath);
        Assert.True(options.SkipLfs);
        Assert.Equal(_tempRoot, options.WorkingDirectory);
    }

    [Fact]
    public void TryParseAddArgs_ForceBranchAndInlineForms_ParsesCorrectly()
    {
        bool ok = WorktreeCli.TryParseAddArgs(
            new[] { "-B=feat/reset", "-s", "/src", "--project=Game", "--", "-dash-dir" },
            _tempRoot,
            out WorktreeAddOptions? options,
            out string? error);

        Assert.True(ok, error);
        Assert.NotNull(options);
        Assert.Equal("-dash-dir", options!.TargetPath);
        Assert.Equal("feat/reset", options.NewBranch);
        Assert.True(options.ForceNewBranch);
        Assert.Equal("/src", options.SourcePath);
        Assert.Equal("Game", options.ProjectPath);
    }

    [Fact]
    public void TryParseAddArgs_DetachOption_ParsesCorrectly()
    {
        bool ok = WorktreeCli.TryParseAddArgs(
            new[] { "--detach", "../wt", "HEAD~1" },
            _tempRoot,
            out WorktreeAddOptions? options,
            out string? error);

        Assert.True(ok, error);
        Assert.NotNull(options);
        Assert.True(options!.Detach);
        Assert.Null(options.NewBranch);
        Assert.Equal("HEAD~1", options.Commitish);
    }

    [Theory]
    [InlineData(new object[] { new string[0] })]
    [InlineData(new object[] { new[] { "a", "b", "c" } })]
    [InlineData(new object[] { new[] { "wt", "-b", "foo", "-B", "bar" } })]
    [InlineData(new object[] { new[] { "wt", "-B", "bar", "-b", "foo" } })]
    [InlineData(new object[] { new[] { "wt", "--detach", "-b", "foo" } })]
    [InlineData(new object[] { new[] { "wt", "-d", "-B", "foo" } })]
    [InlineData(new object[] { new[] { "wt", "--unknown" } })]
    [InlineData(new object[] { new[] { "wt", "--source" } })]
    [InlineData(new object[] { new[] { "wt", "--project=" } })]
    [InlineData(new object[] { new[] { "wt", "-b", "  " } })]
    public void TryParseAddArgs_InvalidCombinations_ReturnsFalse(string[] args)
    {
        bool ok = WorktreeCli.TryParseAddArgs(args, _tempRoot, out WorktreeAddOptions? options, out string? error);
        Assert.False(ok);
        Assert.Null(options);
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Fact]
    public void TryParseHydrateArgs_DefaultsAndFlags_ParsesCorrectly()
    {
        Assert.True(WorktreeCli.TryParseHydrateArgs(Array.Empty<string>(), _tempRoot, out WorktreeHydrateOptions? defaults, out string? err1), err1);
        Assert.Null(defaults!.TargetPath);
        Assert.Null(defaults.SourcePath);
        Assert.Null(defaults.ProjectPath);
        Assert.False(defaults.Force);
        Assert.False(defaults.SkipLfs);

        Assert.True(WorktreeCli.TryParseHydrateArgs(
            new[] { "--target", "../target", "-s=/source", "--project=Unity", "--force", "--skip-lfs" },
            _tempRoot,
            out WorktreeHydrateOptions? explicitOpts,
            out string? err2), err2);
        Assert.Equal("../target", explicitOpts!.TargetPath);
        Assert.Equal("/source", explicitOpts.SourcePath);
        Assert.Equal("Unity", explicitOpts.ProjectPath);
        Assert.True(explicitOpts.Force);
        Assert.True(explicitOpts.SkipLfs);

        Assert.True(WorktreeCli.TryParseHydrateArgs(
            new[] { "../pos-target" },
            _tempRoot,
            out WorktreeHydrateOptions? positionalOpts,
            out string? err3), err3);
        Assert.Equal("../pos-target", positionalOpts!.TargetPath);
    }

    [Theory]
    [InlineData(new object[] { new[] { "pos", "--target", "flag" } })]
    [InlineData(new object[] { new[] { "pos1", "pos2" } })]
    [InlineData(new object[] { new[] { "--bad-flag" } })]
    [InlineData(new object[] { new[] { "-t" } })]
    [InlineData(new object[] { new[] { "--source=" } })]
    public void TryParseHydrateArgs_InvalidCombinations_ReturnsFalse(string[] args)
    {
        bool ok = WorktreeCli.TryParseHydrateArgs(args, _tempRoot, out WorktreeHydrateOptions? options, out string? error);
        Assert.False(ok);
        Assert.Null(options);
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    // --- CopyOnWriteFileCloner tests ---

    [Fact]
    public void NativeCopyOnWriteFileCloner_ClonesZeroSmallAndMultiClusterFilesIndependently()
    {
        var cloner = new NativeCopyOnWriteFileCloner();
        int[] sizes = { 0, 17, 4096, 4097, 65536 + 333 };

        foreach (int size in sizes)
        {
            string src = Path.Combine(_tempRoot, $"src_{size}.bin");
            string dst = Path.Combine(_tempRoot, $"dst_{size}.bin");
            byte[] data = new byte[size];
            new Random(size + 42).NextBytes(data);
            File.WriteAllBytes(src, data);
            var expectedTime = new DateTime(2025, 6, 15, 10, 20, 30, DateTimeKind.Utc);
            File.SetLastWriteTimeUtc(src, expectedTime);

            cloner.CloneFile(src, dst);

            Assert.True(File.Exists(dst));
            Assert.Equal(data, File.ReadAllBytes(dst));
            Assert.InRange(Math.Abs((File.GetLastWriteTimeUtc(dst) - expectedTime).TotalSeconds), 0, 2);

            if (size > 0)
            {
                byte[] mutated = File.ReadAllBytes(dst);
                mutated[0] ^= 0xFF;
                File.WriteAllBytes(dst, mutated);
                Assert.Equal(data, File.ReadAllBytes(src));
            }
        }
    }

    [Fact]
    public void NativeCopyOnWriteFileCloner_OnUnix_PreservesExecutableMode()
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            return;
        }

        string src = Path.Combine(_tempRoot, "tool.sh");
        string dst = Path.Combine(_tempRoot, "tool_clone.sh");
        File.WriteAllText(src, "#!/bin/sh\necho hi\n");
        UnixFileMode expectedMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                                    UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                                    UnixFileMode.OtherRead | UnixFileMode.OtherExecute;
        File.SetUnixFileMode(src, expectedMode);

        new NativeCopyOnWriteFileCloner().CloneFile(src, dst);

        Assert.Equal(expectedMode, File.GetUnixFileMode(dst));
    }

    [Theory]
    [InlineData(0, 4096, 0)]
    [InlineData(1, 4096, 4096)]
    [InlineData(4096, 4096, 4096)]
    [InlineData(4097, 4096, 8192)]
    [InlineData(1, 65536, 65536)]
    [InlineData(65536, 65536, 65536)]
    [InlineData(65537, 65536, 131072)]
    public void ComputeAlignedLength_AlignsToClusterBoundary(long fileLength, long clusterSize, long expected)
    {
        Assert.Equal(expected, NativeCopyOnWriteFileCloner.ComputeAlignedLength(fileLength, clusterSize));
    }

    [Fact]
    public void ComputeExtentChunks_SplitsAboveChunkLimit()
    {
        Assert.Empty(NativeCopyOnWriteFileCloner.ComputeExtentChunks(0, 1024));

        long fiveGiB = 5L * 1024 * 1024 * 1024;
        IReadOnlyList<(long Offset, long ByteCount)> chunks = NativeCopyOnWriteFileCloner.ComputeExtentChunks(fiveGiB);
        Assert.Equal(5, chunks.Count);
        Assert.Equal(0, chunks[0].Offset);
        Assert.Equal(1L << 30, chunks[0].ByteCount);
        Assert.Equal(4L * (1L << 30), chunks[4].Offset);
        Assert.Equal(1L << 30, chunks[4].ByteCount);

        IReadOnlyList<(long Offset, long ByteCount)> uneven = NativeCopyOnWriteFileCloner.ComputeExtentChunks(10000, 4096);
        Assert.Equal(new[] { (0L, 4096L), (4096L, 4096L), (8192L, 1808L) }, uneven);
    }

    [Theory]
    [InlineData(45, true)]   // macOS ENOTSUP
    [InlineData(102, true)]  // macOS EOPNOTSUPP
    [InlineData(18, true)]   // macOS EXDEV
    [InlineData(78, true)]   // macOS ENOSYS
    [InlineData(13, false)]  // EACCES
    public void IsCowUnsupportedErrno_MacOs(int errno, bool expected)
    {
        Assert.Equal(expected, NativeCopyOnWriteFileCloner.IsCowUnsupportedErrno(errno, OSPlatform.OSX));
    }

    [Theory]
    [InlineData(95, true)]   // Linux EOPNOTSUPP
    [InlineData(18, true)]   // Linux EXDEV
    [InlineData(38, true)]   // Linux ENOSYS
    [InlineData(13, false)]  // EACCES
    public void IsCowUnsupportedErrno_Linux(int errno, bool expected)
    {
        Assert.Equal(expected, NativeCopyOnWriteFileCloner.IsCowUnsupportedErrno(errno, OSPlatform.Linux));
    }

    [Theory]
    [InlineData(1, true)]    // ERROR_INVALID_FUNCTION
    [InlineData(17, true)]   // ERROR_NOT_SAME_DEVICE
    [InlineData(50, true)]   // ERROR_NOT_SUPPORTED
    [InlineData(5, false)]   // ERROR_ACCESS_DENIED
    public void IsCowUnsupportedErrno_Windows(int errno, bool expected)
    {
        Assert.Equal(expected, NativeCopyOnWriteFileCloner.IsCowUnsupportedErrno(errno, OSPlatform.Windows));
    }

    // --- Exclusion rules & UnityLibraryCloner tests ---

    [Theory]
    [InlineData("UnityLeanMcp", true)]
    [InlineData("unityleanmcp/cache", true)]
    [InlineData("Temp", true)]
    [InlineData("Temp/sub", true)]
    [InlineData("Logs", true)]
    [InlineData("logs/editor", true)]
    [InlineData("PackageCache/com.foo/Temp", false)]
    [InlineData("Artifacts", false)]
    [InlineData("ScriptAssemblies", false)]
    public void UnityLibraryExclusionRules_IsExcludedDirectory(string relPath, bool expected)
    {
        Assert.Equal(expected, UnityLibraryExclusionRules.IsExcludedDirectory(relPath));
    }

    [Theory]
    [InlineData("EditorInstance.json", true)]
    [InlineData("editorinstance.json", true)]
    [InlineData("ArtifactDB-lock", true)]
    [InlineData("SourceAssetDB-lock", true)]
    [InlineData("Temp/state.json", true)]
    [InlineData("UnityLeanMcp/session.json", true)]
    [InlineData("Logs/prev.log", true)]
    [InlineData("sub/UnityLockfile", true)]
    [InlineData("sub/UnityLockFile", true)]
    [InlineData("nested/file.lock", true)]
    [InlineData("nested/file.lck", true)]
    [InlineData("nested/index.db-lock", true)]
    [InlineData("nested/editor.pid", true)]
    [InlineData("nested/ipc.sock", true)]
    [InlineData("nested/ipc.socket", true)]
    [InlineData("ArtifactDB", false)]
    [InlineData("SourceAssetDB", false)]
    [InlineData("PackageCache/com.pereviader.unityleanmcp@1.0.0/MCP~/UnityLeanMcp.Mcp.dll", false)]
    [InlineData("Artifacts/ab/cd", false)]
    [InlineData("ScriptAssemblies/Assembly-CSharp.dll", false)]
    public void UnityLibraryExclusionRules_IsExcludedFile(string relPath, bool expected)
    {
        Assert.Equal(expected, UnityLibraryExclusionRules.IsExcludedFile(relPath));
    }

    [Fact]
    public void UnityLibraryCloner_ExcludesVolatileStatePreservesCachesAndEmptyDirs()
    {
        string sourceProject = CreateUnityProject("source");
        string targetProject = CreateUnityProject("target");

        // Included items
        WriteFile(Path.Combine(sourceProject, "Library", "ArtifactDB"), "artifact-db");
        WriteFile(Path.Combine(sourceProject, "Library", "SourceAssetDB"), "source-db");
        WriteFile(Path.Combine(sourceProject, "Library", "PackageCache", "com.example@1.0.0", "package.json"), "{}");
        WriteFile(Path.Combine(sourceProject, "Library", "Artifacts", "aa", "blob"), "blob");
        WriteFile(Path.Combine(sourceProject, "Library", "ScriptAssemblies", "Game.dll"), "dll");
        WriteFile(Path.Combine(sourceProject, "Library", "Bee", "dag.bin"), "dag");
        Directory.CreateDirectory(Path.Combine(sourceProject, "Library", "EmptySubDir"));

        // Excluded items inside Library/
        WriteFile(Path.Combine(sourceProject, "Library", "EditorInstance.json"), "{\"process_id\":123}");
        WriteFile(Path.Combine(sourceProject, "Library", "ArtifactDB-lock"), "lock");
        WriteFile(Path.Combine(sourceProject, "Library", "SourceAssetDB-lock"), "lock");
        WriteFile(Path.Combine(sourceProject, "Library", "UnityLeanMcp", "state.json"), "state");
        WriteFile(Path.Combine(sourceProject, "Library", "Temp", "tmp.dat"), "tmp");
        WriteFile(Path.Combine(sourceProject, "Library", "Logs", "log.txt"), "log");
        WriteFile(Path.Combine(sourceProject, "Library", "Sub", "UnityLockfile"), "lock");
        WriteFile(Path.Combine(sourceProject, "Library", "Sub", "UnityLockFile"), "lock");
        WriteFile(Path.Combine(sourceProject, "Library", "Sub", "a.lock"), "lock");
        WriteFile(Path.Combine(sourceProject, "Library", "Sub", "b.lck"), "lock");
        WriteFile(Path.Combine(sourceProject, "Library", "Sub", "c.db-lock"), "lock");
        WriteFile(Path.Combine(sourceProject, "Library", "Sub", "d.pid"), "lock");
        WriteFile(Path.Combine(sourceProject, "Library", "Sub", "e.sock"), "lock");
        WriteFile(Path.Combine(sourceProject, "Library", "Sub", "f.socket"), "lock");

        // Sibling volatile dirs must never be copied
        WriteFile(Path.Combine(sourceProject, "Temp", "unity_lean_mcp_port.txt"), "12345");
        WriteFile(Path.Combine(sourceProject, "Logs", "Editor.log"), "hello");

        LibraryCloneResult result = new UnityLibraryCloner().CloneLibrary(sourceProject, targetProject, force: false);

        Assert.True(result.SourceEditorAppearedRunning);
        Assert.Equal(6, result.ClonedWithCowCount + result.CopiedFallbackCount);
        Assert.True(result.ExcludedCount >= 13);

        Assert.True(File.Exists(Path.Combine(targetProject, "Library", "ArtifactDB")));
        Assert.True(File.Exists(Path.Combine(targetProject, "Library", "SourceAssetDB")));
        Assert.True(File.Exists(Path.Combine(targetProject, "Library", "PackageCache", "com.example@1.0.0", "package.json")));
        Assert.True(File.Exists(Path.Combine(targetProject, "Library", "Artifacts", "aa", "blob")));
        Assert.True(File.Exists(Path.Combine(targetProject, "Library", "ScriptAssemblies", "Game.dll")));
        Assert.True(File.Exists(Path.Combine(targetProject, "Library", "Bee", "dag.bin")));
        Assert.True(Directory.Exists(Path.Combine(targetProject, "Library", "EmptySubDir")));

        Assert.False(File.Exists(Path.Combine(targetProject, "Library", "EditorInstance.json")));
        Assert.False(File.Exists(Path.Combine(targetProject, "Library", "ArtifactDB-lock")));
        Assert.False(File.Exists(Path.Combine(targetProject, "Library", "SourceAssetDB-lock")));
        Assert.False(Directory.Exists(Path.Combine(targetProject, "Library", "UnityLeanMcp")));
        Assert.False(Directory.Exists(Path.Combine(targetProject, "Library", "Temp")));
        Assert.False(Directory.Exists(Path.Combine(targetProject, "Library", "Logs")));
        Assert.False(File.Exists(Path.Combine(targetProject, "Library", "Sub", "a.lock")));
        Assert.False(File.Exists(Path.Combine(targetProject, "Library", "Sub", "f.socket")));
        Assert.False(Directory.Exists(Path.Combine(targetProject, "Temp")));
        Assert.False(Directory.Exists(Path.Combine(targetProject, "Logs")));
    }

    [Fact]
    public void UnityLibraryCloner_RefusesOverwriteWithoutForce_AndRollsBackOnFailure()
    {
        string sourceProject = CreateUnityProject("source_rb");
        string targetProject = CreateUnityProject("target_rb");
        WriteFile(Path.Combine(sourceProject, "Library", "file1.txt"), "new1");
        WriteFile(Path.Combine(sourceProject, "Library", "file2.txt"), "new2");
        WriteFile(Path.Combine(targetProject, "Library", "existing.txt"), "keep-me");

        var cloner = new UnityLibraryCloner();
        InvalidOperationException noForce = Assert.Throws<InvalidOperationException>(
            () => cloner.CloneLibrary(sourceProject, targetProject, force: false));
        Assert.Contains("--force", noForce.Message);

        var failingCloner = new UnityLibraryCloner(new FailingAfterOneFileCloner());
        Assert.Throws<IOException>(() => failingCloner.CloneLibrary(sourceProject, targetProject, force: true));

        Assert.Equal("keep-me", File.ReadAllText(Path.Combine(targetProject, "Library", "existing.txt")));
        Assert.Empty(Directory.GetDirectories(targetProject, ".unity-lean-mcp-library-*"));

        cloner.CloneLibrary(sourceProject, targetProject, force: true);
        Assert.False(File.Exists(Path.Combine(targetProject, "Library", "existing.txt")));
        Assert.Equal("new1", File.ReadAllText(Path.Combine(targetProject, "Library", "file1.txt")));
        Assert.Equal("new2", File.ReadAllText(Path.Combine(targetProject, "Library", "file2.txt")));
    }

    [Fact]
    public void UnityLibraryCloner_WhenTargetLockHeld_RefusesEvenWithForce()
    {
        string sourceProject = CreateUnityProject("source_lock");
        string targetProject = CreateUnityProject("target_lock");
        WriteFile(Path.Combine(sourceProject, "Library", "ArtifactDB"), "data");
        string lockPath = Path.Combine(targetProject, "Temp", "unity_lean_mcp_startup.lock");
        Directory.CreateDirectory(Path.GetDirectoryName(lockPath)!);

        using var heldLock = new FileStream(lockPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        var cloner = new UnityLibraryCloner();

        InvalidOperationException ex = Assert.Throws<InvalidOperationException>(
            () => cloner.CloneLibrary(sourceProject, targetProject, force: true));
        Assert.Contains("lock", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void UnityLibraryCloner_WhenSourceEqualsTarget_Throws()
    {
        string project = CreateUnityProject("same");
        WriteFile(Path.Combine(project, "Library", "ArtifactDB"), "data");

        Assert.Throws<InvalidOperationException>(
            () => new UnityLibraryCloner().CloneLibrary(project, project, force: true));
    }

    [Fact]
    public void UnityLibraryCloner_HandlesInternalAndExternalSymlinksSafely()
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            return;
        }

        string sourceProject = CreateUnityProject("source_sym");
        string targetProject = CreateUnityProject("target_sym");
        string externalDir = Path.Combine(_tempRoot, "external_dir");
        string externalFile = Path.Combine(externalDir, "ext.txt");
        WriteFile(externalFile, "external-content");
        WriteFile(Path.Combine(sourceProject, "Library", "Real", "data.txt"), "internal-content");

        Directory.CreateDirectory(Path.Combine(sourceProject, "Library", "Links"));
        File.CreateSymbolicLink(Path.Combine(sourceProject, "Library", "Links", "internal_link.txt"), "../Real/data.txt");
        File.CreateSymbolicLink(Path.Combine(sourceProject, "Library", "Links", "external_file_link.txt"), externalFile);
        Directory.CreateSymbolicLink(Path.Combine(sourceProject, "Library", "Links", "external_dir_link"), externalDir);

        LibraryCloneResult result = new UnityLibraryCloner().CloneLibrary(sourceProject, targetProject, force: false);

        string targetInternalLink = Path.Combine(targetProject, "Library", "Links", "internal_link.txt");
        string targetExternalFile = Path.Combine(targetProject, "Library", "Links", "external_file_link.txt");
        string targetExternalDir = Path.Combine(targetProject, "Library", "Links", "external_dir_link");

        Assert.Equal(1, result.RecreatedRelativeSymlinkCount);
        Assert.Equal(1, result.SkippedExternalLinkCount);
        Assert.Equal("../Real/data.txt", new FileInfo(targetInternalLink).LinkTarget);
        Assert.Null(new FileInfo(targetExternalFile).LinkTarget);
        Assert.Equal("external-content", File.ReadAllText(targetExternalFile));
        Assert.False(Directory.Exists(targetExternalDir));
    }

    [Fact]
    public void UnityLibraryCloner_OnCancellation_CleansUpStagingDirectory()
    {
        string sourceProject = CreateUnityProject("source_cancel");
        string targetProject = CreateUnityProject("target_cancel");
        WriteFile(Path.Combine(sourceProject, "Library", "a.txt"), "a");
        WriteFile(Path.Combine(sourceProject, "Library", "b.txt"), "b");

        using var cts = new CancellationTokenSource();
        var cloner = new UnityLibraryCloner(new CancelingAfterOneFileCloner(cts));

        Assert.ThrowsAny<OperationCanceledException>(
            () => cloner.CloneLibrary(sourceProject, targetProject, force: false, cts.Token));
        Assert.False(Directory.Exists(Path.Combine(targetProject, "Library")));
        Assert.Empty(Directory.GetDirectories(targetProject, ".unity-lean-mcp-library-*"));
    }

    // --- GitWorktreeClient porcelain parsing tests ---

    [Fact]
    public void ParseWorktreeListPorcelain_HandlesMainLinkedBarePrunableAndSpaces()
    {
        string porcelain =
            "worktree /repos/main repo\r\n" +
            "HEAD 1111111111111111111111111111111111111111\r\n" +
            "branch refs/heads/main\r\n" +
            "\r\n" +
            "worktree /repos/bare.git\n" +
            "bare\n" +
            "\n" +
            "worktree /repos/stale\n" +
            "HEAD 2222222222222222222222222222222222222222\n" +
            "detached\n" +
            "prunable gitdir file points to non-existent location\n" +
            "\n" +
            "worktree /repos/feature\n" +
            "HEAD 3333333333333333333333333333333333333333\n" +
            "branch refs/heads/feat/test\n";

        IReadOnlyList<GitWorktreeEntry> entries = GitWorktreeClient.ParseWorktreeListPorcelain(porcelain);
        Assert.Equal(4, entries.Count);
        Assert.Equal(Path.GetFullPath("/repos/main repo"), entries[0].Path);
        Assert.Equal("refs/heads/main", entries[0].Branch);
        Assert.False(entries[0].IsBare);
        Assert.True(entries[1].IsBare);
        Assert.True(entries[2].IsPrunable);
        Assert.Null(entries[2].Branch);
        Assert.Equal("refs/heads/feat/test", entries[3].Branch);
    }

    // --- GitLfsHydrator tests ---

    [Theory]
    [InlineData("*.psd filter=lfs diff=lfs merge=lfs -text", true)]
    [InlineData("\"Assets/My Art/*.png\" filter=lfs -text", true)]
    [InlineData("# *.psd filter=lfs\n*.txt text", false)]
    [InlineData("*.bin -filter=lfs", false)]
    [InlineData("*.bin !filter", false)]
    [InlineData("*.cs diff=csharp", false)]
    public void ContainsLfsFilterAttribute_ParsesGitAttributesCorrectly(string content, bool expected)
    {
        Assert.Equal(expected, GitLfsHydrator.ContainsLfsFilterAttribute(content));
    }

    [Fact]
    public void ParseLsFilesLong_PreservesSpacesInPaths()
    {
        string output =
            "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef * Assets/My Textures/hero image.psd\n" +
            "fedcba9876543210fedcba9876543210fedcba9876543210fedcba9876543210 - Assets/Audio/theme song.wav\r\n";

        IReadOnlyList<GitLfsFileEntry> entries = GitLfsHydrator.ParseLsFilesLong(output);
        Assert.Equal(2, entries.Count);
        Assert.True(entries[0].IsHydrated);
        Assert.Equal("Assets/My Textures/hero image.psd", entries[0].RelativePath);
        Assert.False(entries[1].IsHydrated);
        Assert.Equal("Assets/Audio/theme song.wav", entries[1].RelativePath);
    }

    [Fact]
    public async Task GitLfsHydrator_SkipOption_DoesNotInvokeGitLfs()
    {
        var runner = new FakeProcessRunner();
        var hydrator = new GitLfsHydrator(runner, new GitWorktreeClient(runner));

        GitLfsHydrationResult result = await hydrator.HydrateAsync(_tempRoot, null, null, skipLfs: true);

        Assert.Equal(GitLfsHydrationStatus.SkippedByOption, result.Status);
        Assert.Empty(runner.Calls);
    }

    [Fact]
    public async Task GitLfsHydrator_NonLfsRepo_ReturnsNotDetectedWithoutCallingGitLfs()
    {
        var runner = new FakeProcessRunner();
        runner.Enqueue("ls-files", new ExternalProcessResult(0, string.Empty, string.Empty));
        var hydrator = new GitLfsHydrator(runner, new GitWorktreeClient(runner));

        GitLfsHydrationResult result = await hydrator.HydrateAsync(_tempRoot, null, null, skipLfs: false);

        Assert.Equal(GitLfsHydrationStatus.NotDetected, result.Status);
        Assert.DoesNotContain(runner.Calls, c => c.Args.Contains("lfs"));
    }

    [Fact]
    public async Task GitLfsHydrator_MissingGitLfsBinary_ThrowsActionableError()
    {
        WriteFile(Path.Combine(_tempRoot, ".lfsconfig"), "[lfs]\nurl = https://example.com\n");
        var runner = new FakeProcessRunner();
        runner.Enqueue("lfs version", new ExternalProcessResult(1, string.Empty, "git: 'lfs' is not a git command."));
        var hydrator = new GitLfsHydrator(runner, new GitWorktreeClient(runner));

        InvalidOperationException ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => hydrator.HydrateAsync(_tempRoot, null, null, skipLfs: false));
        Assert.Contains("git-lfs", ex.Message);
        Assert.Contains("--skip-lfs", ex.Message);
    }

    [Fact]
    public async Task GitLfsHydrator_AlreadyHydrated_SkipsCheckoutAndPull()
    {
        WriteFile(Path.Combine(_tempRoot, ".gitattributes"), "*.bin filter=lfs -text\n");
        var runner = new FakeProcessRunner();
        runner.Enqueue("ls-files", new ExternalProcessResult(0, ".gitattributes\0", string.Empty));
        runner.Enqueue("lfs version", new ExternalProcessResult(0, "git-lfs/3.5.1\n", string.Empty));
        runner.Enqueue("lfs ls-files", new ExternalProcessResult(0, "0123456789abcdef * Assets/a.bin\n", string.Empty));
        var hydrator = new GitLfsHydrator(runner, new GitWorktreeClient(runner));

        GitLfsHydrationResult result = await hydrator.HydrateAsync(_tempRoot, null, null, skipLfs: false);

        Assert.Equal(GitLfsHydrationStatus.AlreadyHydrated, result.Status);
        Assert.Equal(1, result.TotalLfsFiles);
        Assert.DoesNotContain(runner.Calls, c => c.Args.Contains("checkout") || c.Args.Contains("pull"));
    }

    [Fact]
    public async Task GitLfsHydrator_HydratesFromLocalCacheAndSeedsCrossRepoObjects()
    {
        string oid = "abcdef0123456789abcdef0123456789abcdef0123456789abcdef0123456789";
        string sourceGitCommon = Path.Combine(_tempRoot, "src_common");
        string targetGitCommon = Path.Combine(_tempRoot, "dst_common");
        WriteFile(Path.Combine(_tempRoot, ".gitattributes"), "*.bin filter=lfs -text\n");
        WriteFile(Path.Combine(sourceGitCommon, "lfs", "objects", "ab", "cd", oid), "lfs-object-bytes");

        var runner = new FakeProcessRunner();
        runner.Enqueue("ls-files", new ExternalProcessResult(0, ".gitattributes\0", string.Empty));
        runner.Enqueue("lfs version", new ExternalProcessResult(0, "git-lfs/3.5.1\n", string.Empty));
        runner.Enqueue("lfs ls-files", new ExternalProcessResult(0, $"{oid} - Assets/a.bin\n", string.Empty));
        runner.Enqueue("lfs checkout", new ExternalProcessResult(0, string.Empty, string.Empty));
        runner.Enqueue("lfs ls-files", new ExternalProcessResult(0, $"{oid} * Assets/a.bin\n", string.Empty));
        var hydrator = new GitLfsHydrator(runner, new GitWorktreeClient(runner));

        GitLfsHydrationResult result = await hydrator.HydrateAsync(_tempRoot, targetGitCommon, sourceGitCommon, skipLfs: false);

        Assert.Equal(GitLfsHydrationStatus.HydratedFromLocalCache, result.Status);
        Assert.Equal(1, result.SeededFromSourceObjectsCount);
        Assert.True(File.Exists(Path.Combine(targetGitCommon, "lfs", "objects", "ab", "cd", oid)));
        FakeProcessCall checkoutCall = runner.Calls.Single(c => c.Args.Contains("checkout"));
        Assert.NotNull(checkoutCall.EnvOverrides);
        Assert.True(checkoutCall.EnvOverrides!.ContainsKey("GIT_LFS_SKIP_SMUDGE"));
        Assert.Null(checkoutCall.EnvOverrides["GIT_LFS_SKIP_SMUDGE"]);
        Assert.DoesNotContain(runner.Calls, c => c.Args.Contains("pull"));
    }

    [Fact]
    public async Task GitLfsHydrator_WhenPointersRemainAfterCheckout_FallsBackToPull()
    {
        string oid = "1122334455667788112233445566778811223344556677881122334455667788";
        string gitCommon = Path.Combine(_tempRoot, "common");
        WriteFile(Path.Combine(gitCommon, "info", "attributes"), "*.dat filter=lfs\n");

        var runner = new FakeProcessRunner();
        runner.Enqueue("ls-files", new ExternalProcessResult(0, string.Empty, string.Empty));
        runner.Enqueue("lfs version", new ExternalProcessResult(0, "git-lfs/3.5.1\n", string.Empty));
        runner.Enqueue("lfs ls-files", new ExternalProcessResult(0, $"{oid} - Assets/a.dat\n", string.Empty));
        runner.Enqueue("lfs checkout", new ExternalProcessResult(0, string.Empty, string.Empty));
        runner.Enqueue("lfs ls-files", new ExternalProcessResult(0, $"{oid} - Assets/a.dat\n", string.Empty));
        runner.Enqueue("lfs pull", new ExternalProcessResult(0, string.Empty, string.Empty));
        runner.Enqueue("lfs ls-files", new ExternalProcessResult(0, $"{oid} * Assets/a.dat\n", string.Empty));
        var hydrator = new GitLfsHydrator(runner, new GitWorktreeClient(runner));

        GitLfsHydrationResult result = await hydrator.HydrateAsync(_tempRoot, gitCommon, gitCommon, skipLfs: false);

        Assert.Equal(GitLfsHydrationStatus.HydratedWithRemotePull, result.Status);
        Assert.Contains(runner.Calls, c => c.Args.Contains("pull"));
    }

    [Fact]
    public async Task GitLfsHydrator_WhenPullFails_ThrowsWithDetails()
    {
        string oid = "deadbeefdeadbeefdeadbeefdeadbeefdeadbeefdeadbeefdeadbeefdeadbeef";
        WriteFile(Path.Combine(_tempRoot, ".gitattributes"), "*.dat filter=lfs\n");

        var runner = new FakeProcessRunner();
        runner.Enqueue("ls-files", new ExternalProcessResult(0, ".gitattributes\0", string.Empty));
        runner.Enqueue("lfs version", new ExternalProcessResult(0, "git-lfs/3.5.1\n", string.Empty));
        runner.Enqueue("lfs ls-files", new ExternalProcessResult(0, $"{oid} - Assets/a.dat\n", string.Empty));
        runner.Enqueue("lfs checkout", new ExternalProcessResult(0, string.Empty, string.Empty));
        runner.Enqueue("lfs ls-files", new ExternalProcessResult(0, $"{oid} - Assets/a.dat\n", string.Empty));
        runner.Enqueue("lfs pull", new ExternalProcessResult(2, string.Empty, "network offline"));
        var hydrator = new GitLfsHydrator(runner, new GitWorktreeClient(runner));

        InvalidOperationException ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => hydrator.HydrateAsync(_tempRoot, null, null, skipLfs: false));
        Assert.Contains("network offline", ex.Message);
    }

    private string CreateUnityProject(string name)
    {
        string projectDir = Path.Combine(_tempRoot, name);
        Directory.CreateDirectory(Path.Combine(projectDir, "Assets"));
        Directory.CreateDirectory(Path.Combine(projectDir, "ProjectSettings"));
        return projectDir;
    }

    private static void WriteFile(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    private sealed class FailingAfterOneFileCloner : IFileCloner
    {
        private int _calls;

        public FileCloneOutcome CloneFile(string sourcePath, string destinationPath, CancellationToken cancellationToken = default)
        {
            if (++_calls == 2)
            {
                throw new IOException("Simulated clone failure");
            }

            File.Copy(sourcePath, destinationPath);
            return new FileCloneOutcome(FileCloneMethod.StandardCopy, "fake");
        }
    }

    private sealed class CancelingAfterOneFileCloner : IFileCloner
    {
        private readonly CancellationTokenSource _cts;
        private int _calls;

        public CancelingAfterOneFileCloner(CancellationTokenSource cts)
        {
            _cts = cts;
        }

        public FileCloneOutcome CloneFile(string sourcePath, string destinationPath, CancellationToken cancellationToken = default)
        {
            File.Copy(sourcePath, destinationPath);
            if (++_calls == 1)
            {
                _cts.Cancel();
            }
            return new FileCloneOutcome(FileCloneMethod.StandardCopy, "fake");
        }
    }

    private sealed record FakeProcessCall(
        string FileName,
        IReadOnlyList<string> Args,
        string WorkingDirectory,
        IReadOnlyDictionary<string, string?>? EnvOverrides);

    private sealed class FakeProcessRunner : IExternalProcessRunner
    {
        private readonly Queue<(string Key, ExternalProcessResult Result)> _responses = new();
        public List<FakeProcessCall> Calls { get; } = new();

        public void Enqueue(string expectedKey, ExternalProcessResult result)
        {
            _responses.Enqueue((expectedKey, result));
        }

        public Task<ExternalProcessResult> RunAsync(
            string fileName,
            IReadOnlyList<string> arguments,
            string workingDirectory,
            IReadOnlyDictionary<string, string?>? environmentOverrides = null,
            CancellationToken cancellationToken = default)
        {
            Calls.Add(new FakeProcessCall(fileName, arguments.ToArray(), workingDirectory, environmentOverrides));
            if (_responses.Count == 0)
            {
                throw new InvalidOperationException($"Unexpected process call: {fileName} {string.Join(" ", arguments)}");
            }

            (string expectedKey, ExternalProcessResult result) = _responses.Dequeue();
            string joined = string.Join(" ", arguments);
            Assert.Contains(expectedKey, joined);
            return Task.FromResult(result);
        }
    }
}
