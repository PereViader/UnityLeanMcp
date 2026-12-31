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
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("active")]
    [InlineData("ACTIVE")]
    public void CompilePlayerScripts_ActiveOrOmittedTarget_UsesActiveBuildTarget(string? target)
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

        string output = Inspect.CompilePlayerScripts(target);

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
    public void CompilePlayerScripts_ExplicitTarget_ParsesCaseInsensitivelyWithoutMutatingActiveTarget()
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

        string output = Inspect.CompilePlayerScripts("android");

        Assert.Equal(BuildTarget.Android, capturedSettings.target);
        Assert.Equal(BuildTargetGroup.Android, capturedSettings.group);
        Assert.Equal(BuildTarget.StandaloneWindows64, EditorUserBuildSettings.activeBuildTarget);
        Assert.Equal("Player script compilation succeeded for Android (Android): 1 assembly compiled.", output);
    }

    [Theory]
    [InlineData("NotARealTarget")]
    [InlineData("19")]
    [InlineData("-2")]
    public void CompilePlayerScripts_InvalidOrNumericTarget_RejectsBeforeCompiling(string invalidTarget)
    {
        using var scope = new UnityInspectTestScope();
        bool invoked = false;
        PlayerBuildInterface.CompilePlayerScriptsFunc = (_, _) =>
        {
            invoked = true;
            return default;
        };

        string output = Inspect.CompilePlayerScripts(invalidTarget);

        Assert.False(invoked);
        Assert.Contains("Invalid player build target", output);
    }

    [Fact]
    public void CompilePlayerScripts_NoTarget_RejectsBeforeCompiling()
    {
        using var scope = new UnityInspectTestScope();
        EditorUserBuildSettings.activeBuildTarget = BuildTarget.NoTarget;
        bool invoked = false;
        PlayerBuildInterface.CompilePlayerScriptsFunc = (_, _) =>
        {
            invoked = true;
            return default;
        };

        string output = Inspect.CompilePlayerScripts();

        Assert.False(invoked);
        Assert.Contains("BuildTarget.NoTarget", output);
    }

    [Fact]
    public void CompilePlayerScripts_UnknownTargetGroup_RejectsBeforeCompiling()
    {
        using var scope = new UnityInspectTestScope();
        BuildPipeline.GetBuildTargetGroupFunc = _ => BuildTargetGroup.Unknown;
        bool invoked = false;
        PlayerBuildInterface.CompilePlayerScriptsFunc = (_, _) =>
        {
            invoked = true;
            return default;
        };

        string output = Inspect.CompilePlayerScripts("WebGL");

        Assert.False(invoked);
        Assert.Contains("BuildTargetGroup.Unknown", output);
    }

    [Fact]
    public void CompilePlayerScripts_UnsupportedTarget_RejectsBeforeCompiling()
    {
        using var scope = new UnityInspectTestScope();
        BuildPipeline.IsBuildTargetSupportedFunc = (_, _) => false;
        bool invoked = false;
        PlayerBuildInterface.CompilePlayerScriptsFunc = (_, _) =>
        {
            invoked = true;
            return default;
        };

        string output = Inspect.CompilePlayerScripts("iOS");

        Assert.False(invoked);
        Assert.Contains("not supported", output);
        Assert.Contains("iOS", output);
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

        string output = Inspect.CompilePlayerScripts("StandaloneWindows64");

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
}
