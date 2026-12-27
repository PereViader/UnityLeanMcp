using System;
using System.IO;
using System.Threading.Tasks;
using Xunit;

namespace UnityLeanMcp.Mcp.Tests;

[Trait("Category", "Unit")]
[Collection("CommandGate")]
public sealed class RoslynCompilerHelperTests
{
    [Fact]
    public void RoslynCompilerHelper_GetOrCreateMetadataReference_CachesByPathAndTimestamp()
    {
        string tempFile = Path.Combine(Path.GetTempPath(), "roslyn_ref_cache_" + Guid.NewGuid().ToString("N") + ".dll");
        File.WriteAllText(tempFile, "v1");
        try
        {
            UnityLeanMcp.RoslynCompilerHelper.ResetState();
            int createCalls = 0;

            object? first = UnityLeanMcp.RoslynCompilerHelper.GetOrCreateMetadataReference(tempFile, _ =>
            {
                createCalls++;
                return new object();
            });
            object? second = UnityLeanMcp.RoslynCompilerHelper.GetOrCreateMetadataReference(tempFile, _ =>
            {
                createCalls++;
                return new object();
            });

            Assert.NotNull(first);
            Assert.Same(first, second);
            Assert.Equal(1, createCalls);
            Assert.True(UnityLeanMcp.RoslynCompilerHelper.CachedMetadataReferenceCount >= 1);

            File.SetLastWriteTimeUtc(tempFile, File.GetLastWriteTimeUtc(tempFile).AddMinutes(1));
            object? third = UnityLeanMcp.RoslynCompilerHelper.GetOrCreateMetadataReference(tempFile, _ =>
            {
                createCalls++;
                return new object();
            });

            Assert.NotNull(third);
            Assert.NotSame(first, third);
            Assert.Equal(2, createCalls);

            UnityLeanMcp.RoslynCompilerHelper.ResetState();
            Assert.Equal(0, UnityLeanMcp.RoslynCompilerHelper.CachedMetadataReferenceCount);
        }
        finally
        {
            try { File.Delete(tempFile); } catch { }
        }
    }

    [Fact]
    public void EvalHandler_ClearCache_ResetsCachedSnippetCount()
    {
        UnityLeanMcp.EvalHandler.ClearCache();
        Assert.Equal(0, UnityLeanMcp.EvalHandler.CachedSnippetCount);
    }

