using System;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;
using UnityEditor;
using UnityEditor.Build.Player;
using UnityEditor.Compilation;
using UnityEngine;
using Xunit;

namespace UnityLeanMcp.Mcp.Tests;

[Collection("CommandGate")]
[Trait("Category", "Unit")]
public sealed class UnityInspectCompilePlayerScriptsTests
{
    [Fact]
    public void CompilePlayerScripts_OmittedTarget_UsesActiveBuildTarget()
    {
        using var scope = new UnityInspectTestScope();
        EditorUserBuildSettings.activeBuildTarget = BuildTarget.StandaloneLinux64;

        ScriptCompilationSettings capturedSettings = default;
        string? capturedOutputDir = null;
        bool dirExistedDuringCall = false;

        PlayerBuildInterface.CompilePlayerScriptsFunc = (settings, tempDir) =>
        {
            capturedSettings = settings;
            capturedOutputDir = tempDir;
            dirExistedDuringCall = Directory.Exists(tempDir);
            return new ScriptCompilationResult
            {
                assemblies = new ReadOnlyCollection<string>(new[] { "Assembly-CSharp.dll", "Game.Runtime.dll" })
            };
        };

        string output = Inspect.CompilePlayerScripts(null);

        Assert.Equal(BuildTarget.StandaloneLinux64, capturedSettings.target);
        Assert.Equal(BuildTargetGroup.Standalone, capturedSettings.group);
        Assert.Equal(ScriptCompilationOptions.None, capturedSettings.options);
        Assert.True(dirExistedDuringCall);
        Assert.NotNull(capturedOutputDir);
        Assert.False(Directory.Exists(capturedOutputDir));
        Assert.Equal(BuildTarget.StandaloneLinux64, EditorUserBuildSettings.activeBuildTarget);
        Assert.Equal("Player script compilation succeeded for StandaloneLinux64 (Standalone): 2 assemblies compiled.", output);
    }

    [Fact]
    public void CompilePlayerScripts_ExplicitTarget_CompilesWithoutMutatingActiveTarget()
    {
        using var scope = new UnityInspectTestScope();
        EditorUserBuildSettings.activeBuildTarget = BuildTarget.StandaloneWindows64;

        ScriptCompilationSettings capturedSettings = default;
        PlayerBuildInterface.CompilePlayerScriptsFunc = (settings, _) =>
        {
            capturedSettings = settings;
            return new ScriptCompilationResult
            {
                assemblies = new ReadOnlyCollection<string>(new[] { "Assembly-CSharp.dll" })
            };
        };

        string output = Inspect.CompilePlayerScripts(BuildTarget.Android);

        Assert.Equal(BuildTarget.Android, capturedSettings.target);
        Assert.Equal(BuildTargetGroup.Android, capturedSettings.group);
        Assert.Equal(BuildTarget.StandaloneWindows64, EditorUserBuildSettings.activeBuildTarget);
        Assert.Equal("Player script compilation succeeded for Android (Android): 1 assembly compiled.", output);
    }

    [Fact]
    public void CompilePlayerScripts_UndefinedEnumTarget_RejectsWithSupportedTargetsList()
    {
        using var scope = new UnityInspectTestScope();
        EditorUserBuildSettings.activeBuildTarget = BuildTarget.StandaloneWindows64;
        BuildPipeline.IsBuildTargetSupportedFunc = (_, target) =>
            target == BuildTarget.StandaloneWindows64 || target == BuildTarget.WebGL;
        bool invoked = false;
        PlayerBuildInterface.CompilePlayerScriptsFunc = (_, _) =>
        {
            invoked = true;
            return default;
        };

        string output = Inspect.CompilePlayerScripts((BuildTarget)99999);

        Assert.False(invoked);
        Assert.Contains("Invalid player build target", output);
        Assert.Contains("Active: StandaloneWindows64.", output);
        Assert.Contains("Supported in this Editor: StandaloneWindows64, WebGL.", output);
    }

