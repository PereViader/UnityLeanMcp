using System;
using System.IO;
using Xunit;

namespace UnityLeanMcp.Mcp.Tests;

[Trait("Category", "Unit")]
public sealed class UnityIntegrationFixtureTests : IDisposable
{
    private readonly string _tempRoot;

    public UnityIntegrationFixtureTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "UnityLeanMcp_FixtureFreshTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch
        {
            // Best-effort temp cleanup.
        }
    }

    [Fact]
    public void IsServerDllFresh_ReturnsTrue_WhenHostAndAllLinkedSourcesAreOlder()
    {
        DateTime baseTime = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        var layout = CreateTempRepo(baseTime, publishedTime: baseTime.AddMinutes(5));

        Assert.True(UnityIntegrationFixture.IsServerDllFresh(layout.PublishedDll, layout.RepoRoot));
    }

    [Fact]
    public void IsServerDllFresh_ReturnsFalse_WhenRealPathResolverIsNewer()
    {
        DateTime baseTime = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        DateTime publishedTime = baseTime.AddMinutes(5);
        var layout = CreateTempRepo(baseTime, publishedTime);

        File.SetLastWriteTimeUtc(layout.RealPathResolverPath, publishedTime.AddSeconds(1));

        Assert.False(UnityIntegrationFixture.IsServerDllFresh(layout.PublishedDll, layout.RepoRoot));
    }

    [Fact]
    public void IsServerDllFresh_ReturnsFalse_WhenProjectCommandEnvelopeIsNewer()
    {
        DateTime baseTime = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        DateTime publishedTime = baseTime.AddMinutes(5);
        var layout = CreateTempRepo(baseTime, publishedTime);

        File.SetLastWriteTimeUtc(layout.EnvelopePath, publishedTime.AddSeconds(1));

        Assert.False(UnityIntegrationFixture.IsServerDllFresh(layout.PublishedDll, layout.RepoRoot));
    }

    [Fact]
    public void AreLinkedSourcesFresh_HandlesBackslashPathsAndFutureLinks()
    {
        DateTime baseTime = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        DateTime publishedTime = baseTime.AddMinutes(5);
        var layout = CreateTempRepo(baseTime, publishedTime);

        string extraLinked = Path.Combine(layout.RepoRoot, "src", "Shared", "Extra.cs");
        Directory.CreateDirectory(Path.GetDirectoryName(extraLinked)!);
        File.WriteAllText(extraLinked, "// extra");
        File.SetLastWriteTimeUtc(extraLinked, baseTime);

        File.WriteAllText(
            layout.CsprojPath,
            """
            <Project Sdk="Microsoft.NET.Sdk">
              <ItemGroup>
                <Compile Include="..\Shared\Extra.cs" Link="Shared/Extra.cs" />
              </ItemGroup>
            </Project>
            """);

        Assert.True(UnityIntegrationFixture.AreLinkedSourcesFresh(layout.CsprojPath, layout.McpSourceDir, publishedTime));

        File.SetLastWriteTimeUtc(extraLinked, publishedTime.AddSeconds(1));
        Assert.False(UnityIntegrationFixture.AreLinkedSourcesFresh(layout.CsprojPath, layout.McpSourceDir, publishedTime));
    }

    [Fact]
    public void AreLinkedSourcesFresh_ReturnsFalse_WhenLinkedFileIsMissingOrSemicolonEntryIsNewer()
    {
        DateTime baseTime = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        DateTime publishedTime = baseTime.AddMinutes(5);
        var layout = CreateTempRepo(baseTime, publishedTime);

        File.WriteAllText(
            layout.CsprojPath,
            """
            <Project Sdk="Microsoft.NET.Sdk">
              <ItemGroup>
                <Compile Include="../UnityLeanMcp.Unity3d/Packages/com.pereviader.unityleanmcp/Editor/Protocol/Missing.cs" />
              </ItemGroup>
            </Project>
            """);
        Assert.False(UnityIntegrationFixture.AreLinkedSourcesFresh(layout.CsprojPath, layout.McpSourceDir, publishedTime));

        File.WriteAllText(
            layout.CsprojPath,
            """
            <Project Sdk="Microsoft.NET.Sdk">
              <ItemGroup>
                <Compile Include="../UnityLeanMcp.Unity3d/Packages/com.pereviader.unityleanmcp/Editor/Protocol/ProjectCommandEnvelope.cs;../UnityLeanMcp.Unity3d/Packages/com.pereviader.unityleanmcp/Editor/Protocol/RealPathResolver.cs" />
              </ItemGroup>
            </Project>
            """);
        Assert.True(UnityIntegrationFixture.AreLinkedSourcesFresh(layout.CsprojPath, layout.McpSourceDir, publishedTime));

        File.SetLastWriteTimeUtc(layout.RealPathResolverPath, publishedTime.AddSeconds(1));
        Assert.False(UnityIntegrationFixture.AreLinkedSourcesFresh(layout.CsprojPath, layout.McpSourceDir, publishedTime));
    }

    [Fact]
    public void AreLinkedSourcesFresh_ReturnsFalse_ForMissingOrMalformedCsprojOrWildcards()
    {
        DateTime baseTime = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        DateTime publishedTime = baseTime.AddMinutes(5);
        var layout = CreateTempRepo(baseTime, publishedTime);

        Assert.False(UnityIntegrationFixture.AreLinkedSourcesFresh(Path.Combine(layout.McpSourceDir, "DoesNotExist.csproj"), layout.McpSourceDir, publishedTime));

        File.WriteAllText(layout.CsprojPath, "<Project><Broken");
        Assert.False(UnityIntegrationFixture.AreLinkedSourcesFresh(layout.CsprojPath, layout.McpSourceDir, publishedTime));

        File.WriteAllText(
            layout.CsprojPath,
            """
            <Project Sdk="Microsoft.NET.Sdk">
              <ItemGroup>
                <Compile Include="$(SharedDir)/Foo.cs" />
              </ItemGroup>
            </Project>
            """);
        Assert.False(UnityIntegrationFixture.AreLinkedSourcesFresh(layout.CsprojPath, layout.McpSourceDir, publishedTime));

        File.WriteAllText(
            layout.CsprojPath,
            """
            <Project Sdk="Microsoft.NET.Sdk">
              <ItemGroup>
                <Compile Include="../Shared/*.cs" />
              </ItemGroup>
            </Project>
            """);
        Assert.False(UnityIntegrationFixture.AreLinkedSourcesFresh(layout.CsprojPath, layout.McpSourceDir, publishedTime));
    }

    [Fact]
    public void AreLinkedSourcesFresh_SucceedsAgainstRepositoryMcpCsproj_WhenPublishedTimeIsInFuture()
    {
        string repoRoot = McpTestClient.GetRepoRoot();
        string mcpSourceDir = Path.Combine(repoRoot, "src", "UnityLeanMcp.Mcp");
        string csprojPath = Path.Combine(mcpSourceDir, "UnityLeanMcp.Mcp.csproj");

        Assert.True(UnityIntegrationFixture.AreLinkedSourcesFresh(csprojPath, mcpSourceDir, DateTime.UtcNow.AddDays(1)));
    }

    private TempRepoLayout CreateTempRepo(DateTime sourceTime, DateTime publishedTime)
    {
        string repoRoot = Path.Combine(_tempRoot, Guid.NewGuid().ToString("N"));
        string mcpSourceDir = Path.Combine(repoRoot, "src", "UnityLeanMcp.Mcp");
        string protocolDir = Path.Combine(repoRoot, "src", "UnityLeanMcp.Unity3d", "Packages", "com.pereviader.unityleanmcp", "Editor", "Protocol");
        string mcpPublishDir = Path.Combine(repoRoot, "src", "UnityLeanMcp.Unity3d", "Packages", "com.pereviader.unityleanmcp", "MCP~");

        Directory.CreateDirectory(mcpSourceDir);
        Directory.CreateDirectory(protocolDir);
        Directory.CreateDirectory(mcpPublishDir);

        string programPath = Path.Combine(mcpSourceDir, "Program.cs");
        File.WriteAllText(programPath, "// program");
        File.SetLastWriteTimeUtc(programPath, sourceTime);

        string envelopePath = Path.Combine(protocolDir, "ProjectCommandEnvelope.cs");
        File.WriteAllText(envelopePath, "// envelope");
        File.SetLastWriteTimeUtc(envelopePath, sourceTime);

        string realPathResolverPath = Path.Combine(protocolDir, "RealPathResolver.cs");
        File.WriteAllText(realPathResolverPath, "// resolver");
        File.SetLastWriteTimeUtc(realPathResolverPath, sourceTime);

        string csprojPath = Path.Combine(mcpSourceDir, "UnityLeanMcp.Mcp.csproj");
        File.WriteAllText(
            csprojPath,
            """
            <Project Sdk="Microsoft.NET.Sdk">
              <ItemGroup>
                <Compile Include="../UnityLeanMcp.Unity3d/Packages/com.pereviader.unityleanmcp/Editor/Protocol/ProjectCommandEnvelope.cs" Link="Protocol/ProjectCommandEnvelope.cs" />
                <Compile Include="../UnityLeanMcp.Unity3d/Packages/com.pereviader.unityleanmcp/Editor/Protocol/RealPathResolver.cs" Link="Protocol/RealPathResolver.cs" />
              </ItemGroup>
            </Project>
            """);
        File.SetLastWriteTimeUtc(csprojPath, sourceTime);

        string publishedDll = Path.Combine(mcpPublishDir, "UnityLeanMcp.Mcp.dll");
        File.WriteAllText(publishedDll, "dll");
        File.SetLastWriteTimeUtc(publishedDll, publishedTime);

        string runtimeConfig = Path.Combine(mcpPublishDir, "UnityLeanMcp.Mcp.runtimeconfig.json");
        File.WriteAllText(runtimeConfig, "{}");
        File.SetLastWriteTimeUtc(runtimeConfig, publishedTime);

        return new TempRepoLayout(repoRoot, mcpSourceDir, csprojPath, envelopePath, realPathResolverPath, publishedDll);
    }

    private sealed record TempRepoLayout(
        string RepoRoot,
        string McpSourceDir,
        string CsprojPath,
        string EnvelopePath,
        string RealPathResolverPath,
        string PublishedDll);
}