    [Fact]
    public async Task RoslynCompilerHelper_EnsureInitialized_RetriesAfterFailureAndSerializesConcurrentCallers()
    {
        string originalContentsPath = UnityEditor.EditorApplication.applicationContentsPath;
        string missingContentsPath = Path.Combine(Path.GetTempPath(), "unity_roslyn_missing_" + Guid.NewGuid().ToString("N"));
        string existingContentsPath = Path.Combine(Path.GetTempPath(), "unity_roslyn_existing_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(existingContentsPath);

        try
        {
            UnityEditor.EditorApplication.applicationContentsPath = missingContentsPath;
            UnityLeanMcp.RoslynCompilerHelper.EnsureInitialized();
            Assert.Contains("invalid or does not exist", UnityLeanMcp.RoslynCompilerHelper.UnsupportedReason);

            UnityEditor.EditorApplication.applicationContentsPath = existingContentsPath;
            var callers = new Task[8];
            for (int i = 0; i < callers.Length; i++)
            {
                callers[i] = Task.Run(() => UnityLeanMcp.RoslynCompilerHelper.EnsureInitialized());
            }

            await Task.WhenAll(callers);

            Assert.False(UnityLeanMcp.RoslynCompilerHelper.IsSupported);
            Assert.Contains("could not be found or loaded", UnityLeanMcp.RoslynCompilerHelper.UnsupportedReason);
        }
        finally
        {
            UnityEditor.EditorApplication.applicationContentsPath = originalContentsPath;
            try { Directory.Delete(existingContentsPath, recursive: true); } catch { }
        }
    }

    [Fact]
    public void RoslynCompilerHelper_GetSupportStatus_EvaluatesAtomically()
    {
        var status = UnityLeanMcp.RoslynCompilerHelper.GetSupportStatus();
        Assert.Equal(UnityLeanMcp.RoslynCompilerHelper.IsSupported, status.IsSupported);
        Assert.Equal(UnityLeanMcp.RoslynCompilerHelper.UnsupportedReason, status.UnsupportedReason ?? "");
    }

    [Fact]
    public void RoslynCompilerHelper_HasTopLevelValueReturn_WhenNullOrEmpty_ReturnsFalse()
    {
        Assert.False(UnityLeanMcp.RoslynCompilerHelper.HasTopLevelValueReturn(null!));
        Assert.False(UnityLeanMcp.RoslynCompilerHelper.HasTopLevelValueReturn(""));
        Assert.False(UnityLeanMcp.RoslynCompilerHelper.HasTopLevelValueReturn("   ", alreadyCleaned: true));
    }

    [Fact]
    public void RoslynCompilerHelper_ResetState_ClearsInitializedStateCleanly()
    {
        UnityLeanMcp.RoslynCompilerHelper.ResetState();
        var status = UnityLeanMcp.RoslynCompilerHelper.GetSupportStatus();
        Assert.NotNull(status.UnsupportedReason);
    }

    [Fact]
    public void RoslynCompilerHelper_GetCandidateDirectories_ReturnsLegacyAndUnity60003Paths()
    {
        string fakeDataPath = Path.Combine("fake", "Contents");
        var candidates = UnityLeanMcp.RoslynCompilerHelper.GetCandidateDirectories(fakeDataPath);

        Assert.NotNull(candidates);
        Assert.NotEmpty(candidates);

        // Legacy paths
        Assert.Contains(Path.Combine(fakeDataPath, "MonoBleedingEdge", "lib", "mono", "msbuild", "Current", "bin", "Roslyn"), candidates);
        Assert.Contains(Path.Combine(fakeDataPath, "DotNetSdkRoslyn"), candidates);
        Assert.Contains(Path.Combine(fakeDataPath, "Tools", "Roslyn"), candidates);
        Assert.Contains(Path.Combine(fakeDataPath, "MonoBleedingEdge", "lib", "mono", "4.5"), candidates);
        Assert.Contains(Path.Combine(fakeDataPath, "Frameworks", "MonoBleedingEdge", "lib", "mono", "msbuild", "Current", "bin", "Roslyn"), candidates);

        // Unity 6000.3+ paths under Resources/Scripting
        Assert.Contains(Path.Combine(fakeDataPath, "Resources", "Scripting", "MonoBleedingEdge", "lib", "mono", "msbuild", "Current", "bin", "Roslyn"), candidates);
        Assert.Contains(Path.Combine(fakeDataPath, "Resources", "Scripting", "DotNetSdkRoslyn"), candidates);
        Assert.Contains(Path.Combine(fakeDataPath, "Resources", "Scripting", "Tools", "Roslyn"), candidates);
        Assert.Contains(Path.Combine(fakeDataPath, "Resources", "Scripting", "MonoBleedingEdge", "lib", "mono", "4.5"), candidates);
        Assert.Contains(Path.Combine(fakeDataPath, "Resources", "Scripting", "Frameworks", "MonoBleedingEdge", "lib", "mono", "msbuild", "Current", "bin", "Roslyn"), candidates);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void RoslynCompilerHelper_GetCandidateDirectories_WhenNullOrEmpty_ReturnsEmpty(string? dataPath)
    {
        var candidates = UnityLeanMcp.RoslynCompilerHelper.GetCandidateDirectories(dataPath!);
        Assert.NotNull(candidates);
        Assert.Empty(candidates);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void EvalHandler_BuildSource_InjectsBaselineUsingsAndPreservesLineDirective(bool isVoid)
    {
        string body = isVoid ? "Debug.Log(1);" : "return 42;";
        string source = UnityLeanMcp.EvalHandler.BuildSource(body, isVoid);

        Assert.Contains("using System;", source);
        Assert.Contains("using System.Collections.Generic;", source);
        Assert.Contains("using System.Linq;", source);
        Assert.Contains("using UnityEngine;", source);
        Assert.Contains("using UnityEditor;", source);
        Assert.Contains("using UnityLeanMcp;", source);
        Assert.DoesNotContain("using UnityEngine.UI;", source);

        string expectedReturnType = isVoid
            ? "public static async System.Threading.Tasks.Task Execute(System.Threading.CancellationToken cancellationToken)"
            : "public static async System.Threading.Tasks.Task<object> Execute(System.Threading.CancellationToken cancellationToken)";
        Assert.Contains(expectedReturnType, source);

        string normalizedSource = source.Replace("\r\n", "\n");
        Assert.Contains("#line 1 \"eval\"\n" + body + "\n", normalizedSource);
    }

    [Fact]
    public void EvalHandler_BuildSource_DeduplicatesUserUsingsAndEmitsUserDirectivesFirst()
    {
        var userUsings = new System.Collections.Generic.List<string>
        {
            "global using System;",
            "using   System . Linq ;",
            "using global::UnityEngine;",
            "using /* inline */ UnityLeanMcp;",
            "using @System.@Collections.@Generic;",
            "using System.IO;",
            "using Object = UnityEngine.Object;",
            "using static UnityEngine.Mathf;"
        };

        string source = UnityLeanMcp.EvalHandler.BuildSource("return 1;", isVoid: false, userUsings);
        string normalizedSource = source.Replace("\r\n", "\n");

        Assert.Equal(1, CountOccurrences(normalizedSource, "System;"));
        Assert.Equal(1, CountOccurrences(normalizedSource, "Linq"));
        Assert.Equal(1, CountOccurrences(normalizedSource, "UnityEngine;"));
        Assert.Equal(1, CountOccurrences(normalizedSource, "UnityLeanMcp;"));
        Assert.Equal(1, CountOccurrences(normalizedSource, "Generic;"));
        Assert.Contains("using UnityEditor;\n", normalizedSource);
        Assert.Contains("using System.IO;\n", normalizedSource);
        Assert.Contains("using Object = UnityEngine.Object;\n", normalizedSource);
        Assert.Contains("using static UnityEngine.Mathf;\n", normalizedSource);

        int lastUserIdx = normalizedSource.IndexOf("using static UnityEngine.Mathf;", StringComparison.Ordinal);
        int defaultEditorIdx = normalizedSource.IndexOf("using UnityEditor;", StringComparison.Ordinal);
        Assert.True(lastUserIdx >= 0 && defaultEditorIdx > lastUserIdx);
    }

    [Theory]
    [InlineData("using System;", true, "System")]
    [InlineData("using   System . Collections . Generic ;", true, "System.Collections.Generic")]
    [InlineData("using\n// comment\nSystem.Linq;", true, "System.Linq")]
    [InlineData("using /* c */ global::UnityEngine;", true, "UnityEngine")]
    [InlineData("global using UnityEditor;", true, "UnityEditor")]
    [InlineData("using @System;", true, "System")]
    [InlineData("using staticNamespace.Foo;", true, "staticNamespace.Foo")]
    [InlineData("using globalNamespace.Bar;", true, "globalNamespace.Bar")]
    [InlineData("using static UnityEngine.Mathf;", false, null)]
    [InlineData("global using static System.Math;", false, null)]
    [InlineData("using Object = UnityEngine.Object;", false, null)]
    [InlineData("using U = UnityEngine;", false, null)]
    [InlineData("using", false, null)]
    [InlineData("", false, null)]
    public void EvalHandler_TryExtractImportedNamespace_ParsesDirectivesAccurately(string directive, bool expectedSuccess, string? expectedNamespace)
    {
        bool actualSuccess = UnityLeanMcp.RoslynSyntaxInspector.TryExtractImportedNamespace(directive, out string? actualNamespace);

        Assert.Equal(expectedSuccess, actualSuccess);
        Assert.Equal(expectedNamespace, actualNamespace);
    }

    [Fact]
    public void RoslynCompilerHelper_GetOrCreateBaseCompilation_CachesAndReusesAcrossCalls()
    {
        UnityLeanMcp.RoslynCompilerHelper.ResetState();
        int buildRefsCalls = 0;
        int createBaseCalls = 0;

        object first = UnityLeanMcp.RoslynCompilerHelper.GetOrCreateBaseCompilation(
            () =>
            {
                buildRefsCalls++;
                return new object[] { new object() };
            },
            refsArray =>
            {
                createBaseCalls++;
                return new object();
            });

        Array? cachedRefs = UnityLeanMcp.RoslynCompilerHelper.CachedMetadataReferences;
        object second = UnityLeanMcp.RoslynCompilerHelper.GetOrCreateBaseCompilation(
            () =>
            {
                buildRefsCalls++;
                return new object[] { new object() };
            },
            refsArray =>
            {
                createBaseCalls++;
                return new object();
            });

        Assert.NotNull(first);
        Assert.Same(first, second);
        Assert.Same(cachedRefs, UnityLeanMcp.RoslynCompilerHelper.CachedMetadataReferences);
        Assert.True(UnityLeanMcp.RoslynCompilerHelper.HasCachedBaseCompilation);
        Assert.Equal(1, buildRefsCalls);
        Assert.Equal(1, createBaseCalls);
    }

    [Fact]
    public void RoslynCompilerHelper_GetOrCreateBaseCompilation_InvalidatesOnCompilationEpochResetAndManualInvalidation()
    {
        UnityLeanMcp.RoslynCompilerHelper.ResetState();
        int buildRefsCalls = 0;
        int createBaseCalls = 0;

        object BuildNext() => UnityLeanMcp.RoslynCompilerHelper.GetOrCreateBaseCompilation(
            () =>
            {
                buildRefsCalls++;
                return new object[] { new object() };
            },
            _ =>
            {
                createBaseCalls++;
                return new object();
            });

        object first = BuildNext();
        Assert.True(UnityLeanMcp.RoslynCompilerHelper.HasCachedBaseCompilation);

        // 1. IncrementCompilationEpoch immediately clears and forces rebuild
        UnityLeanMcp.UnityLeanMcpCompilationTracker.IncrementCompilationEpoch();
        Assert.False(UnityLeanMcp.RoslynCompilerHelper.HasCachedBaseCompilation);
        Assert.Null(UnityLeanMcp.RoslynCompilerHelper.CachedMetadataReferences);

        object second = BuildNext();
        Assert.NotSame(first, second);
        Assert.Equal(2, buildRefsCalls);
        Assert.Equal(2, createBaseCalls);

        // 2. Direct SessionState epoch change also invalidates on next read
        int nextEpoch = UnityLeanMcp.UnityLeanMcpCompilationTracker.CurrentCompilationEpoch + 5;
        UnityEditor.SessionState.SetInt(UnityLeanMcp.UnityLeanMcpCompilationTracker.CompilationEpochKey, nextEpoch);
        object third = BuildNext();
        Assert.NotSame(second, third);
        Assert.Equal(3, buildRefsCalls);
        Assert.Equal(3, createBaseCalls);

        // 3. InvalidateCompilationCache (e.g. AssemblyLoad) clears and forces rebuild
        UnityLeanMcp.RoslynCompilerHelper.InvalidateCompilationCache();
        Assert.False(UnityLeanMcp.RoslynCompilerHelper.HasCachedBaseCompilation);
        object fourth = BuildNext();
        Assert.NotSame(third, fourth);
        Assert.Equal(4, buildRefsCalls);
        Assert.Equal(4, createBaseCalls);

        // 4. RoslynReflectionHost.ResetState clears compilation cache too
        UnityLeanMcp.RoslynCompilerHelper.ResetState();
        Assert.False(UnityLeanMcp.RoslynCompilerHelper.HasCachedBaseCompilation);
        Assert.Null(UnityLeanMcp.RoslynCompilerHelper.CachedMetadataReferences);
    }

    [Fact]
    public void RoslynCompilerHelper_OnAssemblyLoadedFromDisk_IgnoresAlreadyReferencedPathsAndInvalidatesNewPaths()
    {
        UnityLeanMcp.RoslynCompilerHelper.ResetState();
        string knownPath = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "known_ref.dll"));
        string newPath = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "new_plugin.dll"));