    [Fact]
    public void CompilePlayerScripts_NoTarget_RejectsWithSupportedTargetsList()
    {
        using var scope = new UnityInspectTestScope();
        EditorUserBuildSettings.activeBuildTarget = BuildTarget.NoTarget;
        BuildPipeline.IsBuildTargetSupportedFunc = (_, target) =>
            target == BuildTarget.StandaloneWindows64 || target == BuildTarget.WebGL;
        bool invoked = false;
        PlayerBuildInterface.CompilePlayerScriptsFunc = (_, _) =>
        {
            invoked = true;
            return default;
        };

        string output = Inspect.CompilePlayerScripts();

        Assert.False(invoked);
        Assert.Contains("BuildTarget.NoTarget", output);
        Assert.Contains("Active: NoTarget.", output);
        Assert.Contains("Supported in this Editor: StandaloneWindows64, WebGL.", output);
    }

    [Fact]
    public void CompilePlayerScripts_UnknownTargetGroup_RejectsWithSupportedTargetsList()
    {
        using var scope = new UnityInspectTestScope();
        EditorUserBuildSettings.activeBuildTarget = BuildTarget.StandaloneWindows64;
        BuildPipeline.GetBuildTargetGroupFunc = target => target switch
        {
            BuildTarget.StandaloneWindows64 => BuildTargetGroup.Standalone,
            _ => BuildTargetGroup.Unknown
        };
        BuildPipeline.IsBuildTargetSupportedFunc = (_, target) => target == BuildTarget.StandaloneWindows64;
        bool invoked = false;
        PlayerBuildInterface.CompilePlayerScriptsFunc = (_, _) =>
        {
            invoked = true;
            return default;
        };

        string output = Inspect.CompilePlayerScripts(BuildTarget.WebGL);

        Assert.False(invoked);
        Assert.Contains("BuildTargetGroup.Unknown", output);
        Assert.Contains("Active: StandaloneWindows64.", output);
        Assert.Contains("Supported in this Editor: StandaloneWindows64.", output);
    }

    [Fact]
    public void CompilePlayerScripts_UnsupportedTarget_RejectsWithSupportedTargetsList()
    {
        using var scope = new UnityInspectTestScope();
        EditorUserBuildSettings.activeBuildTarget = BuildTarget.StandaloneWindows64;
        BuildPipeline.IsBuildTargetSupportedFunc = (_, target) =>
            target == BuildTarget.StandaloneWindows64 || target == BuildTarget.WebGL;
        bool invoked = false;
        PlayerBuildInterface.CompilePlayerScriptsFunc = (_, _) =>
        {
            invoked = true;
            return default;
        };

        string output = Inspect.CompilePlayerScripts(BuildTarget.iOS);

        Assert.False(invoked);
        Assert.Contains("not supported", output);
        Assert.Contains("iOS", output);
        Assert.Contains("Active: StandaloneWindows64.", output);
        Assert.Contains("Supported in this Editor: StandaloneWindows64, WebGL.", output);
    }

    [Fact]
    public void CompilePlayerScripts_UnsupportedTargetWithNoSupportedTargets_ReportsNoneDetected()
    {
        using var scope = new UnityInspectTestScope();
        EditorUserBuildSettings.activeBuildTarget = BuildTarget.StandaloneWindows64;
        BuildPipeline.IsBuildTargetSupportedFunc = (_, _) => false;
        bool invoked = false;
        PlayerBuildInterface.CompilePlayerScriptsFunc = (_, _) =>
        {
            invoked = true;
            return default;
        };

        string output = Inspect.CompilePlayerScripts(BuildTarget.iOS);

        Assert.False(invoked);
        Assert.Contains("not supported", output);
        Assert.Contains("Active: StandaloneWindows64.", output);
        Assert.Contains("No supported player build targets were detected in this Editor.", output);
    }

    [Fact]
    public void CompilePlayerScripts_RejectsPlayModeAndEditorCompilationPreconditions()
    {
        using var scope = new UnityInspectTestScope();
        bool invoked = false;
        PlayerBuildInterface.CompilePlayerScriptsFunc = (_, _) =>
        {
            invoked = true;
            return default;
        };

        EditorApplication.isPlaying = true;
        Assert.Contains("PlayMode", Inspect.CompilePlayerScripts());
        EditorApplication.isPlaying = false;

        EditorApplication.isPlayingOrWillChangePlaymode = true;
        Assert.Contains("PlayMode", Inspect.CompilePlayerScripts());
        EditorApplication.isPlayingOrWillChangePlaymode = false;

        EditorApplication.isCompiling = true;
        Assert.Contains("in progress", Inspect.CompilePlayerScripts());
        EditorApplication.isCompiling = false;

        EditorUtility.scriptCompilationFailed = true;
        Assert.Contains("Editor script compilation has errors", Inspect.CompilePlayerScripts());
        EditorUtility.scriptCompilationFailed = false;

        Assert.False(invoked);
    }

