using System.Text;
using UnityLeanMcp;

namespace UnityLeanMcp.Mcp.Tests;

[Trait("Category", "Unit")]
public sealed class RealPathResolverTests : IDisposable
{
    private readonly string _baseDir = Path.Combine(Path.GetTempPath(), "realpath-containment-" + Guid.NewGuid().ToString("N"));
    private readonly string _projectRoot;
    private readonly string _siblingDir;
    private readonly string _siblingPrefixDir;
    private readonly string _projectFile;
    private readonly string _externalFile;
    private readonly string _siblingPrefixFile;

    public RealPathResolverTests()
    {
        _projectRoot = Path.Combine(_baseDir, "Project");
        _siblingDir = Path.Combine(_baseDir, "Other");
        _siblingPrefixDir = Path.Combine(_baseDir, "ProjectOther");

        Directory.CreateDirectory(Path.Combine(_projectRoot, "Assets", "Child"));
        Directory.CreateDirectory(_siblingDir);
        Directory.CreateDirectory(_siblingPrefixDir);

        _projectFile = Path.Combine(_projectRoot, "Assets", "Player.cs");
        _externalFile = Path.Combine(_siblingDir, "Foo.cs");
        _siblingPrefixFile = Path.Combine(_siblingPrefixDir, "Foo.cs");

        File.WriteAllText(_projectFile, "// project");
        File.WriteAllText(_externalFile, "// external");
        File.WriteAllText(_siblingPrefixFile, "// sibling prefix");
    }

    [Fact]
    public void TryResolveExistingPath_AllowsValidInProjectPaths()
    {
        Assert.True(RealPathResolver.TryResolveExistingPath("Assets/Player.cs", _projectRoot, out string relPath));
        Assert.Equal(Path.GetFullPath(_projectFile), relPath);

        Assert.True(RealPathResolver.TryResolveExistingPath("/Assets/Player.cs", _projectRoot, out string leadingSlashPath));
        Assert.Equal(Path.GetFullPath(_projectFile), leadingSlashPath);

        Assert.True(RealPathResolver.TryResolveExistingPath("Assets/Child/../Player.cs", _projectRoot, out string dotDotInProject));
        Assert.Equal(Path.GetFullPath(_projectFile), dotDotInProject);

        Assert.True(RealPathResolver.TryResolveExistingPath(_projectFile, _projectRoot, out string absInProject));
        Assert.Equal(Path.GetFullPath(_projectFile), absInProject);

        Assert.True(RealPathResolver.TryResolveExistingPath(".", _projectRoot, out string rootDot));
        Assert.Equal(Path.GetFullPath(_projectRoot), rootDot);

        Assert.True(RealPathResolver.TryResolveExistingPath("./", _projectRoot, out string rootDotSlash));
        Assert.Equal(Path.GetFullPath(_projectRoot) + Path.DirectorySeparatorChar, rootDotSlash);

        Assert.True(RealPathResolver.TryResolveExistingPath("/", _projectRoot, out string rootSlash));
        Assert.Equal(Path.GetFullPath(_projectRoot), rootSlash);
    }

    [Fact]
    public void TryResolveExistingPath_AllowsValidPathWhenProjectRootIsNotCanonical()
    {
        string nonCanonicalRoot = Path.Combine(_projectRoot, "Assets", "..");

        Assert.True(RealPathResolver.TryResolveExistingPath("Assets/Player.cs", nonCanonicalRoot, out string resolved));
        Assert.Equal(Path.GetFullPath(_projectFile), resolved);
    }

    [Theory]
    [InlineData("../Other/Foo.cs")]
    [InlineData("Assets/../../Other/Foo.cs")]
    [InlineData("/../Other/Foo.cs")]
    [InlineData("/Assets/../../Other/Foo.cs")]
    [InlineData("../ProjectOther/Foo.cs")]
    [InlineData("/../ProjectOther/Foo.cs")]
    [InlineData("..\\Other\\Foo.cs")]
    public void TryResolveExistingPath_RejectsRelativeTraversalOutsideProjectRoot(string rawPath)
    {
        bool resolved = RealPathResolver.TryResolveExistingPath(rawPath, _projectRoot, out string fullPath);

        Assert.False(resolved);
        Assert.Equal(string.Empty, fullPath);
    }

    [Fact]
    public void TryResolveExistingPath_RejectsExternalRootedAndSiblingPrefixPaths()
    {
        Assert.False(RealPathResolver.TryResolveExistingPath(_externalFile, _projectRoot, out string externalResolved));
        Assert.Equal(string.Empty, externalResolved);

        Assert.False(RealPathResolver.TryResolveExistingPath(_siblingPrefixFile, _projectRoot, out string siblingResolved));
        Assert.Equal(string.Empty, siblingResolved);
    }

