using System.Reflection;
using System.Text;
using UnityEditor;
using UnityEditor.Compilation;
using UnityEditor.TestTools.TestRunner.Api;
using UnityLeanMcp;

namespace UnityLeanMcp.Mcp.Tests;

[Trait("Category", "Unit")]
[Collection("CommandGate")]
public sealed class CompilationInputIdentityCalculatorTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "UnityLeanMcp_IdentityTests_" + Guid.NewGuid().ToString("N"));
    private readonly string _editorContents = Path.Combine(Path.GetTempPath(), "UnityLeanMcp_EditorContents_" + Guid.NewGuid().ToString("N"));
    private readonly string _previousProjectRoot = UnityLeanMcpPaths.ProjectRoot;
    private readonly string _previousEditorContents = EditorApplication.applicationContentsPath;

    public CompilationInputIdentityCalculatorTests()
    {
        Directory.CreateDirectory(_root);
        Directory.CreateDirectory(Path.Combine(_root, "Assets"));
        Directory.CreateDirectory(Path.Combine(_root, "Packages"));
        Directory.CreateDirectory(_editorContents);

        UnityLeanMcpPaths.ProjectRoot = _root;
        Directory.CreateDirectory(UnityLeanMcpPaths.TempDir);
        EditorApplication.applicationContentsPath = _editorContents;
        EditorApplication.isCompiling = false;
        EditorApplication.isUpdating = false;
        UnityCommandGate.ForceReset();
        UnityCommandGate.RetryThrottleMs = 0;
        TestRunnerApi.ActiveStateKnown = true;
        TestRunnerApi.Active = false;
        UnityLeanMcpCompilationTracker.IsCompiling = false;
        UnityLeanMcpCompilationTracker.IsUpdating = false;
        UnityLeanMcpCompilationTracker.RefreshRequired = false;
        UnityLeanMcpCompilationTracker.RefreshPending = false;
        UnityLeanMcpCompilationTracker.AwaitingCompilationStart = false;
        UnityLeanMcpCompilationTracker.CompilationInProgress = false;
        UnityLeanMcpCompilationTracker.ScriptCompilationFailed = false;
        SessionState.EraseString(CoverageLifecycleManager.CoverageAttemptKey);
        CoverageLifecycleManager.ClearCapturedCoverage();
        UnityEngine.TestTools.Coverage.enabled = false;
    }

    [Fact]
    public void ComputeCompilationInputIdentity_QueriesCompilationPipelineOncePerCall()
    {
        var sourcePaths = new List<string>();
        for (int i = 0; i < 12; i++)
        {
            string file = Path.Combine(_root, "Assets", $"Script{i:D2}.cs");
            File.WriteAllText(file, $"public class Script{i:D2} {{ public int Value => {i}; }}");
            sourcePaths.Add(file);
        }

        string pluginPath = Path.Combine(_root, "Assets", "Plugin.dll");
        File.WriteAllBytes(pluginPath, Encoding.UTF8.GetBytes("dummy-plugin-bytes"));

        int getAssembliesCalls = 0;
        int getPrecompiledCalls = 0;
        CompilationPipeline.GetAssembliesFunc = () =>
        {
            getAssembliesCalls++;
            return new[]
            {
                new UnityEditor.Compilation.Assembly
                {
                    name = "Assembly-CSharp",
                    sourceFiles = sourcePaths.ToArray()
                }
            };
        };
        CompilationPipeline.GetPrecompiledAssemblyPathsFunc = () =>
        {
            getPrecompiledCalls++;
            return new[] { pluginPath };
        };

        string fullIdentity = CompilationInputIdentityCalculator.ComputeCompilationInputIdentity(out string diskIdentity);
        Assert.False(string.IsNullOrEmpty(fullIdentity));
        Assert.False(string.IsNullOrEmpty(diskIdentity));
        Assert.Equal(1, getAssembliesCalls);
        Assert.Equal(1, getPrecompiledCalls);

        getAssembliesCalls = 0;
        getPrecompiledCalls = 0;
        string filesOnlyIdentity = CompilationInputIdentityCalculator.ComputeCompilationInputFilesIdentity();
        Assert.Equal(diskIdentity, filesOnlyIdentity);
        Assert.Equal(1, getAssembliesCalls);
        Assert.Equal(1, getPrecompiledCalls);
    }

    [Fact]
    public void ComputeCompilationInputIdentity_ParallelHashingIsDeterministicAndDetectsContentAndMembershipChanges()
    {
        var sourcePaths = new List<string>();
        for (int i = 0; i < 24; i++)
        {
            string file = Path.Combine(_root, "Assets", $"File{i:D2}.cs");
            File.WriteAllText(file, $"// content {i}\npublic class C{i:D2} {{}}\n");
            sourcePaths.Add(file);
        }

        string pkgCacheDir = Path.Combine(_root, "Library", "PackageCache", "com.test.pkg@1.0.0");
        Directory.CreateDirectory(pkgCacheDir);
        string pkgFile = Path.Combine(pkgCacheDir, "Immutable.cs");
        File.WriteAllText(pkgFile, "public class ImmutablePkg {}");
        sourcePaths.Add(pkgFile);

        string editorFile = Path.Combine(_editorContents, "EngineApi.cs");
        File.WriteAllText(editorFile, "public class EngineApi {}");
        sourcePaths.Add(editorFile);

        // Include a missing path and a directory path to ensure both hash cleanly as "missing".
        string missingFile = Path.Combine(_root, "Assets", "DoesNotExist.cs");
        string directoryAsSource = Path.Combine(_root, "Assets", "SubDir");
        Directory.CreateDirectory(directoryAsSource);
        sourcePaths.Add(missingFile);
        sourcePaths.Add(directoryAsSource);

        CompilationPipeline.GetAssembliesFunc = () => new[]
        {
            new UnityEditor.Compilation.Assembly
            {
                name = "Assembly-CSharp",
                sourceFiles = sourcePaths.ToArray()
            }
        };

        string firstFull = CompilationInputIdentityCalculator.ComputeCompilationInputIdentity(out string firstDisk);
        string secondFull = CompilationInputIdentityCalculator.ComputeCompilationInputIdentity(out string secondDisk);
        Assert.Equal(firstFull, secondFull);
        Assert.Equal(firstDisk, secondDisk);
        Assert.Equal(firstDisk, CompilationInputIdentityCalculator.ComputeCompilationInputFilesIdentity());

        // 1-byte content mutation on a mutable file must change both identities.
        File.WriteAllText(sourcePaths[10], "// content 10!\npublic class C10 {}\n");
        string afterEditFull = CompilationInputIdentityCalculator.ComputeCompilationInputIdentity(out string afterEditDisk);
        Assert.NotEqual(firstFull, afterEditFull);
        Assert.NotEqual(firstDisk, afterEditDisk);

        // Adding a new mutable file must change both identities.
        string addedFile = Path.Combine(_root, "Assets", "Added.cs");
        File.WriteAllText(addedFile, "public class Added {}");
        string afterAddFull = CompilationInputIdentityCalculator.ComputeCompilationInputIdentity(out string afterAddDisk);
        Assert.NotEqual(afterEditFull, afterAddFull);
        Assert.NotEqual(afterEditDisk, afterAddDisk);

        // Updating an immutable package file's content and size must invalidate its cached digest.
        File.WriteAllText(pkgFile, "public class ImmutablePkg { public int Changed; }");
        string afterPkgEditFull = CompilationInputIdentityCalculator.ComputeCompilationInputIdentity(out _);
        Assert.NotEqual(afterAddFull, afterPkgEditFull);
    }

    [Fact]
    public void ComputeCompilationInputIdentity_SingleLockedFileInParallelPath_UnwrapsIOException()
    {
        var files = new List<string>();
        for (int i = 0; i < 12; i++)
        {
            string file = Path.Combine(_root, "Assets", $"LockTarget{i:D2}.cs");
            File.WriteAllText(file, $"public class LockTarget{i:D2} {{}}");
            files.Add(file);
        }

        // Only meaningful on platforms enforcing mandatory FileShare.None locks (Windows).
        if (!OperatingSystem.IsWindows())
            return;

        using var locked = new FileStream(files[5], FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        Assert.Throws<IOException>(() => CompilationInputIdentityCalculator.ComputeCompilationInputIdentity());
    }

    [Fact]
    public void GetCoverageHandler_WriteCoverage_SkipsIdentityComputationWhenInputsChangedDuringRun()
    {
        SessionState.SetString(
            CoverageLifecycleManager.CapturedCoverageKey,
            "{\"runId\":\"obsolete-run\",\"inputIdentity\":\"abc\",\"inputsChangedDuringRun\":true,\"files\":[]}");

        int getAssembliesCalls = 0;
        CompilationPipeline.GetAssembliesFunc = () =>
        {
            getAssembliesCalls++;
            throw new InvalidOperationException("CompilationPipeline should not be queried for an already-obsolete snapshot.");
        };

        using var stream = new MemoryStream();
        using var writer = new StreamWriter(stream) { AutoFlush = true };
        GetCoverageHandler.WriteCoverage(
            new List<string> { Path.Combine(_root, "Assets", "Any.cs") },
            _root.Replace('\\', '/') + "/",
            writer);

        string response = Encoding.UTF8.GetString(stream.ToArray()).TrimStart('\uFEFF').Trim();
        Assert.StartsWith("FAILURE Coverage data is obsolete", response, StringComparison.Ordinal);
        Assert.Equal(0, getAssembliesCalls);
    }

    [Fact]
    public void ContinueCoveragePreparation_EnablingPhase_VerifiesInputsOnceAndStartsTestsOnSameTick()
    {
        const string runId = "enabling-single-hash";
        string scriptPath = Path.Combine(_root, "Assets", "Sample.cs");
        File.WriteAllText(scriptPath, "public class Sample {}");

        int getAssembliesCalls = 0;
        CompilationPipeline.GetAssembliesFunc = () =>
        {
            getAssembliesCalls++;
            return new[]
            {
                new UnityEditor.Compilation.Assembly
                {
                    name = "Assembly-CSharp",
                    sourceFiles = new[] { scriptPath }
                }
            };
        };

        bool testsExecuted = false;
        UnityEditor.TestTools.TestRunner.Api.TestRunnerApi.OnExecuteWithGuid = _ =>
        {
            testsExecuted = true;
            return "test-job-guid";
        };

        Assert.Equal(BeginGateResult.Started, UnityCommandGate.TryBegin(OperationKinds.Test, runId, OperationStatus.Running, out _));
        string stateJson = "{\"runId\":\"" + runId + "\",\"mode\":\"editmode\",\"coverage\":true}";
        File.WriteAllText(UnityLeanMcpPaths.TestRunningFile, stateJson);
        RunTestsHandler.ClearCachedRunState();

        CoverageLifecycleManager.BeginCoverageAttempt(runId);
        CoverageLifecycleManager.ObserveCompilationStarted();
        CoverageLifecycleManager.ObserveCompilationFinished();
        for (int i = 0; i < 5; i++)
            Assert.Equal(i == 4, CoverageLifecycleManager.AdvanceCoverageLifecycle(runId, restoration: false));

        Assert.True(CoverageLifecycleManager.EstablishCoverageBaseline(runId));
        Assert.Equal(CoverageAttemptPhase.Enabling, CoverageLifecycleManager.GetCoverageAttemptPhase(runId));
        Assert.True(UnityEngine.TestTools.Coverage.enabled);

        CoverageLifecycleManager.ObserveCompilationStarted();
        CoverageLifecycleManager.ObserveCompilationFinished();
        // Advance 4 of the 5 idle settle updates so the next ContinueCoveragePreparation tick settles Enabling.
        for (int i = 0; i < 4; i++)
            Assert.False(CoverageLifecycleManager.AdvanceCoverageLifecycle(runId, restoration: false));

        RunTestsHandler.ScheduleCoveragePreparation(runId);
        getAssembliesCalls = 0;

        MethodInfo continuePrep = typeof(RunTestsHandler).GetMethod("ContinueCoveragePreparation", BindingFlags.Static | BindingFlags.NonPublic)!;
        continuePrep.Invoke(null, null);

        Assert.True(testsExecuted);
        Assert.Equal(1, getAssembliesCalls);
        Assert.Equal(CoverageAttemptPhase.Starting, CoverageLifecycleManager.GetCoverageAttemptPhase(runId));
    }

    [Fact]
    public void ComputeCompilationInputIdentity_Unity7SnapshotWithoutCompilerOptions_HashesProjectFileOutsideDiskIdentity()
    {
        string sourceFile = Path.Combine(_root, "Assets", "Sample.cs");
        File.WriteAllText(sourceFile, "public class Sample {}");

        string csprojPath = Path.Combine(_root, "Assembly-CSharp.csproj");
        File.WriteAllText(csprojPath, "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><LangVersion>9.0</LangVersion></PropertyGroup></Project>");

        var snapshot = new CompiledProjectSnapshot
        {
            Name = "Assembly-CSharp",
            OutputPath = Path.Combine(_root, "Library", "ScriptAssemblies", "Assembly-CSharp.dll"),
            ProjectFilePath = csprojPath,
            IsEditorOnly = false,
            Defines = new[] { "UNITY_7000_0_OR_NEWER" },
            SourceFiles = new[] { sourceFile },
            ReferencePaths = Array.Empty<string>(),
            ReferencedProjectNames = Array.Empty<string>(),
            CompilerOptions = null
        };

        string fullBefore = CompilationInputIdentityCalculator.ComputeCompilationInputIdentity(
            new[] { snapshot }, Array.Empty<string>(), out string diskBefore);

        File.WriteAllText(csprojPath, "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><LangVersion>12.0</LangVersion></PropertyGroup></Project>");

        string fullAfter = CompilationInputIdentityCalculator.ComputeCompilationInputIdentity(
            new[] { snapshot }, Array.Empty<string>(), out string diskAfter);

        Assert.NotEqual(fullBefore, fullAfter);
        Assert.Equal(diskBefore, diskAfter);

        string filesOnly = CompilationInputIdentityCalculator.ComputeCompilationInputFilesIdentity(
            new[] { snapshot }, Array.Empty<string>());
        Assert.Equal(diskBefore, filesOnly);

        snapshot.IsEditorOnly = true;
        string fullEditorOnly = CompilationInputIdentityCalculator.ComputeCompilationInputIdentity(
            new[] { snapshot }, Array.Empty<string>(), out _);
        Assert.NotEqual(fullAfter, fullEditorOnly);
    }

    public void Dispose()
    {
        MethodInfo stopPrep = typeof(RunTestsHandler).GetMethod("StopCoveragePreparation", BindingFlags.Static | BindingFlags.NonPublic)!;
        stopPrep.Invoke(null, null);

        UnityCommandGate.ForceReset();
        UnityCommandGate.RetryThrottleMs = 100;
        TestRunnerApi.ActiveStateKnown = true;
        TestRunnerApi.Active = false;
        RunTestsHandler.s_CurrentTestJobGuid = null!;
        RunTestsHandler.ClearCachedRunState();
        UnityEditor.TestTools.TestRunner.Api.TestRunnerApi.OnExecute = null;
        UnityEditor.TestTools.TestRunner.Api.TestRunnerApi.OnExecuteWithGuid = null;
        UnityEditor.TestTools.TestRunner.Api.TestRunnerApi.OnCancelTestRun = null;
        UnityEditor.TestTools.TestRunner.Api.TestRunnerApi.LastRegisteredCallbacks = null;
        UnityEngine.TestTools.Coverage.enabled = false;
        UnityEngine.TestTools.Coverage.SetEnabledAction = null;
        SessionState.EraseString(CoverageLifecycleManager.CoverageAttemptKey);
        CoverageLifecycleManager.ClearCapturedCoverage();
        CompilationPipeline.GetAssembliesFunc = null;
        CompilationPipeline.GetPrecompiledAssemblyPathsFunc = null;
        CompilationPipeline.RequestScriptCompilationAction = null;
        EditorApplication.applicationContentsPath = _previousEditorContents;
        EditorApplication.isCompiling = false;
        EditorApplication.isUpdating = false;
        UnityLeanMcpCompilationTracker.IsCompiling = false;
        UnityLeanMcpCompilationTracker.IsUpdating = false;
        UnityLeanMcpCompilationTracker.RefreshRequired = true;
        UnityLeanMcpCompilationTracker.RefreshPending = false;
        UnityLeanMcpCompilationTracker.AwaitingCompilationStart = false;
        UnityLeanMcpCompilationTracker.CompilationInProgress = false;
        UnityLeanMcpCompilationTracker.ScriptCompilationFailed = false;
        UnityLeanMcpPaths.ProjectRoot = _previousProjectRoot;

        try { Directory.Delete(_root, true); } catch { }
        try { Directory.Delete(_editorContents, true); } catch { }
    }
}