    [Fact]
    public void CompilePlayerScripts_CancelledToken_ThrowsBeforeCompiling()
    {
        using var scope = new UnityInspectTestScope();
        bool invoked = false;
        PlayerBuildInterface.CompilePlayerScriptsFunc = (_, _) =>
        {
            invoked = true;
            return default;
        };

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        Assert.Throws<OperationCanceledException>(() => Inspect.CompilePlayerScripts(cancellationToken: cts.Token));
        Assert.False(invoked);
    }

    [Fact]
    public void CompilePlayerScripts_CapturesAndDeduplicatesDiagnosticsFromBothChannels()
    {
        using var scope = new UnityInspectTestScope();

        PlayerBuildInterface.CompilePlayerScriptsFunc = (_, _) =>
        {
            CompilationPipeline.RaiseAssemblyCompilationFinished(
                "Temp/Assembly-CSharp.dll",
                new[]
                {
                    new CompilerMessage
                    {
                        type = CompilerMessageType.Error,
                        file = "Assets/Scripts/PlayerLeak.cs",
                        line = 12,
                        column = 9,
                        message = "CS0103: The name 'EditorUtility' does not exist in the current context"
                    },
                    new CompilerMessage
                    {
                        type = CompilerMessageType.Warning,
                        file = "Assets/Scripts/PlayerLeak.cs",
                        line = 5,
                        column = 13,
                        message = "CS0219: The variable 'unused' is assigned but its value is never used"
                    }
                });

            // Same error echoed via Unity Console log — should deduplicate
            Application.RaiseLogMessageReceivedThreaded(
                "Assets/Scripts/PlayerLeak.cs(12,9): error CS0103: The name 'EditorUtility' does not exist in the current context",
                "",
                LogType.Error);

            // Unique error only emitted via log channel
            Application.RaiseLogMessageReceivedThreaded(
                "Assets/Scripts/PlatformOnly.cs(22,1): error CS0246: The type or namespace name 'UnityEditor' could not be found",
                "",
                LogType.Error);

            // Non-error log and internal harness log — should be ignored
            Application.RaiseLogMessageReceivedThreaded("Compiling scripts...", "", LogType.Log);
            Application.RaiseLogMessageReceivedThreaded("UnityLeanMcp: internal diagnostic", "", LogType.Error);

            return new ScriptCompilationResult
            {
                assemblies = new ReadOnlyCollection<string>(Array.Empty<string>())
            };
        };

        string output = Inspect.CompilePlayerScripts(BuildTarget.StandaloneWindows64);

        Assert.Contains("Player script compilation failed for StandaloneWindows64 (Standalone): 2 errors, 1 warning.", output);
        Assert.Contains("Errors:", output);
        Assert.Contains("Assets/Scripts/PlayerLeak.cs(12,9): error CS0103: The name 'EditorUtility' does not exist in the current context", output);
        Assert.Contains("Assets/Scripts/PlatformOnly.cs(22,1): error CS0246: The type or namespace name 'UnityEditor' could not be found", output);
        Assert.Contains("Warnings:", output);
        Assert.Contains("Assets/Scripts/PlayerLeak.cs(5,13): warning CS0219:", output);
        Assert.DoesNotContain("Compiling scripts...", output);
        Assert.DoesNotContain("UnityLeanMcp: internal diagnostic", output);

        // Verify deduplication: CS0103 appears only once
        int occurrences = output.Split("CS0103").Length - 1;
        Assert.Equal(1, occurrences);
    }