    [Fact]
    public void TryResolveExistingPath_RejectsWindowsDriveRootedExternalPaths()
    {
        if (OperatingSystem.IsWindows())
        {
            string driveRootedExternal = Path.GetFullPath(_externalFile);
            Assert.False(RealPathResolver.TryResolveExistingPath(driveRootedExternal, _projectRoot, out string resolved));
            Assert.Equal(string.Empty, resolved);

            string slashWrappedDrive = "/" + driveRootedExternal.Replace('\\', '/');
            Assert.False(RealPathResolver.TryResolveExistingPath(slashWrappedDrive, _projectRoot, out string wrappedResolved));
            Assert.Equal(string.Empty, wrappedResolved);
        }
        else
        {
            // On Unix, a literal file named "C:\Other\Foo.cs" inside projectRoot must not be resolved
            // via the leading-slash project-relative fallback when trimmed[0] is a drive letter.
            const string driveLikeName = @"C:\Other\Foo.cs";
            File.WriteAllText(Path.Combine(_projectRoot, driveLikeName), "// literal");

            Assert.False(RealPathResolver.TryResolveExistingPath(driveLikeName, _projectRoot, out string resolved));
            Assert.Equal(string.Empty, resolved);
        }
    }

    [Theory]
    [InlineData(null, "valid")]
    [InlineData("", "valid")]
    [InlineData("   ", "valid")]
    [InlineData("Assets/Player.cs", null)]
    [InlineData("Assets/Player.cs", "")]
    [InlineData("Assets/Player.cs", "   ")]
    public void TryResolveExistingPath_RejectsNullOrWhitespaceArguments(string? rawPath, string? projectRoot)
    {
        string? effectiveRoot = projectRoot == "valid" ? _projectRoot : projectRoot;

        bool resolved = RealPathResolver.TryResolveExistingPath(rawPath!, effectiveRoot!, out string fullPath);

        Assert.False(resolved);
        Assert.Equal(string.Empty, fullPath);
    }

    [Fact]
    public void TryResolveExistingPath_RespectsPlatformCaseSensitivityForContainment()
    {
        string altCaseRoot = Path.Combine(_baseDir, "project");
        string altCaseFile = Path.Combine(altCaseRoot, "Assets", "Player.cs");
        if (OperatingSystem.IsWindows())
        {
            Assert.True(RealPathResolver.TryResolveExistingPath(altCaseFile, _projectRoot, out string resolved));
            Assert.Equal(Path.GetFullPath(altCaseFile), resolved);
        }
        else
        {
            Directory.CreateDirectory(Path.Combine(altCaseRoot, "Assets"));
            File.WriteAllText(altCaseFile, "// other case");
            Assert.False(RealPathResolver.TryResolveExistingPath(altCaseFile, _projectRoot, out string resolved));
            Assert.Equal(string.Empty, resolved);
        }
    }

    public void Dispose()
    {
        Directory.Delete(_baseDir, true);
    }
}

[Trait("Category", "Unit")]
[Collection("CommandGate")]
public sealed class GetCoverageHandlerContainmentTests : IDisposable
{
    private readonly string _baseDir = Path.Combine(Path.GetTempPath(), "coverage-containment-" + Guid.NewGuid().ToString("N"));
    private readonly string _projectRoot;
    private readonly string _externalFile;
    private readonly string _previousProjectRoot = UnityLeanMcpPaths.ProjectRoot;

    public GetCoverageHandlerContainmentTests()
    {
        _projectRoot = Path.Combine(_baseDir, "Project");
        string otherDir = Path.Combine(_baseDir, "Other");
        Directory.CreateDirectory(Path.Combine(_projectRoot, "Assets"));
        Directory.CreateDirectory(otherDir);
        _externalFile = Path.Combine(otherDir, "Secret.cs");
        File.WriteAllText(_externalFile, "// external");

        UnityLeanMcpPaths.ProjectRoot = _projectRoot;
        UnityCommandGate.ForceReset();
    }

    [Fact]
    public void Handle_RejectsTraversalAndExternalPathsAsNonExistent()
    {
        string escapedExternal = _externalFile.Replace("\\", "\\\\");
        string jsonPayload = $"{{\"paths\":[\"../Other/Secret.cs\",\"/../Other/Secret.cs\",\"{escapedExternal}\"]}}";
        string payload = ProtocolCodec.EscapeLine(jsonPayload);

        using var stream = new MemoryStream();
        using var writer = new StreamWriter(stream) { AutoFlush = true };
        new GetCoverageHandler().Handle(payload, writer);

        string response = Encoding.UTF8.GetString(stream.ToArray()).TrimStart('\uFEFF').TrimEnd();
        Assert.StartsWith("FAILURE Specified paths do not exist:", response);
        Assert.Contains("'../Other/Secret.cs'", response);
        Assert.Contains("'/../Other/Secret.cs'", response);
        Assert.Contains($"'{_externalFile}'", response);
    }

    public void Dispose()
    {
        UnityCommandGate.ForceReset();
        UnityLeanMcpPaths.ProjectRoot = _previousProjectRoot;
        Directory.Delete(_baseDir, true);
    }
}