        var knownPaths = new System.Collections.Generic.HashSet<string>(UnityLeanMcp.RealPathResolver.PathComparer)
        {
            knownPath
        };

        object first = UnityLeanMcp.RoslynCompilerHelper.GetOrCreateBaseCompilation(
            () => new object[] { new object() },
            _ => new object(),
            () => knownPaths);

        Assert.True(UnityLeanMcp.RoslynCompilerHelper.HasCachedBaseCompilation);

        // Loading a DLL already referenced in the cached base compilation must NOT invalidate
        UnityLeanMcp.RoslynCompilerHelper.OnAssemblyLoadedFromDisk(knownPath);
        Assert.True(UnityLeanMcp.RoslynCompilerHelper.HasCachedBaseCompilation);

        // Loading a brand-new DLL from disk MUST invalidate the cached base compilation
        UnityLeanMcp.RoslynCompilerHelper.OnAssemblyLoadedFromDisk(newPath);
        Assert.False(UnityLeanMcp.RoslynCompilerHelper.HasCachedBaseCompilation);
        Assert.Null(UnityLeanMcp.RoslynCompilerHelper.CachedMetadataReferences);
    }

    [Fact]
    public void RoslynCompilerHelper_GetOrCreateBaseCompilation_DoesNotPublishStaleBuildWhenInvalidatedMidBuild()
    {
        UnityLeanMcp.RoslynCompilerHelper.ResetState();
        int createBaseCalls = 0;

        object first = UnityLeanMcp.RoslynCompilerHelper.GetOrCreateBaseCompilation(
            () =>
            {
                // Simulate concurrent AssemblyLoad invalidation during reference discovery
                UnityLeanMcp.RoslynCompilerHelper.InvalidateCompilationCache();
                return new object[] { new object() };
            },
            _ =>
            {
                createBaseCalls++;
                return new object();
            });

        Assert.NotNull(first);
        Assert.False(UnityLeanMcp.RoslynCompilerHelper.HasCachedBaseCompilation);

        object second = UnityLeanMcp.RoslynCompilerHelper.GetOrCreateBaseCompilation(
            () => new object[] { new object() },
            _ =>
            {
                createBaseCalls++;
                return new object();
            });

        Assert.NotSame(first, second);
        Assert.True(UnityLeanMcp.RoslynCompilerHelper.HasCachedBaseCompilation);
        Assert.Equal(2, createBaseCalls);
    }

    [Fact]
    public void RoslynReflectionHost_ShouldInvalidateForLoadedAssembly_FiltersDynamicAndInMemoryAssemblies()
    {
        Assert.False(UnityLeanMcp.RoslynReflectionHost.ShouldInvalidateForLoadedAssembly(null!));

        var dynamicAsm = System.Reflection.Emit.AssemblyBuilder.DefineDynamicAssembly(
            new System.Reflection.AssemblyName("TestDynamicAsm_" + Guid.NewGuid().ToString("N")),
            System.Reflection.Emit.AssemblyBuilderAccess.Run);
        Assert.False(UnityLeanMcp.RoslynReflectionHost.ShouldInvalidateForLoadedAssembly(dynamicAsm));

        // Disk-backed assembly has a non-empty Location and must trigger invalidation
        var diskAsm = typeof(RoslynCompilerHelperTests).Assembly;
        Assert.True(UnityLeanMcp.RoslynReflectionHost.ShouldInvalidateForLoadedAssembly(diskAsm));

        // Roslyn compiler internal dependencies loaded from RoslynDirectory must NOT invalidate the cache
        string? asmDir = Path.GetDirectoryName(diskAsm.Location);
        string roslynPrefix = UnityLeanMcp.RoslynReflectionHost.NormalizeDirectoryPrefix(asmDir!)!;
        Assert.False(UnityLeanMcp.RoslynReflectionHost.ShouldInvalidateForLoadedAssembly(diskAsm, roslynPrefix));

        // Sibling directory with a shared prefix (e.g. ".../Roslyn" vs ".../RoslynExtra") must still invalidate
        string unrelatedPrefix = UnityLeanMcp.RoslynReflectionHost.NormalizeDirectoryPrefix(
            Path.Combine(Path.GetTempPath(), "unrelated_roslyn_" + Guid.NewGuid().ToString("N")))!;
        Assert.True(UnityLeanMcp.RoslynReflectionHost.ShouldInvalidateForLoadedAssembly(diskAsm, unrelatedPrefix));
    }

    [Fact]
    public void RoslynCompilerHelper_GetOrCreateMetadataReference_RespectsVerifyFileExistsFlag()
    {
        string tempFile = Path.Combine(Path.GetTempPath(), "roslyn_ref_verify_" + Guid.NewGuid().ToString("N") + ".dll");
        string missingFile = Path.Combine(Path.GetTempPath(), "roslyn_ref_missing_" + Guid.NewGuid().ToString("N") + ".dll");
        File.WriteAllText(tempFile, "v1");
        try
        {
            UnityLeanMcp.RoslynCompilerHelper.ResetState();

            Assert.Null(UnityLeanMcp.RoslynCompilerHelper.GetOrCreateMetadataReference(missingFile, _ => new object(), verifyFileExists: true));

            int calls = 0;
            object? first = UnityLeanMcp.RoslynCompilerHelper.GetOrCreateMetadataReference(tempFile, _ =>
            {
                calls++;
                return new object();
            }, verifyFileExists: false);
            object? second = UnityLeanMcp.RoslynCompilerHelper.GetOrCreateMetadataReference(tempFile, _ =>
            {
                calls++;
                return new object();
            }, verifyFileExists: false);

            Assert.NotNull(first);
            Assert.Same(first, second);
            Assert.Equal(1, calls);
        }
        finally
        {
            try { File.Delete(tempFile); } catch { }
        }
    }

    [Fact]
    public void RoslynReflectionHost_BuildDefaultArgumentTemplate_ClonesSafelyPerInvocation()
    {
        var singleParamMethod = typeof(SampleDefaultArgTargets).GetMethod(nameof(SampleDefaultArgTargets.SingleParam))!;
        object[]? singleTemplate = UnityLeanMcp.RoslynReflectionHost.BuildDefaultArgumentTemplate(singleParamMethod);
        Assert.NotNull(singleTemplate);
        Assert.Single(singleTemplate!);

        object[] singleArgs = UnityLeanMcp.RoslynReflectionHost.CreateInvocationArguments(singleTemplate, "hello");
        Assert.Single(singleArgs);
        Assert.Equal("hello", singleArgs[0]);
        Assert.Null(singleTemplate[0]);

        var multiParamMethod = typeof(SampleDefaultArgTargets).GetMethod(nameof(SampleDefaultArgTargets.MultiParam))!;
        object[]? multiTemplate = UnityLeanMcp.RoslynReflectionHost.BuildDefaultArgumentTemplate(multiParamMethod);
        Assert.NotNull(multiTemplate);
        Assert.Equal(4, multiTemplate!.Length);
        Assert.Null(multiTemplate[0]);
        Assert.Equal(42, multiTemplate[1]);
        Assert.Equal(default(System.Threading.CancellationToken), multiTemplate[2]);
        Assert.Null(multiTemplate[3]);

        object[] firstCallArgs = UnityLeanMcp.RoslynReflectionHost.CreateInvocationArguments(multiTemplate, "first");
        object[] secondCallArgs = UnityLeanMcp.RoslynReflectionHost.CreateInvocationArguments(multiTemplate, "second");

        Assert.NotSame(firstCallArgs, secondCallArgs);
        Assert.Equal("first", firstCallArgs[0]);
        Assert.Equal("second", secondCallArgs[0]);
        Assert.Null(multiTemplate[0]);
        Assert.Equal("first:42:False:", multiParamMethod.Invoke(null, firstCallArgs));
        Assert.Equal("second:42:False:", multiParamMethod.Invoke(null, secondCallArgs));
    }

    [Fact]
    public void RoslynSyntaxInspector_SubstringPreFilters_ShortCircuitWhenKeywordsAbsent()
    {
        string originalContentsPath = UnityEditor.EditorApplication.applicationContentsPath;
        try
        {
            UnityEditor.EditorApplication.applicationContentsPath = Path.Combine(
                Path.GetTempPath(),
                "unity_roslyn_prefilter_" + Guid.NewGuid().ToString("N"));
            UnityLeanMcp.RoslynCompilerHelper.ResetState();

            string voidSnippet = "int x = 1 + 2;\nUnityEngine.Debug.Log(x);";
            bool extracted = UnityLeanMcp.RoslynCompilerHelper.ExtractUsingDirectives(
                voidSnippet,
                out var usings,
                out var body);

            Assert.False(extracted);
            Assert.Empty(usings);
            Assert.Equal(voidSnippet, body);
            Assert.False(UnityLeanMcp.RoslynCompilerHelper.HasTopLevelValueReturn(body, alreadyCleaned: true));
        }
        finally
        {
            UnityEditor.EditorApplication.applicationContentsPath = originalContentsPath;
            UnityLeanMcp.RoslynCompilerHelper.ResetState();
        }
    }

    [Fact]
    public void RoslynSyntaxInspector_WhenRoslynUnsupported_ReturnsFalseEvenWithKeywordsPresent()
    {
        string originalContentsPath = UnityEditor.EditorApplication.applicationContentsPath;
        try
        {
            UnityEditor.EditorApplication.applicationContentsPath = Path.Combine(
                Path.GetTempPath(),
                "unity_roslyn_unsupported_" + Guid.NewGuid().ToString("N"));
            UnityLeanMcp.RoslynCompilerHelper.ResetState();

            string snippet = "using System.Text;\nreturn new StringBuilder().Length;";
            Assert.False(UnityLeanMcp.RoslynCompilerHelper.ExtractUsingDirectives(snippet, out var usings, out var body));
            Assert.Empty(usings);
            Assert.Equal(snippet, body);
            Assert.False(UnityLeanMcp.RoslynCompilerHelper.HasTopLevelValueReturn(snippet));
            Assert.False(UnityLeanMcp.RoslynCompilerHelper.HasTopLevelValueReturn(snippet, alreadyCleaned: true));
        }
        finally
        {
            UnityEditor.EditorApplication.applicationContentsPath = originalContentsPath;
            UnityLeanMcp.RoslynCompilerHelper.ResetState();
        }
    }

    [Fact]
    public void RoslynReflectionHost_FindDescendantNodesMethod_SelectsPredicateOrZeroArgAndRejectsTextSpanOnly()
    {
        Assert.Null(UnityLeanMcp.RoslynReflectionHost.FindDescendantNodesMethod(null!));
        Assert.Null(UnityLeanMcp.RoslynReflectionHost.FindDescendantNodesMethod(typeof(FakeTextSpanOnlyNode)));

        var withPredicate = UnityLeanMcp.RoslynReflectionHost.FindDescendantNodesMethod(typeof(FakePredicateAndTextSpanNode));
        Assert.NotNull(withPredicate);
        var predicateParams = withPredicate!.GetParameters();
        Assert.Equal(2, predicateParams.Length);
        Assert.Equal(typeof(Func<FakePredicateAndTextSpanNode, bool>), predicateParams[0].ParameterType);
        Assert.Equal(typeof(bool), predicateParams[1].ParameterType);

        var withZeroArg = UnityLeanMcp.RoslynReflectionHost.FindDescendantNodesMethod(typeof(FakeZeroArgAndTextSpanNode));
        Assert.NotNull(withZeroArg);
        Assert.Empty(withZeroArg!.GetParameters());
    }

    [Fact]
    public void RoslynReflectionHost_FindGetRootMethod_SelectsCancellationTokenOrZeroArgAndRejectsOtherOverloads()
    {
        Assert.Null(UnityLeanMcp.RoslynReflectionHost.FindGetRootMethod(null!));
        Assert.Null(UnityLeanMcp.RoslynReflectionHost.FindGetRootMethod(typeof(FakeInvalidGetRootTree)));

        var withToken = UnityLeanMcp.RoslynReflectionHost.FindGetRootMethod(typeof(FakeCancellationTokenGetRootTree));
        Assert.NotNull(withToken);
        var tokenParams = withToken!.GetParameters();
        Assert.Single(tokenParams);
        Assert.Equal(typeof(System.Threading.CancellationToken), tokenParams[0].ParameterType);

        var withZeroArg = UnityLeanMcp.RoslynReflectionHost.FindGetRootMethod(typeof(FakeZeroArgGetRootTree));
        Assert.NotNull(withZeroArg);
        Assert.Empty(withZeroArg!.GetParameters());
    }

    [Fact]
    public void RoslynReflectionHost_HasRequiredSyntaxMembers_RequiresEverySyntaxMember()
    {
        Assert.False(UnityLeanMcp.RoslynReflectionHost.HasRequiredSyntaxMembers(null!));

        var complete = CreateCompleteSyntaxState(omittedField: null);
        Assert.True(UnityLeanMcp.RoslynReflectionHost.HasRequiredSyntaxMembers(complete));

        string[] requiredFields =
        {
            nameof(UnityLeanMcp.RoslynReflectionHost.InitializationState.GetRootMethod),
            nameof(UnityLeanMcp.RoslynReflectionHost.InitializationState.DescendantNodesMethod),
            nameof(UnityLeanMcp.RoslynReflectionHost.InitializationState.SyntaxNodeSpanProperty),
            nameof(UnityLeanMcp.RoslynReflectionHost.InitializationState.SyntaxNodeParentProperty),
            nameof(UnityLeanMcp.RoslynReflectionHost.InitializationState.TextSpanStartProperty),
            nameof(UnityLeanMcp.RoslynReflectionHost.InitializationState.TextSpanLengthProperty),
            nameof(UnityLeanMcp.RoslynReflectionHost.InitializationState.UsingDirectiveSyntaxType),
            nameof(UnityLeanMcp.RoslynReflectionHost.InitializationState.ReturnStatementSyntaxType),
            nameof(UnityLeanMcp.RoslynReflectionHost.InitializationState.MethodDeclarationSyntaxType),
            nameof(UnityLeanMcp.RoslynReflectionHost.InitializationState.SimpleLambdaExpressionSyntaxType),
            nameof(UnityLeanMcp.RoslynReflectionHost.InitializationState.ParenthesizedLambdaExpressionSyntaxType),
            nameof(UnityLeanMcp.RoslynReflectionHost.InitializationState.AnonymousMethodExpressionSyntaxType),
            nameof(UnityLeanMcp.RoslynReflectionHost.InitializationState.LocalFunctionStatementSyntaxType),
            nameof(UnityLeanMcp.RoslynReflectionHost.InitializationState.ReturnStatementExpressionProperty),
            nameof(UnityLeanMcp.RoslynReflectionHost.InitializationState.MethodDeclarationIdentifierProperty)
        };

        foreach (var fieldName in requiredFields)
        {
            var state = CreateCompleteSyntaxState(omittedField: fieldName);
            Assert.False(UnityLeanMcp.RoslynReflectionHost.HasRequiredSyntaxMembers(state));
        }
    }

    [Fact]
    public void RoslynReflectionHost_ResetState_ClearsCachedTemplatesAndReflectionHandles()
    {
        UnityLeanMcp.RoslynReflectionHost.ResetState();

        Assert.Null(UnityLeanMcp.RoslynReflectionHost.CurrentState);
        Assert.Null(UnityLeanMcp.RoslynReflectionHost.CodeAnalysisAssembly);
        Assert.Null(UnityLeanMcp.RoslynReflectionHost.RoslynDirectory);
        Assert.Null(UnityLeanMcp.RoslynReflectionHost.ParseTextMethod);
        Assert.Null(UnityLeanMcp.RoslynReflectionHost.CreateFromFileMethod);
        Assert.Null(UnityLeanMcp.RoslynReflectionHost.CreateCompilationMethod);
        Assert.Null(UnityLeanMcp.RoslynReflectionHost.AddSyntaxTreesMethod);
        Assert.Null(UnityLeanMcp.RoslynReflectionHost.EmitMethod);
        Assert.Null(UnityLeanMcp.RoslynReflectionHost.GetRootMethod);
        Assert.Null(UnityLeanMcp.RoslynReflectionHost.DescendantNodesMethod);
        Assert.Null(UnityLeanMcp.RoslynReflectionHost.ParseTextDefaultArgsTemplate);
        Assert.Null(UnityLeanMcp.RoslynReflectionHost.CreateFromFileDefaultArgsTemplate);
        Assert.Null(UnityLeanMcp.RoslynReflectionHost.EmitDefaultArgsTemplate);
        Assert.Null(UnityLeanMcp.RoslynReflectionHost.GetRootInvokeArgs);
        Assert.Null(UnityLeanMcp.RoslynReflectionHost.DescendantNodesInvokeArgs);
        Assert.Null(UnityLeanMcp.RoslynReflectionHost.EmitResultSuccessProperty);
        Assert.Null(UnityLeanMcp.RoslynReflectionHost.EmitResultDiagnosticsProperty);
        Assert.Null(UnityLeanMcp.RoslynReflectionHost.SyntaxNodeSpanProperty);
        Assert.Null(UnityLeanMcp.RoslynReflectionHost.SyntaxNodeParentProperty);
        Assert.Null(UnityLeanMcp.RoslynReflectionHost.TextSpanStartProperty);
        Assert.Null(UnityLeanMcp.RoslynReflectionHost.TextSpanLengthProperty);
        Assert.Null(UnityLeanMcp.RoslynReflectionHost.ReturnStatementExpressionProperty);
        Assert.Null(UnityLeanMcp.RoslynReflectionHost.MethodDeclarationIdentifierProperty);
        Assert.Null(UnityLeanMcp.RoslynReflectionHost.CompilationType);
        Assert.Null(UnityLeanMcp.RoslynReflectionHost.SyntaxTreeType);
        Assert.Null(UnityLeanMcp.RoslynReflectionHost.SyntaxTreeBaseType);
        Assert.Null(UnityLeanMcp.RoslynReflectionHost.MetadataReferenceType);
        Assert.Null(UnityLeanMcp.RoslynReflectionHost.UsingDirectiveSyntaxType);
        Assert.Null(UnityLeanMcp.RoslynReflectionHost.ReturnStatementSyntaxType);
        Assert.Null(UnityLeanMcp.RoslynReflectionHost.MethodDeclarationSyntaxType);
        Assert.Null(UnityLeanMcp.RoslynReflectionHost.SimpleLambdaExpressionSyntaxType);
        Assert.Null(UnityLeanMcp.RoslynReflectionHost.ParenthesizedLambdaExpressionSyntaxType);
        Assert.Null(UnityLeanMcp.RoslynReflectionHost.AnonymousMethodExpressionSyntaxType);
        Assert.Null(UnityLeanMcp.RoslynReflectionHost.LocalFunctionStatementSyntaxType);
        Assert.Null(UnityLeanMcp.RoslynReflectionHost.CompilationOptions);
    }

    [Fact]
    public void RoslynReflectionHost_InitializationState_IsImmutableAndFailsCleanlyForMissingDirectory()
    {
        var fields = typeof(UnityLeanMcp.RoslynReflectionHost.InitializationState).GetFields(
            System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
        Assert.NotEmpty(fields);
        Assert.All(fields, field => Assert.True(field.IsInitOnly, $"Field '{field.Name}' must be readonly."));

        string missingPath = Path.Combine(Path.GetTempPath(), "unity_roslyn_snapshot_missing_" + Guid.NewGuid().ToString("N"));
        var state = new UnityLeanMcp.RoslynReflectionHost.InitializationState(missingPath);

        Assert.False(state.IsSupported);
        Assert.Contains("invalid or does not exist", state.UnsupportedReason);
        Assert.Null(state.CodeAnalysisAssembly);
        Assert.Null(state.RoslynDirectory);
        Assert.Null(state.ParseTextMethod);
        Assert.Null(state.CreateFromFileMethod);
        Assert.Null(state.CompilationOptions);
    }

    [Fact]
    public async Task RoslynReflectionHost_GetSupportStatus_AndResetState_AreConsistentUnderConcurrency()
    {
        string originalContentsPath = UnityEditor.EditorApplication.applicationContentsPath;
        string missingPath = Path.Combine(Path.GetTempPath(), "unity_roslyn_race_missing_" + Guid.NewGuid().ToString("N"));

        try
        {
            UnityEditor.EditorApplication.applicationContentsPath = missingPath;
            UnityLeanMcp.RoslynReflectionHost.ResetState();

            using var start = new System.Threading.ManualResetEventSlim(false);
            var tasks = new Task[6];
            for (int i = 0; i < tasks.Length; i++)
            {
                bool isResetter = i % 2 == 0;
                tasks[i] = Task.Run(() =>
                {
                    start.Wait();
                    for (int iter = 0; iter < 50; iter++)
                    {
                        if (isResetter)
                        {
                            UnityLeanMcp.RoslynReflectionHost.ResetState();
                        }
                        else
                        {
                            var status = UnityLeanMcp.RoslynReflectionHost.GetSupportStatus();
                            Assert.False(status.IsSupported);
                            Assert.NotNull(status.UnsupportedReason);
                            Assert.Null(UnityLeanMcp.RoslynReflectionHost.CurrentState);
                            Assert.Null(UnityLeanMcp.RoslynReflectionHost.ParseTextMethod);
                        }
                    }
                });
            }

            start.Set();
            await Task.WhenAll(tasks);
        }
        finally
        {
            UnityEditor.EditorApplication.applicationContentsPath = originalContentsPath;
            UnityLeanMcp.RoslynReflectionHost.ResetState();
        }
    }

    [Fact]
    public void RoslynReflectionHost_GetCandidateDirectories_OrdersDotNetSdkByPreferCoreClrAndVersion()
    {
        string tempData = Path.Combine(Path.GetTempPath(), "roslyn_candidates_" + Guid.NewGuid().ToString("N"));
        try
        {
            string sdkRoot = Path.Combine(tempData, "DotNetSdk", "sdk");
            Directory.CreateDirectory(Path.Combine(sdkRoot, "9.0.100", "Roslyn", "bincore"));
            Directory.CreateDirectory(Path.Combine(sdkRoot, "10.0.303-preview.1", "Roslyn", "bincore"));
            Directory.CreateDirectory(Path.Combine(sdkRoot, "10.0.303", "Roslyn", "bincore"));

            string scriptingSdkRoot = Path.Combine(tempData, "Resources", "Scripting", "DotNetSdk", "sdk");
            Directory.CreateDirectory(Path.Combine(scriptingSdkRoot, "11.0.100", "Roslyn", "bincore"));

            string[] coreClrDirs = UnityLeanMcp.RoslynReflectionHost.GetCandidateDirectories(tempData, preferCoreClr: true);
            Assert.Equal(Path.Combine(sdkRoot, "10.0.303", "Roslyn", "bincore"), coreClrDirs[0]);
            Assert.Equal(Path.Combine(sdkRoot, "10.0.303-preview.1", "Roslyn", "bincore"), coreClrDirs[1]);
            Assert.Equal(Path.Combine(sdkRoot, "9.0.100", "Roslyn", "bincore"), coreClrDirs[2]);
            Assert.Equal(Path.Combine(scriptingSdkRoot, "11.0.100", "Roslyn", "bincore"), coreClrDirs[3]);

            string[] monoDirs = UnityLeanMcp.RoslynReflectionHost.GetCandidateDirectories(tempData, preferCoreClr: false);
            Assert.Contains("MonoBleedingEdge", monoDirs[0]);
            Assert.Equal(Path.Combine(scriptingSdkRoot, "11.0.100", "Roslyn", "bincore"), monoDirs[monoDirs.Length - 1]);
            Assert.Equal(Path.Combine(sdkRoot, "9.0.100", "Roslyn", "bincore"), monoDirs[monoDirs.Length - 2]);
        }
        finally
        {
            try { Directory.Delete(tempData, recursive: true); } catch { }
        }
    }

    [Fact]
    public void RoslynCompilerHelper_NormalizeAndDeduplicateReferencePaths_NormalizesRuntimeDirAndDeduplicatesBySimpleName()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "roslyn_dedup_" + Guid.NewGuid().ToString("N"));
        string runtimeDir = Path.Combine(tempRoot, "runtime");
        string altDir = Path.Combine(tempRoot, "alt");
        Directory.CreateDirectory(runtimeDir);
        Directory.CreateDirectory(altDir);

        try
        {
            string runtimeSysRuntime = Path.Combine(runtimeDir, "System.Runtime.dll");
            string altSysRuntime = Path.Combine(altDir, "System.Runtime.dll");
            string missingFoo = Path.Combine(altDir, "Foo.dll");
            string existingFoo = Path.Combine(runtimeDir, "Foo.dll");
            string uniqueLib = Path.Combine(altDir, "MyUniqueLib.dll");

            File.WriteAllText(runtimeSysRuntime, "rt");
            File.WriteAllText(altSysRuntime, "alt");
            File.WriteAllText(existingFoo, "foo");
            File.WriteAllText(uniqueLib, "uniq");

            var deduped = UnityLeanMcp.RoslynCompilerHelper.NormalizeAndDeduplicateReferencePaths(
                new[] { altSysRuntime, runtimeSysRuntime, missingFoo, existingFoo, uniqueLib, Path.Combine(altDir, "myuniquelib.dll") },
                runtimeDir,
                tempRoot,
                out var addedPaths);

            Assert.Equal(3, deduped.Count);
            Assert.Equal(3, addedPaths.Count);
            Assert.Equal(Path.GetFullPath(runtimeSysRuntime), deduped[0]);
            Assert.Equal(Path.GetFullPath(existingFoo), deduped[1]);
            Assert.Equal(Path.GetFullPath(uniqueLib), deduped[2]);
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    private static class SampleDefaultArgTargets
    {
        public static string SingleParam(string value) => value;

        public static string MultiParam(
            string value,
            int count = 42,
            System.Threading.CancellationToken token = default,
            string? label = null) => $"{value}:{count}:{token.IsCancellationRequested}:{label}";
    }

    private static UnityLeanMcp.RoslynReflectionHost.InitializationState CreateCompleteSyntaxState(string? omittedField)
    {
        var state = new UnityLeanMcp.RoslynReflectionHost.InitializationState(string.Empty);
        var stateType = typeof(UnityLeanMcp.RoslynReflectionHost.InitializationState);

        var values = new Dictionary<string, object>
        {
            [nameof(UnityLeanMcp.RoslynReflectionHost.InitializationState.GetRootMethod)] = UnityLeanMcp.RoslynReflectionHost.FindGetRootMethod(typeof(FakeCancellationTokenGetRootTree))!,
            [nameof(UnityLeanMcp.RoslynReflectionHost.InitializationState.DescendantNodesMethod)] = UnityLeanMcp.RoslynReflectionHost.FindDescendantNodesMethod(typeof(FakePredicateAndTextSpanNode))!,
            [nameof(UnityLeanMcp.RoslynReflectionHost.InitializationState.SyntaxNodeSpanProperty)] = typeof(FakeSyntaxMemberCarrier).GetProperty(nameof(FakeSyntaxMemberCarrier.Span))!,
            [nameof(UnityLeanMcp.RoslynReflectionHost.InitializationState.SyntaxNodeParentProperty)] = typeof(FakeSyntaxMemberCarrier).GetProperty(nameof(FakeSyntaxMemberCarrier.Parent))!,
            [nameof(UnityLeanMcp.RoslynReflectionHost.InitializationState.TextSpanStartProperty)] = typeof(FakeTextSpan).GetProperty(nameof(FakeTextSpan.Start))!,
            [nameof(UnityLeanMcp.RoslynReflectionHost.InitializationState.TextSpanLengthProperty)] = typeof(FakeTextSpan).GetProperty(nameof(FakeTextSpan.Length))!,
            [nameof(UnityLeanMcp.RoslynReflectionHost.InitializationState.UsingDirectiveSyntaxType)] = typeof(object),
            [nameof(UnityLeanMcp.RoslynReflectionHost.InitializationState.ReturnStatementSyntaxType)] = typeof(object),
            [nameof(UnityLeanMcp.RoslynReflectionHost.InitializationState.MethodDeclarationSyntaxType)] = typeof(object),
            [nameof(UnityLeanMcp.RoslynReflectionHost.InitializationState.SimpleLambdaExpressionSyntaxType)] = typeof(object),
            [nameof(UnityLeanMcp.RoslynReflectionHost.InitializationState.ParenthesizedLambdaExpressionSyntaxType)] = typeof(object),
            [nameof(UnityLeanMcp.RoslynReflectionHost.InitializationState.AnonymousMethodExpressionSyntaxType)] = typeof(object),
            [nameof(UnityLeanMcp.RoslynReflectionHost.InitializationState.LocalFunctionStatementSyntaxType)] = typeof(object),
            [nameof(UnityLeanMcp.RoslynReflectionHost.InitializationState.ReturnStatementExpressionProperty)] = typeof(FakeSyntaxMemberCarrier).GetProperty(nameof(FakeSyntaxMemberCarrier.Expression))!,
            [nameof(UnityLeanMcp.RoslynReflectionHost.InitializationState.MethodDeclarationIdentifierProperty)] = typeof(FakeSyntaxMemberCarrier).GetProperty(nameof(FakeSyntaxMemberCarrier.Identifier))!
        };

        foreach (var entry in values)
        {
            if (entry.Key == omittedField)
            {
                continue;
            }

            stateType.GetField(entry.Key)!.SetValue(state, entry.Value);
        }

        return state;
    }

    private readonly struct FakeTextSpan
    {
        public int Start { get; }
        public int Length { get; }
    }

    private sealed class FakeSyntaxMemberCarrier
    {
        public FakeTextSpan Span { get; }
        public object? Parent { get; }
        public object? Expression { get; }
        public object? Identifier { get; }
    }

    private sealed class FakeTextSpanOnlyNode
    {
        public System.Collections.Generic.IEnumerable<object> DescendantNodes(FakeTextSpan span, bool descendIntoTrivia) =>
            Array.Empty<object>();
    }

    private sealed class FakePredicateAndTextSpanNode
    {
        public System.Collections.Generic.IEnumerable<object> DescendantNodes(FakeTextSpan span, bool descendIntoTrivia) =>
            Array.Empty<object>();

        public System.Collections.Generic.IEnumerable<object> DescendantNodes(Func<FakePredicateAndTextSpanNode, bool>? descendIntoChildren, bool descendIntoTrivia) =>
            Array.Empty<object>();
    }

    private sealed class FakeZeroArgAndTextSpanNode
    {
        public System.Collections.Generic.IEnumerable<object> DescendantNodes(FakeTextSpan span, bool descendIntoTrivia) =>
            Array.Empty<object>();

        public System.Collections.Generic.IEnumerable<object> DescendantNodes() =>
            Array.Empty<object>();
    }

    private sealed class FakeInvalidGetRootTree
    {
        public object GetRoot(int depth) => new object();
    }

    private sealed class FakeCancellationTokenGetRootTree
    {
        public object GetRoot() => new object();
        public object GetRoot(System.Threading.CancellationToken cancellationToken) => new object();
    }

    private sealed class FakeZeroArgGetRootTree
    {
        public object GetRoot() => new object();
    }

    private static int CountOccurrences(string text, string value)
    {
        int count = 0;
        int index = 0;
        while ((index = text.IndexOf(value, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += value.Length;
        }
        return count;
    }
}