    [Fact]
    public void CompilePlayerScripts_CapsWarningsAndReportsOmittedCount()
    {
        using var scope = new UnityInspectTestScope();

        PlayerBuildInterface.CompilePlayerScriptsFunc = (_, _) =>
        {
            var messages = Enumerable.Range(1, 15)
                .Select(i => new CompilerMessage
                {
                    type = CompilerMessageType.Warning,
                    file = $"Assets/Scripts/Warn{i}.cs",
                    line = i,
                    column = 1,
                    message = $"CS0168: Warning number {i}"
                })
                .ToArray();

            CompilationPipeline.RaiseAssemblyCompilationFinished("Temp/Assembly-CSharp.dll", messages);
            return new ScriptCompilationResult
            {
                assemblies = new ReadOnlyCollection<string>(new[] { "Assembly-CSharp.dll" })
            };
        };

        string output = Inspect.CompilePlayerScripts(maxWarnings: 3);

        Assert.Contains("Player script compilation succeeded for StandaloneWindows64 (Standalone): 1 assembly compiled, 15 warnings.", output);
        Assert.Contains("Warning number 1", output);
        Assert.Contains("Warning number 3", output);
        Assert.DoesNotContain("Warning number 4", output);
        Assert.Contains("... and 12 more warnings omitted.", output);

        string zeroWarningsOutput = Inspect.CompilePlayerScripts(maxWarnings: 0);
        Assert.Contains("15 warnings", zeroWarningsOutput);
        Assert.DoesNotContain("Warnings:", zeroWarningsOutput);
        Assert.Contains("... and 15 more warnings omitted.", zeroWarningsOutput);
    }

    [Fact]
    public void CompilePlayerScripts_EmptyAssembliesWithoutDiagnostics_ReportsFallbackFailure()
    {
        using var scope = new UnityInspectTestScope();

        PlayerBuildInterface.CompilePlayerScriptsFunc = (_, _) => new ScriptCompilationResult
        {
            assemblies = new ReadOnlyCollection<string>(Array.Empty<string>())
        };

        string output = Inspect.CompilePlayerScripts();

        Assert.Contains("Player script compilation failed", output);
        Assert.Contains("UC0002", output);
    }

    [Fact]
    public void CompilePlayerScripts_ExceptionFromUnityApi_ReportsFailureAndCleansTempDirAndIsolation()
    {
        using var scope = new UnityInspectTestScope();
        string? capturedOutputDir = null;

        PlayerBuildInterface.CompilePlayerScriptsFunc = (_, tempDir) =>
        {
            capturedOutputDir = tempDir;
            throw new InvalidOperationException("Simulated player compile crash");
        };

        string output = Inspect.CompilePlayerScripts();

        Assert.Contains("Player script compilation failed", output);
        Assert.Contains("InvalidOperationException: Simulated player compile crash", output);
        Assert.NotNull(capturedOutputDir);
        Assert.False(Directory.Exists(capturedOutputDir));
        Assert.False(UnityLeanMcpCompilationTracker.IsPlayerScriptCompilationIsolated);
    }

    [Fact]
    public void CompilePlayerScripts_IsolatesCompilationTrackerAndRefreshErrorLogCapture()
    {
        using var scope = new UnityInspectTestScope();
        UnityLeanMcpCompilationTracker.EnsureInitialized();
        SessionState.EraseString(UnityLeanMcpCompilationTracker.AssemblyDiagnosticsKey);
        UnityLeanMcpCompilationTracker.RestoreAssemblyDiagnostics();
        RefreshErrorLogCapture.Clear();

        int epochBefore = UnityLeanMcpCompilationTracker.CurrentCompilationEpoch;
        bool wasCompilingBefore = UnityLeanMcpCompilationTracker.IsCompiling;
        bool wasInProgressBefore = UnityLeanMcpCompilationTracker.CompilationInProgress;
        bool wasFinishedBefore = UnityLeanMcpCompilationTracker.CompilationFinished;

        using var activeRefreshCapture = RefreshErrorLogCapture.StartCapture("op-refresh-test");

        PlayerBuildInterface.CompilePlayerScriptsFunc = (_, _) =>
        {
            Assert.True(UnityLeanMcpCompilationTracker.IsPlayerScriptCompilationIsolated);

            CompilationPipeline.RaiseCompilationStarted();
            CompilationPipeline.RaiseAssemblyCompilationFinished(
                "Temp/Assembly-CSharp.dll",
                new[]
                {
                    new CompilerMessage
                    {
                        type = CompilerMessageType.Error,
                        file = "Assets/Scripts/PlayerOnlyError.cs",
                        line = 7,
                        column = 3,
                        message = "CS0103: Player-only compile error"
                    }
                });
            Application.RaiseLogMessageReceivedThreaded(
                "Assets/Scripts/PlayerOnlyError.cs(7,3): error CS0103: Player-only compile error",
                "",
                LogType.Error);
            CompilationPipeline.RaiseCompilationFinished();

            return new ScriptCompilationResult
            {
                assemblies = new ReadOnlyCollection<string>(Array.Empty<string>())
            };
        };

        string output = Inspect.CompilePlayerScripts();

        Assert.False(UnityLeanMcpCompilationTracker.IsPlayerScriptCompilationIsolated);
        Assert.Contains("PlayerOnlyError.cs(7,3): error CS0103: Player-only compile error", output);

        // Editor compilation tracker and RefreshErrorLogCapture must remain untouched
        Assert.Equal(epochBefore, UnityLeanMcpCompilationTracker.CurrentCompilationEpoch);
        Assert.Equal(wasCompilingBefore, UnityLeanMcpCompilationTracker.IsCompiling);
        Assert.Equal(wasInProgressBefore, UnityLeanMcpCompilationTracker.CompilationInProgress);
        Assert.Equal(wasFinishedBefore, UnityLeanMcpCompilationTracker.CompilationFinished);
        Assert.Equal(string.Empty, SessionState.GetString(UnityLeanMcpCompilationTracker.AssemblyDiagnosticsKey, string.Empty));
        Assert.Empty(RefreshErrorLogCapture.GetCapturedErrors("op-refresh-test"));

        RefreshErrorLogCapture.Clear();
    }

    [Fact]
    public void CompilePlayerScripts_BoundsExcessiveOutputToMaxOutputCharacters()
    {
        using var scope = new UnityInspectTestScope();

        PlayerBuildInterface.CompilePlayerScriptsFunc = (_, _) =>
        {
            var messages = Enumerable.Range(1, 1200)
                .Select(i => new CompilerMessage
                {
                    type = CompilerMessageType.Error,
                    file = $"Assets/Scripts/VeryLongPathForTestingTruncation/FileNumber{i}.cs",
                    line = i,
                    column = 10,
                    message = $"CS0103: The name 'MissingEditorSymbol_{i}' does not exist in the current context"
                })
                .ToArray();

            CompilationPipeline.RaiseAssemblyCompilationFinished("Temp/Assembly-CSharp.dll", messages);
            return new ScriptCompilationResult
            {
                assemblies = new ReadOnlyCollection<string>(Array.Empty<string>())
            };
        };

        string output = Inspect.CompilePlayerScripts();

        Assert.True(output.Length <= Inspect.DefaultMaxOutputCharacters);
        Assert.Contains(Inspect.OutputTruncationMarker, output);
    }

    [Fact]
    public void CompilePlayerScripts_DeduplicatesDiagnosticsWhenOneChannelOmitsCompilerCode()
    {
        using var scope = new UnityInspectTestScope();

        PlayerBuildInterface.CompilePlayerScriptsFunc = (_, _) =>
        {
            // Channel 1 (Unity 7 assemblyCompilationFinished): omits CS0103 code
            CompilationPipeline.RaiseAssemblyCompilationFinished(
                "Temp/Assembly-CSharp.dll",
                new[]
                {
                    new CompilerMessage
                    {
                        type = CompilerMessageType.Error,
                        file = "Assets/Scripts/PlayerLeak.cs",
                        line = 3,
                        column = 8,
                        message = "The name 'UndefinedPlayerOnlySymbol' does not exist in the current context"
                    }
                });

            // Channel 2 (Unity 7 logMessageReceivedThreaded): includes CS0103 code — should upgrade in-place
            Application.RaiseLogMessageReceivedThreaded(
                "Assets/Scripts/PlayerLeak.cs(3,8): error CS0103: The name 'UndefinedPlayerOnlySymbol' does not exist in the current context",
                "",
                LogType.Error);

            // Reverse order: coded warning arrives first, non-coded duplicate arrives second
            Application.RaiseLogMessageReceivedThreaded(
                "Assets/Scripts/PlayerLeak.cs(9,5): warning CS0219: The variable 'x' is assigned but its value is never used",
                "",
                LogType.Warning);
            CompilationPipeline.RaiseAssemblyCompilationFinished(
                "Temp/Assembly-CSharp.dll",
                new[]
                {
                    new CompilerMessage
                    {
                        type = CompilerMessageType.Warning,
                        file = "Assets/Scripts/PlayerLeak.cs",
                        line = 9,
                        column = 5,
                        message = "The variable 'x' is assigned but its value is never used"
                    }
                });

            return new ScriptCompilationResult
            {
                assemblies = new ReadOnlyCollection<string>(Array.Empty<string>())
            };
        };

        string output = Inspect.CompilePlayerScripts(BuildTarget.StandaloneWindows64);

        Assert.Contains("Player script compilation failed for StandaloneWindows64 (Standalone): 1 error, 1 warning.", output);
        Assert.Contains("Assets/Scripts/PlayerLeak.cs(3,8): error CS0103: The name 'UndefinedPlayerOnlySymbol' does not exist in the current context", output);
        Assert.Contains("Assets/Scripts/PlayerLeak.cs(9,5): warning CS0219: The variable 'x' is assigned but its value is never used", output);
        Assert.Equal(1, output.Split("UndefinedPlayerOnlySymbol").Length - 1);
        Assert.Equal(1, output.Split("The variable 'x'").Length - 1);
    }

    [Fact]
    public void CompilePlayerScripts_EmptyAssembliesSucceedsWhenEmptyAssembliesAreAllowed()
    {
        using var scope = new UnityInspectTestScope();
        Inspect.TreatEmptyAssembliesAsFailure = false;

        PlayerBuildInterface.CompilePlayerScriptsFunc = (_, _) => new ScriptCompilationResult
        {
            assemblies = new ReadOnlyCollection<string>(Array.Empty<string>())
        };

        string cleanOutput = Inspect.CompilePlayerScripts(BuildTarget.StandaloneWindows64);
        Assert.Equal("Player script compilation succeeded for StandaloneWindows64 (Standalone).", cleanOutput);

        PlayerBuildInterface.CompilePlayerScriptsFunc = (_, _) =>
        {
            Application.RaiseLogMessageReceivedThreaded(
                "Assets/Scripts/Warn.cs(4,1): warning CS0219: Unused variable",
                "",
                LogType.Warning);
            return new ScriptCompilationResult
            {
                assemblies = new ReadOnlyCollection<string>(Array.Empty<string>())
            };
        };

        string warningOutput = Inspect.CompilePlayerScripts(BuildTarget.StandaloneWindows64);
        Assert.Contains("Player script compilation succeeded for StandaloneWindows64 (Standalone): 1 warning.", warningOutput);
        Assert.Contains("warning CS0219: Unused variable", warningOutput);
    }

    [Fact]
    public void CompilePlayerScripts_IsolatesConsoleLogCaptureFromCompilerLogs()
    {
        using var scope = new UnityInspectTestScope();
        using var evalCapture = new ConsoleLogCapture();

        Application.RaiseLogMessageReceivedThreaded("before compile", "", LogType.Log);

        PlayerBuildInterface.CompilePlayerScriptsFunc = (_, _) =>
        {
            Application.RaiseLogMessageReceivedThreaded(
                "Assets/Scripts/PlayerLeak.cs(10,5): error CS0103: Player-only symbol missing",
                "",
                LogType.Error);
            Application.RaiseLogMessageReceivedThreaded(
                "Assets/Scripts/PlayerLeak.cs(4,5): warning CS0219: Unused",
                "",
                LogType.Warning);
            return new ScriptCompilationResult
            {
                assemblies = new ReadOnlyCollection<string>(Array.Empty<string>())
            };
        };

        string output = Inspect.CompilePlayerScripts(BuildTarget.StandaloneWindows64);

        Application.RaiseLogMessageReceivedThreaded("after compile", "", LogType.Log);

        var capturedEvalLogs = evalCapture.GetLogs();
        Assert.Contains("Player-only symbol missing", output);
        Assert.Equal(2, capturedEvalLogs.Count);
        Assert.Equal("before compile", capturedEvalLogs[0].message);
        Assert.Equal("after compile", capturedEvalLogs[1].message);
    }
}
