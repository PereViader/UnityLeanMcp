using System.Reflection;
using UnityEditor;
using UnityEditor.TestTools.TestRunner.Api;
using UnityLeanMcp;

namespace UnityLeanMcp.Mcp.Tests;

[Trait("Category", "Unit")]
[Collection("CommandGate")]
public sealed class CommandGatePublicationTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
    private readonly string _previousProjectRoot = UnityLeanMcpPaths.ProjectRoot;
    public CommandGatePublicationTests()
    {
        Directory.CreateDirectory(_root);
        UnityLeanMcpPaths.ProjectRoot = _root;
        Directory.CreateDirectory(UnityLeanMcpPaths.TempDir);
        UnityCommandGate.ForceReset();
        UnityCommandGate.RetryThrottleMs = 0;
        SessionState.EraseString("UnityLeanMcp_PendingResult");
        TestRunnerApi.ActiveStateKnown = true;
        TestRunnerApi.Active = false;
        CancelOperationHandler.CancelRouteHook = null;
        UnityCommandGate.WriteAtomicHook = null;
        UnityLeanMcpDispatcher.Clear();
    }

    [Theory]
    [InlineData("refresh")]
    [InlineData("recompile")]
    public void BrokenCompilationAcknowledgementDoesNotSkipAcceptedWork(string kind)
    {
        string operationId = Guid.NewGuid().ToString("N");
        var handler = new CompilationProbe(kind);
        using var stream = new MemoryStream();
        using var writer = new BrokenAcknowledgementWriter(stream);
        // The network writer fails after admission. The real handler still runs
        // its backing work exactly once: a clean refresh settles immediately to
        // its correlated result, while a recompile remains owned until settled.
        try { handler.Handle(operationId, writer); }
        catch (IOException) { }
        Assert.Equal(1, handler.Executions);
        if (kind == OperationKinds.Refresh)
        {
            Assert.True(File.Exists(UnityLeanMcpPaths.GetRefreshResultFile(operationId)));
            Assert.Null(UnityCommandGate.ReadSnapshot());
        }
        else
        {
            Assert.True(UnityCommandGate.IsOwnedBy(operationId, kind));
        }
    }

    [Theory]
    [InlineData("refresh")]
    [InlineData("recompile")]
    public void RequestedCompilationReloadPublishesInterruptionInsteadOfRemainingOwned(string kind)
    {
        string? published = null;
        UnityCommandGate.WriteAtomicHook = (_, json, _) => published = json;
        Assert.Equal(BeginGateResult.Started, UnityCommandGate.TryBegin(kind, "not-started", "Requested", out _));
        typeof(UnityCommandGate).GetField("s_Snapshot", BindingFlags.NonPublic | BindingFlags.Static)!.SetValue(null, null);

        UnityCommandGate.InitializeMainThread();

        Assert.NotNull(published);
        using var document = System.Text.Json.JsonDocument.Parse(published);
        Assert.Equal("not-started", document.RootElement.GetProperty("operationId").GetString());
        Assert.True(document.RootElement.GetProperty("interrupted").GetBoolean());
        Assert.False(document.RootElement.GetProperty("success").GetBoolean());
        Assert.Null(UnityCommandGate.ReadSnapshot());
    }

    private sealed class CompilationProbe(string kind) : CompilationCommandHandlerBase
    {
        public int Executions { get; private set; }
        protected override string OperationKind => kind;
        protected override string StatusWord => "REFRESHING";
        protected override void ExecuteCompilation() => Executions++;
    }
    private sealed class BrokenAcknowledgementWriter(Stream stream) : StreamWriter(stream)
    {
        public override void Flush() => throw new IOException("socket closed before acknowledgement");
    }

    private sealed class ThrowingCoverageWriter(Stream stream) : StreamWriter(stream)
    {
        public override void WriteLine(string? value) => throw new IOException("injected coverage response failure");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CompletedTestsRestoreCoverageBeforePublicationAndRetainPendingPayloadAcrossReload(bool previouslyEnabled)
    {
        const string runId = "coverage-complete";
        const string payload = "{\"runId\":\"coverage-complete\",\"success\":true,\"resultState\":\"Passed\"}";
        string path = Path.Combine(_root, "coverage-result.json");
        UnityEngine.TestTools.Coverage.enabled = previouslyEnabled;
        Assert.Equal(BeginGateResult.Started, UnityCommandGate.TryBegin("test", runId, "running", out _));
        CoverageLifecycleManager.BeginCoverageAttempt(runId);
        PrepareCoverageForRun(runId);
        RunTestsHandler.MarkCoverageRunStarted(runId);
        RunTestsHandler.MarkCoverageRunCompleted(runId, complete: true);
        UnityCommandGate.WriteAtomicHook = (_, _, _) =>
        {
            Assert.Equal(previouslyEnabled, UnityEngine.TestTools.Coverage.enabled);
            Assert.NotEmpty(SessionState.GetString(CoverageLifecycleManager.CapturedCoverageKey, "")!);
            throw new IOException("locked result");
        };

        UnityCommandGate.PublishResult("test", runId, path, payload);

        if (!previouslyEnabled)
        {
            CoverageLifecycleManager.ObserveCompilationStarted();
            CoverageLifecycleManager.ObserveCompilationFinished();
        }

        Assert.Equal(previouslyEnabled, UnityEngine.TestTools.Coverage.enabled);
        Assert.True(UnityCommandGate.IsOwnedBy(runId, "test"));
        Assert.True(UnityCommandGate.HasPendingResult(runId));
        Assert.NotEmpty(SessionState.GetString(CoverageLifecycleManager.CoverageAttemptKey, "")!);
        string captured = SessionState.GetString(CoverageLifecycleManager.CapturedCoverageKey, "")!;
        for (int i = 0; i < 6; i++) EditorApplication.Tick();
        Assert.True(string.IsNullOrEmpty(SessionState.GetString(CoverageLifecycleManager.CoverageAttemptKey, "")),
            SessionState.GetString(CoverageLifecycleManager.CoverageAttemptKey, "")!);
        Assert.True(UnityCommandGate.HasPendingResult(runId));
        typeof(PendingResultPublisher).GetField("s_PendingResult", BindingFlags.NonPublic | BindingFlags.Static)!.SetValue(null, null);
        typeof(UnityCommandGate).GetField("s_Snapshot", BindingFlags.NonPublic | BindingFlags.Static)!.SetValue(null, null);
        UnityCommandGate.WriteAtomicHook = (p, json, _) => File.WriteAllText(p, json);
        UnityCommandGate.InitializeMainThread();
        Assert.Equal(captured, SessionState.GetString(CoverageLifecycleManager.CapturedCoverageKey, "")!);
        Assert.Null(UnityCommandGate.ReadSnapshot());
        var result = UnityEngine.JsonUtility.FromJson<UnityLeanMcp.UnityTestRunResult>(File.ReadAllText(path));
        Assert.Equal("available", result!.coverageStatus);
        Assert.Null(UnityCommandGate.ReadSnapshot());
    }

    [Fact]
    public void CoverageCaptureFailureRestoresProfilerAndDoesNotLosePendingTestResult()
    {
        const string runId = "capture-error";
        UnityEngine.TestTools.Coverage.enabled = false;
        UnityCommandGate.TryBegin("test", runId, "running", out _);
        CoverageLifecycleManager.BeginCoverageAttempt(runId);
        PrepareCoverageForRun(runId);
        RunTestsHandler.MarkCoverageRunStarted(runId);
        RunTestsHandler.MarkCoverageRunCompleted(runId, complete: true);
        UnityEditor.Compilation.CompilationPipeline.GetAssembliesFunc = () => throw new InvalidOperationException("capture failed");
        string path = Path.Combine(_root, "capture-error.json");
        UnityCommandGate.PublishResult("test", runId, path, "{\"runId\":\"capture-error\",\"success\":true,\"resultState\":\"Passed\"}");
        CoverageLifecycleManager.ObserveCompilationStarted();
        CoverageLifecycleManager.ObserveCompilationFinished();
        Assert.False(UnityEngine.TestTools.Coverage.enabled);
        Assert.True(UnityCommandGate.HasPendingResult(runId));
        Assert.True(UnityCommandGate.IsOwnedBy(runId, "test"));
        for (int i = 0; i < 6; i++) EditorApplication.Tick();
        var result = UnityEngine.JsonUtility.FromJson<UnityLeanMcp.UnityTestRunResult>(File.ReadAllText(path));
        Assert.Equal("unavailable", result!.coverageStatus);
        Assert.Contains("capture failed", result.coverageMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Null(UnityCommandGate.ReadSnapshot());
    }

    [Theory]
    [InlineData("setting")]
    [InlineData("refresh")]
    [InlineData("request")]
    public void CoverageRestorationRetriesTransientUnityApiFailuresBeforePublishing(string failurePoint)
    {
        const string runId = "coverage-restore-retry";
        bool previouslyEnabled = failurePoint != "setting";
        UnityEngine.TestTools.Coverage.enabled = previouslyEnabled;
        Assert.Equal(BeginGateResult.Started, UnityCommandGate.TryBegin(OperationKinds.Test, runId, OperationStatus.Running, out _));
        CoverageLifecycleManager.BeginCoverageAttempt(runId);
        PrepareCoverageForRun(runId);
        RunTestsHandler.MarkCoverageRunStarted(runId);
        RunTestsHandler.MarkCoverageRunCompleted(runId, complete: true);
        string path = Path.Combine(_root, "coverage-restore-retry.json");
        UnityCommandGate.WriteAtomicHook = (p, json, _) => File.WriteAllText(p, json);

        int failuresRemaining = 1;
        if (failurePoint == "setting")
        {
            UnityEngine.TestTools.Coverage.SetEnabledAction = value =>
            {
                if (!value && failuresRemaining-- > 0) throw new IOException("temporary setting failure");
            };
        }
        else
        {
            UnityLeanMcpCompilationTracker.RefreshRequired = true;
            if (failurePoint == "refresh")
            {
                UnityEditor.AssetDatabase.RefreshFunc = _ =>
                {
                    if (failuresRemaining-- > 0) throw new IOException("temporary refresh failure");
                };
            }
            else
            {
                UnityEditor.Compilation.CompilationPipeline.RequestScriptCompilationAction = () =>
                {
                    if (failuresRemaining-- > 0) throw new IOException("temporary compilation request failure");
                    CoverageLifecycleManager.ObserveCompilationStarted();
                    CoverageLifecycleManager.ObserveCompilationFinished();
                };
            }
        }

        UnityCommandGate.PublishResult(OperationKinds.Test, runId, path,
            "{\"runId\":\"coverage-restore-retry\",\"success\":true,\"resultState\":\"Passed\"}");

        Assert.True(UnityCommandGate.IsOwnedBy(runId, OperationKinds.Test));
        Assert.True(UnityCommandGate.HasPendingResult(runId));
        Assert.False(File.Exists(path));

        UnityEngine.TestTools.Coverage.SetEnabledAction = null;
        UnityEditor.AssetDatabase.RefreshFunc = null;
        UnityEditor.Compilation.CompilationPipeline.RequestScriptCompilationAction = () =>
        {
            CoverageLifecycleManager.ObserveCompilationStarted();
            CoverageLifecycleManager.ObserveCompilationFinished();
        };
        for (int i = 0; i < 8 && !File.Exists(path); i++) EditorApplication.Tick();

        Assert.True(File.Exists(path));
        Assert.False(UnityCommandGate.IsOwnedBy(runId, OperationKinds.Test));
        Assert.Equal(previouslyEnabled, UnityEngine.TestTools.Coverage.enabled);
        var result = UnityEngine.JsonUtility.FromJson<UnityLeanMcp.UnityTestRunResult>(File.ReadAllText(path));
        Assert.Equal("available", result!.coverageStatus);
    }

    [Theory]
    [InlineData("begin-refresh")]
    [InlineData("begin-request")]
    [InlineData("begin-request-started")]
    [InlineData("enable-setting")]
    public void CoveragePreparationFailurePublishesOnlyAfterRecoveryAndRetainsOwnership(string failurePoint)
    {
        string runId = "coverage-prepare-" + failurePoint;
        string responsePath = UnityLeanMcpPaths.GetTestResultsFile(runId);
        UnityEngine.TestTools.Coverage.enabled = false;
        TestRunnerApi.ActiveStateKnown = true;
        TestRunnerApi.Active = false;
        UnityLeanMcpCompilationTracker.IsCompiling = false;
        UnityLeanMcpCompilationTracker.IsUpdating = false;
        UnityLeanMcpCompilationTracker.RefreshRequired = false;
        UnityLeanMcpCompilationTracker.RefreshPending = false;
        UnityLeanMcpCompilationTracker.AwaitingCompilationStart = false;
        UnityLeanMcpCompilationTracker.CompilationInProgress = false;
        UnityLeanMcpCompilationTracker.ScriptCompilationFailed = false;
        UnityEditor.EditorApplication.isCompiling = false;
        UnityEditor.EditorApplication.isUpdating = false;
        SessionState.SetString(CoverageLifecycleManager.CapturedCoverageKey,
            "{\"runId\":\"prior-coverage\",\"inputIdentity\":\"prior\",\"files\":[]}");

        int testsExecuted = 0;
        UnityEditor.TestTools.TestRunner.Api.TestRunnerApi.OnExecute = _ => testsExecuted++;
        if (failurePoint == "begin-refresh")
        {
            UnityEditor.AssetDatabase.RefreshFunc = _ => throw new IOException("injected baseline refresh failure");
        }
        else if (failurePoint == "begin-request")
        {
            UnityEditor.Compilation.CompilationPipeline.RequestScriptCompilationAction = () =>
                throw new IOException("injected baseline compilation request failure");
        }
        else if (failurePoint == "begin-request-started")
        {
            UnityEditor.Compilation.CompilationPipeline.RequestScriptCompilationAction = () =>
            {
                CoverageLifecycleManager.ObserveCompilationStarted();
                throw new IOException("injected request failure after compilation started");
            };
        }
        else
        {
            UnityEditor.Compilation.CompilationPipeline.RequestScriptCompilationAction = () =>
            {
                CoverageLifecycleManager.ObserveCompilationStarted();
                CoverageLifecycleManager.ObserveCompilationFinished();
            };
            UnityEngine.TestTools.Coverage.SetEnabledAction = enabled =>
            {
                if (enabled) throw new IOException("injected instrumentation enable failure");
            };
        }

        try
        {
            using var response = new MemoryStream();
            using var writer = new StreamWriter(response) { AutoFlush = true };
            new RunTestsHandler().Handle(runId + " {\"mode\":\"editmode\",\"coverage\":true}", writer);
            string acknowledgement = System.Text.Encoding.UTF8.GetString(response.ToArray()).Trim();
            Assert.Equal(failurePoint == "enable-setting" ? "RUNNING" : "FAILURE Failed to initialize code coverage: injected " +
                (failurePoint == "begin-refresh" ? "baseline refresh failure" :
                    failurePoint == "begin-request-started" ? "request failure after compilation started" : "baseline compilation request failure"), acknowledgement);
            Assert.Empty(SessionState.GetString(CoverageLifecycleManager.CapturedCoverageKey, "")!);

            if (failurePoint == "enable-setting")
            {
                for (int i = 0; i < 8 && !UnityCommandGate.HasPendingResult(runId); i++) EditorApplication.Tick();
            }

            Assert.Equal(0, testsExecuted);
            Assert.True(UnityCommandGate.HasPendingResult(runId));
            Assert.True(UnityCommandGate.IsOwnedBy(runId, OperationKinds.Test));
            Assert.False(File.Exists(responsePath));

            if (failurePoint == "begin-request-started")
                CoverageLifecycleManager.ObserveCompilationFinished();
            UnityEngine.TestTools.Coverage.SetEnabledAction = null;
            UnityEditor.AssetDatabase.RefreshFunc = null;
            UnityEditor.Compilation.CompilationPipeline.RequestScriptCompilationAction = null;
            for (int i = 0; i < 8 && !File.Exists(responsePath); i++) EditorApplication.Tick();

            Assert.True(File.Exists(responsePath));
            Assert.False(UnityCommandGate.IsOwnedBy(runId, OperationKinds.Test));
            var result = UnityEngine.JsonUtility.FromJson<UnityLeanMcp.UnityTestRunResult>(File.ReadAllText(responsePath));
            Assert.NotNull(result);
            Assert.False(result!.success);
            Assert.Equal(OperationStatus.Interrupted, result.resultState);
            Assert.Equal("unavailable", result.coverageStatus);
            Assert.Empty(SessionState.GetString(CoverageLifecycleManager.CapturedCoverageKey, "")!);
        }
        finally
        {
            UnityEditor.TestTools.TestRunner.Api.TestRunnerApi.OnExecute = null;
            UnityEngine.TestTools.Coverage.SetEnabledAction = null;
            UnityEditor.AssetDatabase.RefreshFunc = null;
            UnityEditor.Compilation.CompilationPipeline.RequestScriptCompilationAction = null;
        }
    }

    private sealed class ThrowingWriter(Stream stream, Exception exception) : StreamWriter(stream)
    {
        public override void WriteLine(string? value) => throw exception;
    }

    [Fact]
    public void RunTestsHandler_InvalidRegexFilterWithControlChars_WritesSingleEscapedErrorLine()
    {
        UnityLeanMcpCompilationTracker.IsCompiling = false;
        UnityLeanMcpCompilationTracker.RefreshPending = false;
        UnityLeanMcpCompilationTracker.RefreshRequired = false;
        UnityLeanMcpCompilationTracker.ScriptCompilationFailed = false;

        string pattern = "bad(\r\nline2\t\\end";
        string argsJson = UnityEngine.JsonUtility.ToJson(new UnityLeanMcp.RunTestsArgs
        {
            mode = "editmode",
            groupNames = new[] { pattern }
        });

        using var response = new MemoryStream();
        using var writer = new StreamWriter(response, new System.Text.UTF8Encoding(false)) { AutoFlush = true };
        new RunTestsHandler().Handle("regex-escape " + ProtocolCodec.EscapeLine(argsJson), writer);

        string raw = System.Text.Encoding.UTF8.GetString(response.ToArray()).TrimEnd('\r', '\n');
        Assert.DoesNotContain("\r", raw);
        Assert.DoesNotContain("\n", raw);
        Assert.StartsWith("ERROR: ", raw);

        string decoded = ProtocolCodec.UnescapeLine(ProtocolCodec.StripStatusPrefix(raw));
        Assert.Contains("Invalid test filter 'groupNames[0]': invalid .NET regular expression:", decoded);
        Assert.Contains(pattern, decoded);
    }

    [Fact]
    public void RunTestsHandler_CoverageInitFailureWithMultilineMessage_EscapesResponseAndPersistsFailure()
    {
        string runId = "coverage-init-escape";
        string responsePath = UnityLeanMcpPaths.GetTestResultsFile(runId);
        string injectedMessage = "line1\r\nline2\tpath\\file";
        UnityEngine.TestTools.Coverage.enabled = false;
        TestRunnerApi.ActiveStateKnown = true;
        TestRunnerApi.Active = false;
        UnityLeanMcpCompilationTracker.IsCompiling = false;
        UnityLeanMcpCompilationTracker.IsUpdating = false;
        UnityLeanMcpCompilationTracker.RefreshRequired = false;
        UnityLeanMcpCompilationTracker.RefreshPending = false;
        UnityLeanMcpCompilationTracker.AwaitingCompilationStart = false;
        UnityLeanMcpCompilationTracker.CompilationInProgress = false;
        UnityLeanMcpCompilationTracker.ScriptCompilationFailed = false;
        UnityEditor.EditorApplication.isCompiling = false;
        UnityEditor.EditorApplication.isUpdating = false;
        UnityEditor.AssetDatabase.RefreshFunc = _ => throw new IOException(injectedMessage);

        try
        {
            using var response = new MemoryStream();
            using var writer = new StreamWriter(response, new System.Text.UTF8Encoding(false)) { AutoFlush = true };
            new RunTestsHandler().Handle(runId + " {\"mode\":\"editmode\",\"coverage\":true}", writer);

            string raw = System.Text.Encoding.UTF8.GetString(response.ToArray()).TrimEnd('\r', '\n');
            Assert.DoesNotContain("\r", raw);
            Assert.DoesNotContain("\n", raw);
            Assert.Equal("FAILURE Failed to initialize code coverage: line1\\r\\nline2\\tpath\\\\file", raw);
            Assert.Equal(
                "Failed to initialize code coverage: " + injectedMessage,
                ProtocolCodec.UnescapeLine(ProtocolCodec.StripStatusPrefix(raw)));

            UnityEditor.AssetDatabase.RefreshFunc = null;
            for (int i = 0; i < 8 && !File.Exists(responsePath); i++) EditorApplication.Tick();

            Assert.True(File.Exists(responsePath));
            var result = UnityEngine.JsonUtility.FromJson<UnityLeanMcp.UnityTestRunResult>(File.ReadAllText(responsePath));
            Assert.NotNull(result);
            Assert.Equal(OperationStatus.Interrupted, result!.resultState);
            Assert.Equal("Failed to initialize code coverage: " + injectedMessage, result.message);
        }
        finally
        {
            UnityEditor.AssetDatabase.RefreshFunc = null;
        }
    }

    [Theory]
    [InlineData("io")]
    [InlineData("socket")]
    public void RunTestsHandler_CoverageInitFailureWithBrokenWriter_PersistsCoverageFailureInsteadOfSocketError(string errorKind)
    {
        string runId = "coverage-init-broken-" + errorKind;
        string responsePath = UnityLeanMcpPaths.GetTestResultsFile(runId);
        UnityEngine.TestTools.Coverage.enabled = false;
        TestRunnerApi.ActiveStateKnown = true;
        TestRunnerApi.Active = false;
        UnityLeanMcpCompilationTracker.IsCompiling = false;
        UnityLeanMcpCompilationTracker.IsUpdating = false;
        UnityLeanMcpCompilationTracker.RefreshRequired = false;
        UnityLeanMcpCompilationTracker.RefreshPending = false;
        UnityLeanMcpCompilationTracker.AwaitingCompilationStart = false;
        UnityLeanMcpCompilationTracker.CompilationInProgress = false;
        UnityLeanMcpCompilationTracker.ScriptCompilationFailed = false;
        UnityEditor.EditorApplication.isCompiling = false;
        UnityEditor.EditorApplication.isUpdating = false;
        UnityEditor.AssetDatabase.RefreshFunc = _ => throw new IOException("injected baseline refresh failure");

        Exception writeException = errorKind == "socket"
            ? new System.Net.Sockets.SocketException(10054)
            : new IOException("socket closed");

        try
        {
            using var response = new MemoryStream();
            using var writer = new ThrowingWriter(response, writeException);
            new RunTestsHandler().Handle(runId + " {\"mode\":\"editmode\",\"coverage\":true}", writer);

            UnityEditor.AssetDatabase.RefreshFunc = null;
            for (int i = 0; i < 8 && !File.Exists(responsePath); i++) EditorApplication.Tick();

            Assert.True(File.Exists(responsePath));
            var result = UnityEngine.JsonUtility.FromJson<UnityLeanMcp.UnityTestRunResult>(File.ReadAllText(responsePath));
            Assert.NotNull(result);
            Assert.Equal(OperationStatus.Interrupted, result!.resultState);
            Assert.Equal("Failed to initialize code coverage: injected baseline refresh failure", result.message);
        }
        finally
        {
            UnityEditor.AssetDatabase.RefreshFunc = null;
        }
    }

    [Fact]
    public void GetCoverageHandler_InvalidJsonAndInputIdentityFailure_EscapeExceptionMessages()
    {
        using var invalidJsonStream = new MemoryStream();
        using var invalidJsonWriter = new StreamWriter(invalidJsonStream, new System.Text.UTF8Encoding(false)) { AutoFlush = true };
        new GetCoverageHandler().Handle(ProtocolCodec.EscapeLine("{\\bad}"), invalidJsonWriter);

        string invalidJsonRaw = System.Text.Encoding.UTF8.GetString(invalidJsonStream.ToArray()).TrimEnd('\r', '\n');
        Assert.DoesNotContain("\r", invalidJsonRaw);
        Assert.DoesNotContain("\n", invalidJsonRaw);
        Assert.StartsWith("ERROR: Invalid JSON for GetCoverageArgs: ", invalidJsonRaw);
        Assert.Contains(@"\\", invalidJsonRaw);

        string injectedMessage = "line1\r\nline2\tpath\\file";
        SessionState.SetString(
            CoverageLifecycleManager.CapturedCoverageKey,
            "{\"runId\":\"prior\",\"inputIdentity\":\"abc\",\"files\":[]}");
        UnityEditor.Compilation.CompilationPipeline.GetAssembliesFunc = () =>
            throw new InvalidOperationException(injectedMessage);

        try
        {
            using var identityStream = new MemoryStream();
            using var identityWriter = new StreamWriter(identityStream, new System.Text.UTF8Encoding(false)) { AutoFlush = true };
            GetCoverageHandler.WriteCoverage(new List<string> { "Assets/Foo.cs" }, _root, identityWriter);

            string identityRaw = System.Text.Encoding.UTF8.GetString(identityStream.ToArray()).TrimEnd('\r', '\n');
            Assert.DoesNotContain("\r", identityRaw);
            Assert.DoesNotContain("\n", identityRaw);
            Assert.Equal(
                "FAILURE Could not verify whether coverage matches current compilation inputs: line1\\r\\nline2\\tpath\\\\file Run 'unity_test' with coverage: true to measure the current code.",
                identityRaw);
            Assert.Equal(
                "Could not verify whether coverage matches current compilation inputs: " + injectedMessage + " Run 'unity_test' with coverage: true to measure the current code.",
                ProtocolCodec.UnescapeLine(ProtocolCodec.StripStatusPrefix(identityRaw)));
        }
        finally
        {
            UnityEditor.Compilation.CompilationPipeline.GetAssembliesFunc = null;
        }
    }

    [Fact]
    public void CoverageCaptureAndQueryPreserveCaseDistinctSourcePathsOnUnix()
    {
        var method = typeof(CommandGatePublicationTests).GetMethod(nameof(CoverageCaptureAndQueryPreserveCaseDistinctSourcePathsOnUnix))!;
        UnityEditor.Compilation.CompilationPipeline.GetAssembliesFunc = () => new[]
        {
            new UnityEditor.Compilation.Assembly
            {
                name = typeof(CommandGatePublicationTests).Assembly.GetName().Name!,
                sourceFiles = new[] { "Assets/Foo.cs", "Assets/foo.cs", "Assets/Empty.cs", "Assets/empty.cs" }
            }
        };
        UnityEngine.TestTools.Coverage.enabled = true;
        UnityEngine.TestTools.Coverage.GetSequencePointsForFunc = m => m == method ? new[]
        {
            new UnityEngine.TestTools.CoveredSequencePoint { filename = "Assets/Foo.cs", line = 1, hitCount = 1 },
            new UnityEngine.TestTools.CoveredSequencePoint { filename = "Assets/foo.cs", line = 2, hitCount = 0 }
        } : Array.Empty<UnityEngine.TestTools.CoveredSequencePoint>();
        CoverageLifecycleManager.ClearCapturedCoverage();
        CoverageLifecycleManager.BeginCoverageAttempt("case-distinct");
        PrepareCoverageForRun("case-distinct");
        RunTestsHandler.MarkCoverageRunStarted("case-distinct");
        RunTestsHandler.MarkCoverageRunCompleted("case-distinct", complete: true);
        Assert.True(CoverageLifecycleManager.CaptureCoverage("case-distinct"));
        using var document = System.Text.Json.JsonDocument.Parse(SessionState.GetString(CoverageLifecycleManager.CapturedCoverageKey, "")!);
        var reports = document.RootElement.GetProperty("files").EnumerateArray().ToArray();
        bool windows = OperatingSystem.IsWindows();
        Assert.Equal(windows ? 2 : 4, reports.Length);
        if (!windows)
        {
            Assert.Equal(1, reports.Single(r => r.GetProperty("path").GetString() == "Assets/Foo.cs").GetProperty("coveredPoints").GetInt32());
            Assert.Equal(0, reports.Single(r => r.GetProperty("path").GetString() == "Assets/foo.cs").GetProperty("coveredPoints").GetInt32());
        }
        Assert.Equal(windows, RealPathResolver.MatchesAnyFilter("Assets/foo.cs", new List<string> { "Assets/Foo.cs" }));
        Assert.Equal(windows, RealPathResolver.MatchesAnyFilter("Assets/child/Foo.cs", new List<string> { "Assets/Child/" }));
        using var stream = new MemoryStream();
        using var writer = new StreamWriter(stream) { AutoFlush = true };
        GetCoverageHandler.WriteCoverage(new List<string> { "Assets/Foo.cs" }, _root, writer);
        string response = System.Text.Encoding.UTF8.GetString(stream.ToArray()).TrimStart('\uFEFF').TrimEnd();
        using var query = System.Text.Json.JsonDocument.Parse(ProtocolCodec.UnescapeLine(response.Substring("SUCCESS ".Length)));
        Assert.Single(query.RootElement.GetProperty("files").EnumerateArray());

        string snapshot = SessionState.GetString(CoverageLifecycleManager.CapturedCoverageKey, "")!;
        for (int i = 0; i < 2; i++)
        {
            using var repeatedStream = new MemoryStream();
            using var repeatedWriter = new StreamWriter(repeatedStream) { AutoFlush = true };
            GetCoverageHandler.WriteCoverage(new List<string> { "Assets/Foo.cs" }, _root, repeatedWriter);
            Assert.StartsWith("SUCCESS ", System.Text.Encoding.UTF8.GetString(repeatedStream.ToArray()).TrimStart('\uFEFF'));
        }

        using var invalidStream = new MemoryStream();
        using var invalidWriter = new StreamWriter(invalidStream) { AutoFlush = true };
        new GetCoverageHandler().Handle("{\"paths\":[\"Assets/Missing.cs\"]}", invalidWriter);
        Assert.StartsWith("FAILURE Path does not exist", System.Text.Encoding.UTF8.GetString(invalidStream.ToArray()).TrimStart('\uFEFF'));
        Assert.Equal(snapshot, SessionState.GetString(CoverageLifecycleManager.CapturedCoverageKey, ""));

        using var failingStream = new MemoryStream();
        using var failingWriter = new ThrowingCoverageWriter(failingStream);
        Assert.Throws<IOException>(() => GetCoverageHandler.WriteCoverage(new List<string> { "Assets/Foo.cs" }, _root, failingWriter));
        Assert.Equal(snapshot, SessionState.GetString(CoverageLifecycleManager.CapturedCoverageKey, ""));
        Assert.Contains("SUCCESS", ReadCoverageAgain());

        string ReadCoverageAgain()
        {
            using var finalStream = new MemoryStream();
            using var finalWriter = new StreamWriter(finalStream) { AutoFlush = true };
            GetCoverageHandler.WriteCoverage(new List<string> { "Assets/Foo.cs" }, _root, finalWriter);
            return System.Text.Encoding.UTF8.GetString(finalStream.ToArray());
        }
    }

    [Fact]
    public void FailedPublicationWritesWarningToProjectDiagnosticsLog()
    {
        string operationId = Guid.NewGuid().ToString("N");
        UnityCommandGate.WriteAtomicHook = (_, _, _) => throw new IOException("locked result");
        Assert.Equal(BeginGateResult.Started, UnityCommandGate.TryBegin("eval", operationId, "running", out _));

        UnityCommandGate.PublishResult("eval", operationId, Path.Combine(_root, "result.json"), "completed payload");

        string diagnostics = File.ReadAllText(UnityLeanMcpPaths.LogFile);
        Assert.Contains("[WARNING]", diagnostics);
        Assert.Contains("Terminal result publication will retry for eval " + operationId, diagnostics);
        Assert.Contains("locked result", diagnostics);
        Assert.True(UnityCommandGate.HasPendingResult(operationId));
        Assert.True(UnityCommandGate.IsOwnedBy(operationId, "eval"));
    }

    [Fact]
    public void FailedPublicationHoldsOwnershipAndRetriesExactResultAfterReload()
    {
        string path = Path.Combine(_root, "result.json");
        int attempts = 0;
        UnityCommandGate.WriteAtomicHook = (_, _, _) => { attempts++; throw new IOException("locked"); };
        Assert.Equal(BeginGateResult.Started, UnityCommandGate.TryBegin("eval", "owner", "running", out _));
        UnityCommandGate.PublishResult("eval", "owner", path, "completed payload");
        Assert.Equal(BeginGateResult.Busy, UnityCommandGate.TryBegin("eval", "next", "running", out _));
        EditorApplication.Tick();
        Assert.Equal(2, attempts);

        // Simulate lost managed state while native SessionState survives.
        typeof(PendingResultPublisher).GetField("s_PendingResult", BindingFlags.NonPublic | BindingFlags.Static)!.SetValue(null, null);
        typeof(UnityCommandGate).GetField("s_Snapshot", BindingFlags.NonPublic | BindingFlags.Static)!.SetValue(null, null);
        UnityCommandGate.InitializeMainThread();
        Assert.True(UnityCommandGate.IsOwnedBy("owner", "eval"));
        UnityCommandGate.WriteAtomicHook = (p, json, _) => File.WriteAllText(p, json);
        EditorApplication.Tick();
        Assert.Equal("completed payload", File.ReadAllText(path));
        Assert.Null(UnityCommandGate.ReadSnapshot());
        Assert.Equal(BeginGateResult.Started, UnityCommandGate.TryBegin("eval", "next", "running", out _));
    }

    [Fact]
    public void ReloadWaitsForTestFrameworkInitializerToRestoreRunningJobs()
    {
        string? published = null;
        UnityCommandGate.WriteAtomicHook = (_, json, _) => published = json;
        UnityCommandGate.TryBegin("test", "resuming-run", "running", out _);

        // IsRunActive reports false until the framework's load initializer
        // rebuilds its nonserialized runner registry from its persisted jobs.
        TestRunnerApi.Active = false;
        UnityCommandGate.InitializeMainThread();
        Assert.Null(published);
        Assert.True(UnityCommandGate.IsOwnedBy("resuming-run", "test"));

        TestRunnerApi.Active = true;
        EditorApplication.Tick();
        Assert.Null(published);
        Assert.True(UnityCommandGate.IsOwnedBy("resuming-run", "test"));
    }

    [Fact]
    public void ReloadPublishesInterruptionWhenFrameworkHasNoSurvivingRun()
    {
        string? published = null;
        UnityCommandGate.WriteAtomicHook = (_, json, _) => published = json;
        UnityCommandGate.TryBegin("test", "lost-run", "running", out _);
        UnityCommandGate.InitializeMainThread();
        Assert.Null(published);

        EditorApplication.Tick();
        Assert.Contains("Interrupted", published);
        Assert.Null(UnityCommandGate.ReadSnapshot());
    }

    [Fact]
    public void ReloadDoesNotDeclareUnknownTestRunnerStateInterrupted()
    {
        UnityCommandGate.WriteAtomicHook = (_, _, _) => throw new InvalidOperationException("Must not publish");
        UnityCommandGate.TryBegin("test", "run", "running", out _);
        TestRunnerApi.ActiveStateKnown = false;
        UnityCommandGate.InitializeMainThread();
        Assert.True(UnityCommandGate.IsOwnedBy("run", "test"));
        string? published = null;
        UnityCommandGate.WriteAtomicHook = (_, json, _) => published = json;
        TestRunnerApi.ActiveStateKnown = true;
        EditorApplication.Tick();
        Assert.Contains("Interrupted", published);
        Assert.Null(UnityCommandGate.ReadSnapshot());
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public void ExternalOrUnknownTestRunBlocksAdmission(bool known, bool active)
    {
        TestRunnerApi.ActiveStateKnown = known;
        TestRunnerApi.Active = active;
        Assert.Equal(BeginGateResult.Busy, UnityCommandGate.TryBegin("eval", "next", "running", out var reason));
        Assert.Equal("test", reason);
        TestRunnerApi.ActiveStateKnown = true;
        TestRunnerApi.Active = false;
        Assert.Equal(BeginGateResult.Started, UnityCommandGate.TryBegin("eval", "next", "running", out _));
    }

    [Fact]
    public void RetryPendingResultPacesRetriesWhenThrottled()
    {
        string path = Path.Combine(_root, "result_paced.json");
        int attempts = 0;
        UnityCommandGate.WriteAtomicHook = (_, _, _) => { attempts++; throw new IOException("locked"); };
        UnityCommandGate.RetryThrottleMs = 5000;

        Assert.Equal(BeginGateResult.Started, UnityCommandGate.TryBegin("eval", "paced_owner", "running", out _));
        UnityCommandGate.PublishResult("eval", "paced_owner", path, "payload");
        // First attempt ran immediately during PublishResult
        Assert.Equal(1, attempts);

        // Immediate tick should be throttled because 5000ms has not elapsed
        EditorApplication.Tick();
        Assert.Equal(1, attempts);

        // With RetryThrottleMs = 0, next tick executes immediately
        UnityCommandGate.RetryThrottleMs = 0;
        EditorApplication.Tick();
        Assert.Equal(2, attempts);
    }

    [Fact]
    public void InitializeMainThreadErasesPendingResultOnNullOrInvalidSession()
    {
        // Case A: No active session in SessionState, but stale pending result exists
        SessionState.EraseString("UnityLeanMcp_ActiveOp");
        SessionState.SetString("UnityLeanMcp_PendingResult", "{\"Kind\":\"eval\",\"OperationId\":\"stale\",\"Path\":\"dummy\",\"Json\":\"{}\"}");
        UnityCommandGate.InitializeMainThread();
        Assert.Null(SessionState.GetString("UnityLeanMcp_PendingResult", null));

        // Case B: Invalid/empty session in SessionState, but stale pending result exists
        SessionState.SetString("UnityLeanMcp_ActiveOp", "{\"Kind\":\"\",\"OperationId\":\"\"}");
        SessionState.SetString("UnityLeanMcp_PendingResult", "{\"Kind\":\"eval\",\"OperationId\":\"stale2\",\"Path\":\"dummy\",\"Json\":\"{}\"}");
        UnityCommandGate.InitializeMainThread();
        Assert.Null(SessionState.GetString("UnityLeanMcp_ActiveOp", null));
        Assert.Null(SessionState.GetString("UnityLeanMcp_PendingResult", null));
    }

    [Fact]
    public void UnityCommandGate_DoesNotCarryInitializeOnLoadAttributes()
    {
        Assert.Null(typeof(UnityCommandGate).GetCustomAttribute<InitializeOnLoadAttribute>());
        foreach (var method in typeof(UnityCommandGate).GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static))
        {
            Assert.Null(method.GetCustomAttribute<InitializeOnLoadMethodAttribute>());
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ReloadPublishesCancelledWhenTestRunWasCancelledBeforeReload(bool viaCancellingStatus)
    {
        string? published = null;
        UnityCommandGate.WriteAtomicHook = (_, json, _) => published = json;
        string initialStatus = viaCancellingStatus ? OperationStatus.Cancelling : OperationStatus.Running;

        Assert.Equal(BeginGateResult.Started, UnityCommandGate.TryBegin("test", "cancelled-run", initialStatus, out _));
        if (!viaCancellingStatus)
        {
            Assert.True(UnityCommandGate.TryRequestCancellation("cancelled-run", out _));
        }
        UnityCommandGate.InitializeMainThread();
        Assert.Null(published);

        EditorApplication.Tick();
        Assert.NotNull(published);
        using var document = System.Text.Json.JsonDocument.Parse(published);
        Assert.Equal("cancelled-run", document.RootElement.GetProperty("runId").GetString());
        Assert.Equal(OperationStatus.Cancelled, document.RootElement.GetProperty("resultState").GetString());
        Assert.False(document.RootElement.GetProperty("success").GetBoolean());
        var parsed = UnityEngine.JsonUtility.FromJson<UnityLeanMcp.UnityTestRunResult>(published)!;
        Assert.Equal("cancelled-run", parsed.runId);
        Assert.Equal(OperationStatus.Cancelled, parsed.resultState);
        Assert.Null(UnityCommandGate.ReadSnapshot());
    }

    [Fact]
    public void WriteInterruptedResultEscapesSpecialCharactersAndSetsInterruptedStatus()
    {
        string? published = null;
        string? observedStatusDuringWrite = null;
        UnityCommandGate.WriteAtomicHook = (_, json, _) =>
        {
            observedStatusDuringWrite = UnityCommandGate.ReadSnapshot()?.Status;
            published = json;
        };

        Assert.Equal(BeginGateResult.Started, UnityCommandGate.TryBegin("eval", "op-escape", OperationStatus.Running, out _));
        var writeInterrupted = typeof(UnityCommandGate).GetMethod("WriteInterruptedResult", BindingFlags.NonPublic | BindingFlags.Static)!;
        string specialMessage = "Line 1 \"quoted\"\nLine 2 \\backslash\tTab";
        writeInterrupted.Invoke(null, new object[] { "eval", "op-escape", specialMessage });

        Assert.Equal(OperationStatus.Interrupted, observedStatusDuringWrite);
        Assert.NotNull(published);
        using var document = System.Text.Json.JsonDocument.Parse(published);
        Assert.Equal("op-escape", document.RootElement.GetProperty("operationId").GetString());
        Assert.Equal(specialMessage, document.RootElement.GetProperty("message").GetString());
        Assert.True(document.RootElement.GetProperty("interrupted").GetBoolean());
        Assert.False(document.RootElement.GetProperty("success").GetBoolean());
    }

    [Theory]
    [InlineData("{malformed json")]
    [InlineData("{\"Kind\":\"refresh\",\"OperationId\":\"active-op\",\"Path\":\"\",\"Json\":\"{}\"}")]
    [InlineData("{\"Kind\":\"\",\"OperationId\":\"active-op\",\"Path\":\"dummy.json\",\"Json\":\"{}\"}")]
    public void InitializeMainThreadIgnoresAndErasesMalformedOrIncompletePendingResult(string invalidPendingJson)
    {
        Assert.Equal(BeginGateResult.Started, UnityCommandGate.TryBegin("refresh", "active-op", OperationStatus.Refreshing, out _));
        SessionState.SetString("UnityLeanMcp_PendingResult", invalidPendingJson);

        UnityCommandGate.InitializeMainThread();

        Assert.False(UnityCommandGate.HasPendingResult("active-op"));
        Assert.Null(SessionState.GetString("UnityLeanMcp_PendingResult", null));
        Assert.True(UnityCommandGate.IsOwnedBy("active-op", "refresh"));
    }

    [Fact]
    public void CompleteClearsPendingResultUnderLockBeforeReleasingOwnership()
    {
        string path = Path.Combine(_root, "result_complete.json");
        UnityCommandGate.WriteAtomicHook = (_, _, _) => throw new IOException("locked");
        Assert.Equal(BeginGateResult.Started, UnityCommandGate.TryBegin("eval", "owner-complete", OperationStatus.Running, out _));
        UnityCommandGate.PublishResult("eval", "owner-complete", path, "{}");
        Assert.True(UnityCommandGate.HasPendingResult("owner-complete"));

        UnityCommandGate.Complete("owner-complete");

        Assert.False(UnityCommandGate.HasPendingResult("owner-complete"));
        Assert.Null(SessionState.GetString("UnityLeanMcp_PendingResult", null));
        Assert.Null(UnityCommandGate.ReadSnapshot());
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void CancelOperationHandler_EmptyOrWhitespacePayload_ReturnsNoOperationEvenWhenForeignOperationActive(string payload)
    {
        Assert.Equal(BeginGateResult.Started, UnityCommandGate.TryBegin("eval", "foreign-active-op", OperationStatus.Running, out _));
        using var stream = new MemoryStream();
        using var writer = new StreamWriter(stream);
        var handler = new CancelOperationHandler();

        handler.Handle(payload, writer);

        string response = System.Text.Encoding.UTF8.GetString(stream.ToArray()).Trim();
        Assert.Equal("NO_OPERATION", response);
        Assert.True(UnityCommandGate.IsOwnedBy("foreign-active-op", "eval"));
    }

    [Fact]
    public void UnityLeanMcpDispatcher_Clear_DrainsQueuedCallbacksBeforeUpdate()
    {
        int executed = 0;
        UnityLeanMcpDispatcher.Enqueue(() => executed++);
        UnityLeanMcpDispatcher.Enqueue(() => executed++);

        UnityLeanMcpDispatcher.Clear();
        UnityLeanMcpDispatcher.Update();

        Assert.Equal(0, executed);
    }

    [Fact]
    public void UnityLeanMcpDispatcher_EnsureInitialized_RetriesAfterInitializationFailure()
    {
        FieldInfo initializedField = typeof(UnityLeanMcpDispatcher).GetField("s_Initialized", BindingFlags.NonPublic | BindingFlags.Static)!;
        bool originalInitialized = (bool)initializedField.GetValue(null)!;
        initializedField.SetValue(null, false);
        try
        {
            EditorApplication.UpdateSubscribeAction = () => throw new InvalidOperationException("Simulated subscribe failure");
            Assert.Throws<InvalidOperationException>(() => UnityLeanMcpDispatcher.EnsureInitialized());
            Assert.False((bool)initializedField.GetValue(null)!);

            EditorApplication.UpdateSubscribeAction = null;
            UnityLeanMcpDispatcher.EnsureInitialized();
            Assert.True((bool)initializedField.GetValue(null)!);

            int executed = 0;
            UnityLeanMcpDispatcher.Enqueue(() => executed++);
            EditorApplication.Tick();
            Assert.Equal(1, executed);
        }
        finally
        {
            EditorApplication.UpdateSubscribeAction = null;
            EditorApplication.update -= UnityLeanMcpDispatcher.Update;
            UnityLeanMcpDispatcher.Clear();
            initializedField.SetValue(null, originalInitialized);
        }
    }

    [Fact]
    public void UnityLeanMcpCompilationTracker_EnsureInitialized_RetriesAfterInitializationFailure()
    {
        FieldInfo initializedField = typeof(UnityLeanMcpCompilationTracker).GetField("s_Initialized", BindingFlags.NonPublic | BindingFlags.Static)!;
        bool originalInitialized = (bool)initializedField.GetValue(null)!;
        initializedField.SetValue(null, false);
        try
        {
            EditorApplication.UpdateSubscribeAction = () => throw new InvalidOperationException("Simulated subscribe failure");
            Assert.Throws<InvalidOperationException>(() => UnityLeanMcpCompilationTracker.EnsureInitialized());
            Assert.False((bool)initializedField.GetValue(null)!);

            EditorApplication.UpdateSubscribeAction = null;
            UnityLeanMcpCompilationTracker.EnsureInitialized();
            Assert.True((bool)initializedField.GetValue(null)!);
        }
        finally
        {
            EditorApplication.UpdateSubscribeAction = null;
            initializedField.SetValue(null, originalInitialized);
        }
    }

    [Fact]
    public void EvalHandler_WhenRefreshRequiredIsTrue_RejectsInEditModeAndBypassesInPlayMode()
    {
        UnityLeanMcpCompilationTracker.IsCompiling = false;
        UnityLeanMcpCompilationTracker.RefreshPending = false;
        UnityLeanMcpCompilationTracker.ScriptCompilationFailed = false;
        UnityLeanMcpCompilationTracker.RefreshRequired = true;

        var handler = new EvalHandler();

        // In EditMode, RefreshRequired must reject with BUSY compile
        UnityLeanMcpServer.IsPlayModeActive = false;
        using (var editStream = new MemoryStream())
        using (var editWriter = new StreamWriter(editStream) { AutoFlush = true })
        {
            handler.Handle("eval-edit return 1;", editWriter);
            string editResponse = System.Text.Encoding.UTF8.GetString(editStream.ToArray()).Trim();
            Assert.Equal("BUSY compile", editResponse);
            Assert.Null(UnityCommandGate.ReadSnapshot());
        }

        // In PlayMode, RefreshRequired is bypassed so PlayMode state is not interrupted
        UnityLeanMcpServer.IsPlayModeActive = true;
        using (var playStream = new MemoryStream())
        using (var playWriter = new StreamWriter(playStream) { AutoFlush = true })
        {
            handler.Handle("eval-play return 1;", playWriter);
            string playResponse = System.Text.Encoding.UTF8.GetString(playStream.ToArray()).Trim();
            Assert.NotEqual("BUSY compile", playResponse);
        }

        UnityCommandGate.ForceReset();

        // Even in PlayMode, active compilation or pending refresh must still reject with BUSY compile
        UnityLeanMcpCompilationTracker.IsCompiling = true;
        using (var compilingStream = new MemoryStream())
        using (var compilingWriter = new StreamWriter(compilingStream) { AutoFlush = true })
        {
            handler.Handle("eval-play-compiling return 1;", compilingWriter);
            string compilingResponse = System.Text.Encoding.UTF8.GetString(compilingStream.ToArray()).Trim();
            Assert.Equal("BUSY compile", compilingResponse);
        }
    }

    [Fact]
    public void ObserveOperationUntilSettled_DoesNotRewriteSessionStateWhenAlreadyWaitingForUnity()
    {
        Assert.Equal(BeginGateResult.Started, UnityCommandGate.TryBegin(OperationKinds.Refresh, "refresh-op-1", OperationStatus.Refreshing, out _));
        UnityLeanMcpCompilationTracker.RefreshPending = true;

        int countBeforeFirstTick = SessionState.SetStringCount;
        UnityLeanMcpCompilationTracker.ObserveOperationUntilSettled();

        var firstSnapshot = UnityCommandGate.ReadSnapshot();
        Assert.NotNull(firstSnapshot);
        Assert.Equal(OperationStatus.WaitingForUnity, firstSnapshot.Status);
        Assert.Equal(countBeforeFirstTick + 1, SessionState.SetStringCount);

        // Subsequent busy ticks must not rewrite SessionState or allocate a new snapshot
        UnityLeanMcpCompilationTracker.ObserveOperationUntilSettled();
        UnityLeanMcpCompilationTracker.ObserveOperationUntilSettled();
        UnityLeanMcpCompilationTracker.ObserveOperationUntilSettled();

        Assert.Equal(countBeforeFirstTick + 1, SessionState.SetStringCount);
        Assert.Same(firstSnapshot, UnityCommandGate.ReadSnapshot());
    }

    [Fact]
    public void HappyPathEvalPublish_SkipsPendingResultSessionStateAndUpdateSubscription()
    {
        string path = Path.Combine(_root, "eval_fast_path.json");
        int updateSubscribes = 0;
        EditorApplication.UpdateSubscribeAction = () => updateSubscribes++;
        try
        {
            Assert.Equal(BeginGateResult.Started, UnityCommandGate.TryBegin(OperationKinds.Eval, "fast-eval", OperationStatus.Executing, out _));
            int setCountAfterBegin = SessionState.SetStringCount;

            UnityCommandGate.PublishResult(OperationKinds.Eval, "fast-eval", path, "{\"operationId\":\"fast-eval\",\"success\":true}");

            Assert.Equal(setCountAfterBegin, SessionState.SetStringCount);
            Assert.Equal(0, updateSubscribes);
            Assert.Null(SessionState.GetString("UnityLeanMcp_PendingResult", null));
            Assert.Null(UnityCommandGate.ReadSnapshot());
            Assert.True(File.Exists(path));
        }
        finally
        {
            EditorApplication.UpdateSubscribeAction = null;
        }
    }

    [Fact]
    public void HappyPathRefreshPublish_WritesCorrelatedResultReleasesGateAndUpdatesStaticHistory()
    {
        string path = UnityLeanMcpPaths.GetRefreshResultFile("fast-refresh");
        const string payload = "{\"operationId\":\"fast-refresh\",\"success\":true,\"message\":\"\"}";
        Assert.Equal(BeginGateResult.Started, UnityCommandGate.TryBegin(OperationKinds.Refresh, "fast-refresh", OperationStatus.Refreshing, out _));

        UnityCommandGate.PublishResult(OperationKinds.Refresh, "fast-refresh", path, payload);

        Assert.Null(UnityCommandGate.ReadSnapshot());
        Assert.Equal(payload, File.ReadAllText(path));
        Assert.Equal(payload, File.ReadAllText(UnityLeanMcpPaths.RefreshResultFile));
    }

    [Fact]
    public void PollRefreshAndPollHelper_WhenGateOwnedWithInterruptedStatus_DoNotFabricateInterruptionBeforeResultFileExists()
    {
        string opId = "op-interrupted-pending";
        Assert.Equal(BeginGateResult.Started, UnityCommandGate.TryBegin(OperationKinds.Refresh, opId, OperationStatus.Interrupted, out _));

        var refreshPoll = new PollRefreshHandler();
        using (var s = new MemoryStream())
        using (var w = new StreamWriter(s) { AutoFlush = true })
        {
            refreshPoll.Handle(opId, w);
            Assert.Equal("COMPILING", System.Text.Encoding.UTF8.GetString(s.ToArray()).Trim());
        }

        // Write the correlated result file -> returns DONE immediately
        string refreshPath = UnityLeanMcpPaths.GetRefreshResultFile(opId);
        File.WriteAllText(refreshPath, "{\"operationId\":\"" + opId + "\",\"success\":false,\"interrupted\":true}");
        using (var s = new MemoryStream())
        using (var w = new StreamWriter(s) { AutoFlush = true })
        {
            refreshPoll.Handle(opId, w);
            Assert.Equal("DONE", System.Text.Encoding.UTF8.GetString(s.ToArray()).Trim());
        }

        UnityCommandGate.ForceReset();

        string evalOpId = "eval-interrupted-pending";
        Assert.Equal(BeginGateResult.Started, UnityCommandGate.TryBegin(OperationKinds.Eval, evalOpId, OperationStatus.Interrupted, out _));
        var evalPoll = new PollEvalHandler();
        using (var s = new MemoryStream())
        using (var w = new StreamWriter(s) { AutoFlush = true })
        {
            evalPoll.Handle(evalOpId, w);
            Assert.Equal("RUNNING", System.Text.Encoding.UTF8.GetString(s.ToArray()).Trim());
        }

        string evalPath = UnityLeanMcpPaths.GetEvalResultFile(evalOpId);
        File.WriteAllText(evalPath, "{\"operationId\":\"" + evalOpId + "\",\"success\":false,\"interrupted\":true}");
        using (var s = new MemoryStream())
        using (var w = new StreamWriter(s) { AutoFlush = true })
        {
            evalPoll.Handle(evalOpId, w);
            Assert.Equal("DONE", System.Text.Encoding.UTF8.GetString(s.ToArray()).Trim());
        }
    }

    [Fact]
    public void PollRefreshHandler_WhenScriptCompilationFailed_ReturnsCompilationErrorWithoutDiagnosticsFileStat()
    {
        UnityLeanMcpCompilationTracker.ScriptCompilationFailed = true;
        var handler = new PollRefreshHandler();
        using var stream = new MemoryStream();
        using var writer = new StreamWriter(stream) { AutoFlush = true };
        handler.Handle("", writer);
        Assert.Equal("COMPILATION_ERROR", System.Text.Encoding.UTF8.GetString(stream.ToArray()).Trim());
    }

    [Fact]
    public void ExecuteDispatchedCommand_RefreshWithSkipPlayMode_PreservesSteadyPlayModeAndReportsBusyWhileTransitioning()
    {
        var handler = new RefreshHandler();
        bool originalPlaying = EditorApplication.isPlaying;
        bool originalWillChange = EditorApplication.isPlayingOrWillChangePlaymode;

        try
        {
            // Steady-state PlayMode: returns PLAYMODE and leaves isPlaying == true
            EditorApplication.isPlaying = true;
            EditorApplication.isPlayingOrWillChangePlaymode = true;
            using (var s = new MemoryStream())
            using (var w = new StreamWriter(s) { AutoFlush = true })
            {
                UnityLeanMcpServer.ExecuteDispatchedCommand(handler, "eval-refresh-1 SKIP_PLAYMODE", w, shutdownRequested: false, isReloading: false);
                Assert.Equal("PLAYMODE", System.Text.Encoding.UTF8.GetString(s.ToArray()).Trim());
                Assert.True(EditorApplication.isPlaying);
            }

            // Transitioning into/out of PlayMode: returns BUSY playmode without touching isPlaying
            EditorApplication.isPlaying = false;
            EditorApplication.isPlayingOrWillChangePlaymode = true;
            using (var s = new MemoryStream())
            using (var w = new StreamWriter(s) { AutoFlush = true })
            {
                UnityLeanMcpServer.ExecuteDispatchedCommand(handler, "eval-refresh-2 SKIP_PLAYMODE", w, shutdownRequested: false, isReloading: false);
                Assert.Equal("BUSY playmode", System.Text.Encoding.UTF8.GetString(s.ToArray()).Trim());
                Assert.False(EditorApplication.isPlaying);
            }
        }
        finally
        {
            EditorApplication.isPlaying = originalPlaying;
            EditorApplication.isPlayingOrWillChangePlaymode = originalWillChange;
        }
    }

    [Fact]
    public void PollRefreshHandler_ForeignActiveOp_IncludesOperationId()
    {
        Assert.Equal(BeginGateResult.Started, UnityCommandGate.TryBegin(OperationKinds.Eval, "eval-owner-42", OperationStatus.Executing, out _));
        var handler = new PollRefreshHandler();

        using (var s = new MemoryStream())
        using (var w = new StreamWriter(s) { AutoFlush = true })
        {
            handler.Handle("", w);
            Assert.Equal("BUSY eval eval-owner-42", System.Text.Encoding.UTF8.GetString(s.ToArray()).Trim());
        }

        using (var s = new MemoryStream())
        using (var w = new StreamWriter(s) { AutoFlush = true })
        {
            handler.Handle("refresh-waiter", w);
            Assert.Equal("BUSY eval eval-owner-42", System.Text.Encoding.UTF8.GetString(s.ToArray()).Trim());
        }
    }

    [Fact]
    public void FormatDiagnostics_WhenLineOrColumnOverflowsInt32_FallsBackToZeroWithoutThrowing()
    {
        string overflowCompilerMsg = "Assets/Scripts/Test.cs(99999999999999999999,88888888888888888888): error CS1002: ; expected";
        string formattedCompiler = UnityLeanMcpCompilationTracker.FormatCompilerDiagnostic(overflowCompilerMsg, "", 0, 0, isError: true);
        Assert.Equal("Assets/Scripts/Test.cs: error CS1002: ; expected", formattedCompiler);

        string formattedLeadingOp = UnityLeanMcpCompilationTracker.FormatOperationDiagnostic(overflowCompilerMsg, "", isError: true);
        Assert.Equal("Assets/Scripts/Test.cs: error CS1002: ; expected", formattedLeadingOp);

        string overflowShaderMsg = "Shader error in 'Custom/Water': undeclared identifier 'foo' at Assets/Shaders/Water.shader(99999999999999999999,88888888888888888888)";
        string formattedShaderOp = UnityLeanMcpCompilationTracker.FormatOperationDiagnostic(overflowShaderMsg, "", isError: true);
        Assert.Equal("Assets/Shaders/Water.shader: error Shader error in 'Custom/Water': undeclared identifier 'foo' at Assets/Shaders/Water.shader(99999999999999999999,88888888888888888888)", formattedShaderOp);
    }

    [Fact]
    public void CaptureOperationError_BoundsScopedDiagnosticsAtMaxCount()
    {
        RefreshErrorLogCapture.InitializeMainThread();
        try
        {
            Assert.Equal(BeginGateResult.Started, UnityCommandGate.TryBegin(OperationKinds.Refresh, "op-flood", OperationStatus.Refreshing, out _));
            UnityLeanMcpCompilationTracker.ClearCapturedDiagnostics();

            int setStringsBefore = SessionState.SetStringCount;
            int totalToEmit = UnityLeanMcpCompilationTracker.MaxScopedDiagnosticsCount + 50;
            for (int i = 0; i < totalToEmit; i++)
            {
                UnityLeanMcpCompilationTracker.CaptureOperationError($"Unique postprocessor error {i}", "", UnityEngine.LogType.Error);
            }

            int setStringsAfter = SessionState.SetStringCount;
            Assert.Equal(UnityLeanMcpCompilationTracker.MaxScopedDiagnosticsCount, setStringsAfter - setStringsBefore);

            var readMethod = typeof(UnityLeanMcpCompilationTracker).GetMethod("GetCapturedDiagnosticsSnapshot", BindingFlags.NonPublic | BindingFlags.Static)!;
            var captured = (List<string>)readMethod.Invoke(null, null)!;
            Assert.Equal(UnityLeanMcpCompilationTracker.MaxScopedDiagnosticsCount, captured.Count);
        }
        finally
        {
            RefreshErrorLogCapture.ResetForTesting();
        }
    }

    [Fact]
    public void RunTestsHandler_CopyOnWriteStateUpdates_DoNotMutatePreviouslyReadSnapshots()
    {
        const string runId = "op-cow-state";
        Assert.Equal(BeginGateResult.Started, UnityCommandGate.TryBegin(OperationKinds.Test, runId, OperationStatus.Queued, out _));
        var initial = new UnityLeanMcp.UnityTestRunState
        {
            runId = runId,
            mode = "EditMode",
            testNames = new[] { "Suite.TestOne", "Suite.TestTwo" },
            status = OperationStatus.Queued,
            totalTests = 2,
            completedTests = 0,
            passCount = 0,
            failCount = 0,
            skipCount = 0,
            currentTestName = ""
        };
        Directory.CreateDirectory(Path.GetDirectoryName(UnityLeanMcpPaths.TestRunningFile)!);
        File.WriteAllText(UnityLeanMcpPaths.TestRunningFile, UnityEngine.JsonUtility.ToJson(initial));
        RunTestsHandler.ClearCachedRunState();

        var snapshot1 = RunTestsHandler.ReadRunningState();
        Assert.NotNull(snapshot1);
        Assert.Equal(OperationStatus.Queued, snapshot1!.status);
        Assert.Equal(0, snapshot1.completedTests);

        RunTestsHandler.UpdateTestRunProgress(runId, 2, 1, 1, 0, 0, "Suite.TestOne", OperationStatus.Running);
        var snapshot2 = RunTestsHandler.ReadRunningState();
        Assert.NotNull(snapshot2);
        Assert.False(ReferenceEquals(snapshot1, snapshot2));
        Assert.Equal(OperationStatus.Queued, snapshot1.status);
        Assert.Equal(0, snapshot1.completedTests);
        Assert.Equal(0, snapshot1.passCount);
        Assert.Equal("", snapshot1.currentTestName);
        Assert.Equal(OperationStatus.Running, snapshot2!.status);
        Assert.Equal(1, snapshot2.completedTests);
        Assert.Equal(1, snapshot2.passCount);
        Assert.Equal("Suite.TestOne", snapshot2.currentTestName);

        RunTestsHandler.UpdateTestRunStatus(runId, OperationStatus.Cancelling);
        var snapshot3 = RunTestsHandler.ReadRunningState();
        Assert.NotNull(snapshot3);
        Assert.False(ReferenceEquals(snapshot2, snapshot3));
        Assert.False(ReferenceEquals(snapshot2.testNames, snapshot3!.testNames));
        Assert.Equal(OperationStatus.Running, snapshot2.status);
        Assert.Equal(OperationStatus.Cancelling, snapshot3.status);
        Assert.Equal(new[] { "Suite.TestOne", "Suite.TestTwo" }, snapshot3.testNames);

        var pollHandler = new PollTestsHandler();
        using var pollStream = new MemoryStream();
        using var pollWriter = new StreamWriter(pollStream) { AutoFlush = true };
        pollHandler.Handle(runId, pollWriter);
        string pollResponse = System.Text.Encoding.UTF8.GetString(pollStream.ToArray()).Trim();
        Assert.StartsWith("RUNNING ", pollResponse);
        Assert.Contains("\"status\":\"Cancelling\"", pollResponse);
        Assert.Contains("\"currentTestName\":\"Suite.TestOne\"", pollResponse);

        // Cache-miss path on worker thread reads TestRunningFile via managed JSON without JsonUtility.
        RunTestsHandler.ClearCachedRunState();
        using var missStream = new MemoryStream();
        using var missWriter = new StreamWriter(missStream) { AutoFlush = true };
        pollHandler.Handle(runId, missWriter);
        string missResponse = System.Text.Encoding.UTF8.GetString(missStream.ToArray()).Trim();
        Assert.StartsWith("RUNNING ", missResponse);
        Assert.Contains("\"status\":\"Cancelling\"", missResponse);
    }

    [Fact]
    public void RunTestsHandler_NonCoverageLaunch_WritesRunningDirectlyAndCollapsesDuplicateDiskWrite()
    {
        const string runId = "op-launch-collapsed";
        UnityLeanMcpCompilationTracker.IsCompiling = false;
        UnityLeanMcpCompilationTracker.RefreshPending = false;
        UnityLeanMcpCompilationTracker.RefreshRequired = false;
        UnityLeanMcpCompilationTracker.ScriptCompilationFailed = false;
        UnityEditor.EditorApplication.isCompiling = false;
        UnityEditor.EditorApplication.isUpdating = false;

        var events = new List<string>();
        var writes = new List<UnityLeanMcp.UnityTestRunState>();
        UnityCommandGate.WriteAtomicHook = (path, content, _) =>
        {
            if (string.Equals(path, UnityLeanMcpPaths.TestRunningFile, StringComparison.OrdinalIgnoreCase))
            {
                var parsed = UnityEngine.JsonUtility.FromJson<UnityLeanMcp.UnityTestRunState>(content)!;
                writes.Add(parsed);
                events.Add($"write:{parsed.status}:{(!string.IsNullOrEmpty(parsed.jobGuid) ? "guid" : "noguid")}");
            }
            File.WriteAllText(path, content);
        };

        var handler = new RunTestsHandler();
        using var stream = new MemoryStream();
        using var writer = new RecordingLineWriter(stream, line => events.Add($"ack:{line}"));
        handler.Handle($"{runId} {{\"mode\":\"editmode\"}}", writer);

        Assert.Equal(2, writes.Count);
        Assert.Equal(OperationStatus.Running, writes[0].status);
        Assert.True(string.IsNullOrEmpty(writes[0].jobGuid));
        Assert.Equal(OperationStatus.Running, writes[1].status);
        Assert.False(string.IsNullOrEmpty(writes[1].jobGuid));
        Assert.Equal(new[] { "write:Running:noguid", "ack:RUNNING", "write:Running:guid" }, events);

        Assert.True(RunTestsHandler.TryReadRunningStateJson(runId, out string polledJson));
        var polled = System.Text.Json.JsonSerializer.Deserialize<UnityLeanMcp.Mcp.UnityTestRunState>(polledJson);
        Assert.NotNull(polled);
        Assert.Equal(runId, polled!.RunId);
        Assert.Equal(OperationStatus.Running, polled.Status);
    }

    [Fact]
    public void RunTestsHandler_CoverageLaunch_WritesQueuedBeforePreparationThenRunningOnExecution()
    {
        const string runId = "op-launch-coverage";
        UnityEngine.TestTools.Coverage.enabled = true;
        UnityLeanMcpCompilationTracker.IsCompiling = false;
        UnityLeanMcpCompilationTracker.IsUpdating = false;
        UnityLeanMcpCompilationTracker.RefreshPending = false;
        UnityLeanMcpCompilationTracker.RefreshRequired = false;
        UnityLeanMcpCompilationTracker.AwaitingCompilationStart = false;
        UnityLeanMcpCompilationTracker.CompilationInProgress = false;
        UnityLeanMcpCompilationTracker.ScriptCompilationFailed = false;
        UnityEditor.EditorApplication.isCompiling = false;
        UnityEditor.EditorApplication.isUpdating = false;

        var statusesWritten = new List<string>();
        UnityCommandGate.WriteAtomicHook = (path, content, _) =>
        {
            if (string.Equals(path, UnityLeanMcpPaths.TestRunningFile, StringComparison.OrdinalIgnoreCase))
            {
                var parsed = UnityEngine.JsonUtility.FromJson<UnityLeanMcp.UnityTestRunState>(content)!;
                statusesWritten.Add(parsed.status);
            }
            File.WriteAllText(path, content);
        };

        var handler = new RunTestsHandler();
        using var stream = new MemoryStream();
        using var writer = new StreamWriter(stream) { AutoFlush = true };
        handler.Handle($"{runId} {{\"mode\":\"editmode\",\"coverage\":true}}", writer);

        Assert.Single(statusesWritten);
        Assert.Equal(OperationStatus.Queued, statusesWritten[0]);
        Assert.Equal("RUNNING", System.Text.Encoding.UTF8.GetString(stream.ToArray()).Trim());

        CoverageLifecycleManager.ObserveCompilationStarted();
        CoverageLifecycleManager.ObserveCompilationFinished();
        for (int i = 0; i < 10 && statusesWritten.Count < 3; i++)
            EditorApplication.Tick();

        Assert.Equal(new[] { OperationStatus.Queued, OperationStatus.Running, OperationStatus.Running }, statusesWritten);
    }

    [Fact]
    public void RunTestsHandler_UpdateTestRunProgress_ReusesFilterArraysAndLazilySerializesEscapedJsonOnPoll()
    {
        const string runId = "op-lazy-progress-json";
        Assert.Equal(BeginGateResult.Started, UnityCommandGate.TryBegin(OperationKinds.Test, runId, OperationStatus.Running, out _));
        var initial = new UnityLeanMcp.UnityTestRunState
        {
            runId = runId,
            mode = "EditMode",
            testNames = new[] { "Suite.Test\"One\"", "Suite\\TestTwo" },
            groupNames = new[] { "^Suite\\." },
            categoryNames = null!,
            assemblyNames = new[] { "Assembly.Tests" },
            coverage = true,
            status = OperationStatus.Running,
            jobGuid = "job-123",
            startedUtc = "2026-12-21T00:00:00Z",
            totalTests = 10,
            completedTests = 0,
            passCount = 0,
            failCount = 0,
            skipCount = 0,
            currentTestName = ""
        };
        File.WriteAllText(UnityLeanMcpPaths.TestRunningFile, UnityEngine.JsonUtility.ToJson(initial));
        RunTestsHandler.ClearCachedRunState();

        var before = RunTestsHandler.ReadRunningState();
        Assert.NotNull(before);

        string trickyTestName = "Suite.TestWith\"Quotes\"\\Slash\nNewline\tTab";
        RunTestsHandler.UpdateTestRunProgress(runId, 10, 4, 3, 1, 0, trickyTestName);
        var after = RunTestsHandler.ReadRunningState();
        Assert.NotNull(after);
        Assert.False(ReferenceEquals(before, after));
        Assert.True(ReferenceEquals(before!.testNames, after!.testNames));
        Assert.True(ReferenceEquals(before.groupNames, after.groupNames));
        Assert.True(ReferenceEquals(before.assemblyNames, after.assemblyNames));

        Assert.True(RunTestsHandler.TryReadRunningStateJson(runId, out string json1));
        Assert.True(RunTestsHandler.TryReadRunningStateJson(runId, out string json2));
        Assert.True(ReferenceEquals(json1, json2));
        Assert.DoesNotContain("\n", json1);

        var hostState = System.Text.Json.JsonSerializer.Deserialize<UnityLeanMcp.Mcp.UnityTestRunState>(json1);
        Assert.NotNull(hostState);
        Assert.Equal(runId, hostState!.RunId);
        Assert.Equal("EditMode", hostState.Mode);
        Assert.Equal(OperationStatus.Running, hostState.Status);
        Assert.Equal(10, hostState.TotalTests);
        Assert.Equal(4, hostState.CompletedTests);
        Assert.Equal(3, hostState.PassCount);
        Assert.Equal(1, hostState.FailCount);
        Assert.Equal(0, hostState.SkipCount);
        Assert.Equal(trickyTestName, hostState.CurrentTestName);
        Assert.Equal(new[] { "Suite.Test\"One\"", "Suite\\TestTwo" }, hostState.TestNames);
        Assert.Equal(new[] { "^Suite\\." }, hostState.GroupNames);
        Assert.Empty(hostState.CategoryNames!);
        Assert.Equal(new[] { "Assembly.Tests" }, hostState.AssemblyNames);

        var editorRoundTrip = UnityEngine.JsonUtility.FromJson<UnityLeanMcp.UnityTestRunState>(json1);
        Assert.NotNull(editorRoundTrip);
        Assert.Equal("job-123", editorRoundTrip!.jobGuid);
        Assert.True(editorRoundTrip.coverage);
        Assert.Equal(trickyTestName, editorRoundTrip.currentTestName);
    }

    private sealed class RecordingLineWriter(Stream stream, Action<string> onLine) : StreamWriter(stream)
    {
        public override void WriteLine(string? value)
        {
            base.WriteLine(value);
            onLine(value ?? "");
        }
    }

    [Theory]
    [InlineData(true, "NO_OPERATION")]
    [InlineData(false, "NOT_CANCELABLE")]
    public void CancelOperationHandler_WhenActiveOperationFinishesDuringCancelCall_ReturnsHookResult(
        bool returnNotFound,
        string expectedResponse)
    {
        var registryReturn = returnNotFound ? OperationCancelResult.NotFound : OperationCancelResult.NotCancelable;
        var handler = new CancelOperationHandler();

        Assert.Equal(BeginGateResult.Started, UnityCommandGate.TryBegin(OperationKinds.Test, "op-race-finish", OperationStatus.Running, out _));
        CancelOperationHandler.CancelRouteHook = (_, id) =>
        {
            UnityCommandGate.Complete(id);
            return registryReturn;
        };

        using var stream = new MemoryStream();
        using var writer = new StreamWriter(stream) { AutoFlush = true };
        handler.Handle("op-race-finish", writer);
        Assert.Equal(expectedResponse, System.Text.Encoding.UTF8.GetString(stream.ToArray()).Trim());
    }

    [Fact]
    public async Task TestCancellationFromWorkerRecordsIntentWithoutWritingNativeState()
    {
        const string runId = "worker-cancel";
        Assert.Equal(BeginGateResult.Started, UnityCommandGate.TryBegin(OperationKinds.Test, runId, OperationStatus.Running, out _));
        File.WriteAllText(UnityLeanMcpPaths.TestRunningFile, UnityEngine.JsonUtility.ToJson(
            new UnityLeanMcp.UnityTestRunState { runId = runId, status = OperationStatus.Running, jobGuid = "job" }));
        RunTestsHandler.ClearCachedRunState();
        TestRunnerApi.Active = true;
        int writes = SessionState.SetStringCount;

        var result = await Task.Run(() => RunTestsHandler.CancelActiveTestRun(runId));

        Assert.Equal(OperationCancelResult.Cancelling, result);
        Assert.Equal(writes, SessionState.SetStringCount);
        Assert.Equal(OperationStatus.Running, UnityCommandGate.ReadSnapshot()!.Status);
        Assert.True(RunTestsHandler.IsCancellationRequested(runId));

        UnityLeanMcpDispatcher.Update();
        Assert.Equal(OperationStatus.Cancelling, UnityCommandGate.ReadSnapshot()!.Status);
        Assert.False(File.Exists(UnityLeanMcpPaths.GetTestResultsFile(runId)));
    }

    [Fact]
    public async Task WorkerCancellationSurvivesReloadWhenPersistedAtMainThreadBoundary()
    {
        const string runId = "cancel-before-reload";
        Assert.Equal(BeginGateResult.Started, UnityCommandGate.TryBegin(OperationKinds.Test, runId, OperationStatus.Running, out _));
        Assert.True(await Task.Run(() => UnityCommandGate.TryRequestCancellation(runId, out _)));
        UnityCommandGate.SuspendCancellationForReload();
        Assert.False(await Task.Run(() => UnityCommandGate.TryRequestCancellation("too-late", out _)));
        var requests = (HashSet<string>)typeof(UnityCommandGate).GetField("s_CancellationRequests", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
        requests.Clear();
        typeof(UnityCommandGate).GetField("s_Snapshot", BindingFlags.NonPublic | BindingFlags.Static)!.SetValue(null, null);

        UnityCommandGate.InitializeMainThread();

        Assert.Equal(OperationStatus.Cancelling, UnityCommandGate.ReadSnapshot()!.Status);
        Assert.True(RunTestsHandler.IsCancellationRequested(runId));
        Assert.True(UnityCommandGate.TryRequestCancellation("new-domain", out _));
    }

    [Theory]
    [InlineData("eval")]
    [InlineData("test")]
    [InlineData("refresh")]
    [InlineData("recompile")]
    public async Task CancelledQueuedMutationAndSameIdRetryNeverStart(string kind)
    {
        const string id = "queued-cancel";
        UnityLeanMcpCompilationTracker.IsCompiling = false;
        UnityLeanMcpCompilationTracker.RefreshPending = false;
        UnityLeanMcpCompilationTracker.RefreshRequired = false;
        UnityLeanMcpCompilationTracker.ScriptCompilationFailed = false;
        var compilation = new CompilationProbe(kind);
        ICommandHandler handler = kind == "eval" ? new EvalHandler() : kind == "test" ? new RunTestsHandler() : compilation;
        string payload = kind == "eval" ? id + " return 42;" : kind == "test" ? id + " {\"mode\":\"editmode\"}" : id;
        using var stream = new MemoryStream();
        using var writer = new StreamWriter(stream) { AutoFlush = true };
        UnityLeanMcpDispatcher.Enqueue(() => handler.Handle(payload, writer));
        using var cancelStream = new MemoryStream();
        using var cancelWriter = new StreamWriter(cancelStream) { AutoFlush = true };

        await Task.Run(() => CancelOperationHandler.CancelActiveOperation(id, cancelWriter));
        Assert.Equal("NO_OPERATION", System.Text.Encoding.UTF8.GetString(cancelStream.ToArray()).Trim());
        UnityLeanMcpDispatcher.Update();
        handler.Handle(payload, writer);

        string[] responses = System.Text.Encoding.UTF8.GetString(stream.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, responses.Length);
        Assert.All(responses, r => Assert.StartsWith("INTERRUPTION", r));
        Assert.Null(UnityCommandGate.ReadSnapshot());
        Assert.Equal(0, compilation.Executions);
    }

    [Fact]
    public void CancellingForeignQueuedIdDoesNotCancelActiveOwner()
    {
        Assert.Equal(BeginGateResult.Started, UnityCommandGate.TryBegin(OperationKinds.Eval, "owner", OperationStatus.Executing, out _));
        using var stream = new MemoryStream();
        using var writer = new StreamWriter(stream) { AutoFlush = true };
        CancelOperationHandler.CancelActiveOperation("waiter", writer);
        Assert.Equal("MISMATCH owner", System.Text.Encoding.UTF8.GetString(stream.ToArray()).Trim());
        Assert.False(UnityCommandGate.IsCancellationRequested("owner"));
        UnityCommandGate.Complete("owner");
        Assert.Equal(BeginGateResult.Cancelled, UnityCommandGate.TryBegin(OperationKinds.Eval, "waiter", OperationStatus.Executing, out _));
    }

    [Fact]
    public void CancellationResponseRemainsCancellingWhileBackingWorkIsActive()
    {
        Assert.Equal(BeginGateResult.Started, UnityCommandGate.TryBegin(OperationKinds.Test, "active-cancel", OperationStatus.Executing, out _));
        CancelOperationHandler.CancelRouteHook = (_, _) => OperationCancelResult.Cancelling;
        using var stream = new MemoryStream();
        using var writer = new StreamWriter(stream) { AutoFlush = true };
        CancelOperationHandler.CancelActiveOperation("active-cancel", writer);
        Assert.Equal("CANCELLING", System.Text.Encoding.UTF8.GetString(stream.ToArray()).Trim());
        Assert.True(UnityCommandGate.IsOwnedBy("active-cancel", OperationKinds.Test));
    }

    [Fact]
    public void RunTestsHandler_CancelActiveTestRun_WhenNoActiveRun_ReturnsNotFound()
    {
        RunTestsHandler.ClearCachedRunState();
        Assert.Equal(OperationCancelResult.NotFound, RunTestsHandler.CancelActiveTestRun("op-missing"));
    }

    [Fact]
    public void GetCoverageHandler_ProcessMethod_IgnoresZeroHiddenAndIntMaxOverflowLinesAndUsesPathCache()
    {
        var sampleMethod = typeof(CommandGatePublicationTests).GetMethod(
            nameof(GetCoverageHandler_ProcessMethod_IgnoresZeroHiddenAndIntMaxOverflowLinesAndUsesPathCache))!;
        string rawFile = Path.Combine(_root, "Assets", "Scripts", "Sample.cs");

        UnityEngine.TestTools.Coverage.GetSequencePointsForFunc = _ => new[]
        {
            new UnityEngine.TestTools.CoveredSequencePoint { method = sampleMethod, filename = rawFile, line = 0u, hitCount = 1u },
            new UnityEngine.TestTools.CoveredSequencePoint { method = sampleMethod, filename = rawFile, line = 0xfeefeeu, hitCount = 1u },
            new UnityEngine.TestTools.CoveredSequencePoint { method = sampleMethod, filename = rawFile, line = (uint)int.MaxValue + 1u, hitCount = 1u },
            new UnityEngine.TestTools.CoveredSequencePoint { method = sampleMethod, filename = rawFile, line = uint.MaxValue, hitCount = 1u },
            new UnityEngine.TestTools.CoveredSequencePoint { method = sampleMethod, filename = rawFile, line = 42u, hitCount = 1u },
            new UnityEngine.TestTools.CoveredSequencePoint { method = sampleMethod, filename = rawFile, line = 43u, hitCount = 0u }
        };

        var pointsByFile = new Dictionary<string, List<UnityEngine.TestTools.CoveredSequencePoint>>(StringComparer.OrdinalIgnoreCase);
        var pathCache = new Dictionary<string, string>(StringComparer.Ordinal);

        CoverageSequencePointHarvester.ProcessMethod(sampleMethod, _root, pointsByFile, pathCache);

        Assert.Single(pointsByFile);
        Assert.True(pointsByFile.TryGetValue("Assets/Scripts/Sample.cs", out var recordedPoints));
        Assert.NotNull(recordedPoints);
        Assert.Equal(new uint[] { 42u, 43u }, recordedPoints!.Select(p => p.line).ToArray());
        Assert.True(pathCache.TryGetValue(rawFile, out string? cachedRelPath));
        Assert.Equal("Assets/Scripts/Sample.cs", cachedRelPath);

        // Verify pre-populated cache entry is honored directly without re-normalizing
        var pointsWithCustomCache = new Dictionary<string, List<UnityEngine.TestTools.CoveredSequencePoint>>(StringComparer.OrdinalIgnoreCase);
        var customCache = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [rawFile] = "Assets/Cached/CustomMapped.cs"
        };
        CoverageSequencePointHarvester.ProcessMethod(sampleMethod, _root, pointsWithCustomCache, customCache);
        Assert.True(pointsWithCustomCache.ContainsKey("Assets/Cached/CustomMapped.cs"));
    }

    [Fact]
    public void RunTestsHandler_FailedOnlyZeroMatchFastPath_PublishesPassedResultAndWritesRunning()
    {
        UnityLeanMcpCompilationTracker.IsCompiling = false;
        UnityLeanMcpCompilationTracker.RefreshPending = false;
        UnityLeanMcpCompilationTracker.RefreshRequired = false;
        UnityLeanMcpCompilationTracker.ScriptCompilationFailed = false;

        var handler = new RunTestsHandler();
        using var stream = new MemoryStream();
        using var writer = new StreamWriter(stream) { AutoFlush = true };

        handler.Handle("op-empty-failed {\"mode\":\"editmode\",\"failedOnly\":true}", writer);

        string response = System.Text.Encoding.UTF8.GetString(stream.ToArray()).Trim();
        Assert.Equal("RUNNING", response);
        Assert.Null(UnityCommandGate.ReadSnapshot());

        string resultPath = UnityLeanMcpPaths.GetTestResultsFile("op-empty-failed");
        Assert.True(File.Exists(resultPath));
        var published = UnityEngine.JsonUtility.FromJson<UnityLeanMcp.UnityTestRunResult>(File.ReadAllText(resultPath));
        Assert.NotNull(published);
        Assert.Equal("op-empty-failed", published!.runId);
        Assert.True(published.success);
        Assert.Equal("Passed", published.resultState);
        Assert.Equal("No previously failed tests found.", published.message);
    }

    [Fact]
    public void MyTestCallbacks_RunFinished_MarksRunCancelledWhenCancellationRequestedBeforeStatusUpdate()
    {
        const string runId = "op-pending-cancel";
        Assert.Equal(BeginGateResult.Started, UnityCommandGate.TryBegin(OperationKinds.Test, runId, OperationStatus.Running, out _));
        var state = new UnityLeanMcp.UnityTestRunState { runId = runId, status = OperationStatus.Running, totalTests = 1 };
        File.WriteAllText(UnityLeanMcpPaths.TestRunningFile, UnityEngine.JsonUtility.ToJson(state));
        RunTestsHandler.ClearCachedRunState();

        // Worker thread requested cancellation, but main thread has not updated runState.status yet
        Assert.True(UnityCommandGate.TryRequestCancellation(runId, out _));

        var callbacks = new MyTestCallbacks();
        callbacks.BindRun(runId);
        callbacks.RunFinished(new StubTestResultAdaptor
        {
            Name = "Suite",
            FullName = "Suite",
            ResultState = "Passed",
            TestStatus = UnityEditor.TestTools.TestRunner.Api.TestStatus.Passed,
            PassCount = 1,
            FailCount = 0
        });

        string resultPath = UnityLeanMcpPaths.GetTestResultsFile(runId);
        Assert.True(File.Exists(resultPath));
        var published = UnityEngine.JsonUtility.FromJson<UnityLeanMcp.UnityTestRunResult>(File.ReadAllText(resultPath));
        Assert.NotNull(published);
        Assert.False(published!.success);
        Assert.Equal(OperationStatus.Cancelled, published.resultState);
    }

    [Fact]
    public void MyTestCallbacks_RunFinished_RecordsSuiteFailureWhenParentSuiteFailsWithNoChildFailures()
    {
        const string runId = "op-suite-failure";
        Assert.Equal(BeginGateResult.Started, UnityCommandGate.TryBegin(OperationKinds.Test, runId, OperationStatus.Running, out _));
        var state = new UnityLeanMcp.UnityTestRunState { runId = runId, status = OperationStatus.Running, totalTests = 1 };
        File.WriteAllText(UnityLeanMcpPaths.TestRunningFile, UnityEngine.JsonUtility.ToJson(state));
        RunTestsHandler.ClearCachedRunState();

        var skippedChild = new StubTestResultAdaptor
        {
            Name = "ChildTest",
            FullName = "MyNamespace.OneTimeSetUpSuite.ChildTest",
            ResultState = "Skipped",
            TestStatus = UnityEditor.TestTools.TestRunner.Api.TestStatus.Skipped
        };
        var failedSuite = new StubTestResultAdaptor
        {
            Name = "OneTimeSetUpSuite",
            FullName = "MyNamespace.OneTimeSetUpSuite",
            ResultState = "Failed: Error",
            TestStatus = UnityEditor.TestTools.TestRunner.Api.TestStatus.Failed,
            FailCount = 1,
            Message = "OneTimeSetUp: System.InvalidOperationException : fixture setup boom",
            StackTrace = "at MyNamespace.OneTimeSetUpSuite.SetUp() in Suite.cs:line 10",
            Output = "OneTimeSetUp log line\n",
            Children = new[] { skippedChild }
        };

        var callbacks = new MyTestCallbacks();
        callbacks.BindRun(runId);
        callbacks.RunFinished(failedSuite);

        string resultPath = UnityLeanMcpPaths.GetTestResultsFile(runId);
        Assert.True(File.Exists(resultPath));
        var published = UnityEngine.JsonUtility.FromJson<UnityLeanMcp.UnityTestRunResult>(File.ReadAllText(resultPath));
        Assert.NotNull(published);
        Assert.False(published!.success);
        Assert.Single(published.failedTests);
        Assert.Equal("MyNamespace.OneTimeSetUpSuite", published.failedTests[0].fullName);
        Assert.Equal("OneTimeSetUp: System.InvalidOperationException : fixture setup boom", published.failedTests[0].message);
        Assert.Equal("OneTimeSetUp log line\n", published.failedTests[0].output);
    }

    [Fact]
    public void MyTestCallbacks_RunFinished_ReconstructsCapturedOutputFromFinalTreeAcrossReload()
    {
        const string runId = "op-captured-output-reload";
        Assert.Equal(BeginGateResult.Started, UnityCommandGate.TryBegin(OperationKinds.Test, runId, OperationStatus.Running, out _));
        var state = new UnityLeanMcp.UnityTestRunState { runId = runId, status = OperationStatus.Running, totalTests = 2 };
        File.WriteAllText(UnityLeanMcpPaths.TestRunningFile, UnityEngine.JsonUtility.ToJson(state));
        RunTestsHandler.ClearCachedRunState();

        // Simulate a fresh callback instance created after a domain reload with no prior TestFinished state.
        var recoveredCallbacks = new MyTestCallbacks();
        recoveredCallbacks.BindRun(runId);
        recoveredCallbacks.RunFinished(new StubTestResultAdaptor
        {
            Name = "Suite",
            FullName = "Suite",
            ResultState = "Failed (Child)",
            TestStatus = UnityEditor.TestTools.TestRunner.Api.TestStatus.Failed,
            FailCount = 2,
            PassCount = 0,
            Children = new UnityEditor.TestTools.TestRunner.Api.ITestResultAdaptor[]
            {
                new StubTestResultAdaptor
                {
                    Name = "FailWithOutput",
                    FullName = "Suite.FailWithOutput",
                    ResultState = "Failed",
                    TestStatus = UnityEditor.TestTools.TestRunner.Api.TestStatus.Failed,
                    Message = "Expected true",
                    StackTrace = "at Suite.FailWithOutput()",
                    Output = "Debug.Log line 1\nTestContext line 2\n"
                },
                new StubTestResultAdaptor
                {
                    Name = "FailWithoutOutput",
                    FullName = "Suite.FailWithoutOutput",
                    ResultState = "Failed",
                    TestStatus = UnityEditor.TestTools.TestRunner.Api.TestStatus.Failed,
                    Message = "Expected 1",
                    StackTrace = "at Suite.FailWithoutOutput()",
                    Output = ""
                }
            }
        });

        string resultPath = UnityLeanMcpPaths.GetTestResultsFile(runId);
        Assert.True(File.Exists(resultPath));
        string rawJson = File.ReadAllText(resultPath);

        var editorResult = UnityEngine.JsonUtility.FromJson<UnityLeanMcp.UnityTestRunResult>(rawJson);
        Assert.NotNull(editorResult);
        Assert.Equal(2, editorResult!.failedTests.Count);
        Assert.Equal("Debug.Log line 1\nTestContext line 2\n", editorResult.failedTests[0].output);
        Assert.Equal("", editorResult.failedTests[1].output);

        // Verify cross-boundary JSON compatibility with the MCP host DTO.
        var hostResult = System.Text.Json.JsonSerializer.Deserialize<UnityLeanMcp.Mcp.UnityTestRunResult>(rawJson);
        Assert.NotNull(hostResult);
        Assert.Equal(2, hostResult!.FailedTests.Count);
        Assert.Equal("Debug.Log line 1\nTestContext line 2\n", hostResult.FailedTests[0].Output);
        Assert.Equal("", hostResult.FailedTests[1].Output);
    }

    [Fact]
    public void MyTestCallbacks_CompletedAggregateAssertionFailureStillCapturesCoverage()
    {
        const string runId = "coverage-assertion-failure";
        UnityEngine.TestTools.Coverage.enabled = false;
        Assert.Equal(BeginGateResult.Started, UnityCommandGate.TryBegin(OperationKinds.Test, runId, OperationStatus.Running, out _));
        CoverageLifecycleManager.BeginCoverageAttempt(runId);
        PrepareCoverageForRun(runId);
        var state = new UnityLeanMcp.UnityTestRunState
        {
            runId = runId,
            status = OperationStatus.Running,
            mode = "EditMode",
            coverage = true,
            totalTests = 2
        };
        Directory.CreateDirectory(Path.GetDirectoryName(UnityLeanMcpPaths.TestRunningFile)!);
        File.WriteAllText(UnityLeanMcpPaths.TestRunningFile, UnityEngine.JsonUtility.ToJson(state));
        RunTestsHandler.ClearCachedRunState();

        var callbacks = new MyTestCallbacks();
        callbacks.BindRun(runId);
        callbacks.RunStarted(new StubTestAdaptor { TestCaseCount = 2 });
        callbacks.RunFinished(new StubTestResultAdaptor
        {
            Name = "Suite",
            FullName = "Suite",
            ResultState = "Failed (Child)",
            TestStatus = UnityEditor.TestTools.TestRunner.Api.TestStatus.Failed,
            FailCount = 1,
            PassCount = 1,
            Children = new UnityEditor.TestTools.TestRunner.Api.ITestResultAdaptor[]
            {
                new StubTestResultAdaptor { Name = "Fail", FullName = "Suite.Fail", ResultState = "Failed", TestStatus = UnityEditor.TestTools.TestRunner.Api.TestStatus.Failed },
                new StubTestResultAdaptor { Name = "Pass", FullName = "Suite.Pass", ResultState = "Passed", TestStatus = UnityEditor.TestTools.TestRunner.Api.TestStatus.Passed }
            }
        });

        Assert.NotEmpty(SessionState.GetString(CoverageLifecycleManager.CapturedCoverageKey, "")!);
        Assert.Equal("restoring", CoverageLifecycleManager.GetCoverageAttemptPhase(runId));
        CoverageLifecycleManager.ObserveCompilationStarted();
        CoverageLifecycleManager.ObserveCompilationFinished();
        for (int i = 0; i < 6; i++) EditorApplication.Tick();

        string resultPath = UnityLeanMcpPaths.GetTestResultsFile(runId);
        Assert.True(File.Exists(resultPath));
        var result = UnityEngine.JsonUtility.FromJson<UnityLeanMcp.UnityTestRunResult>(File.ReadAllText(resultPath));
        Assert.NotNull(result);
        Assert.False(result!.success);
        Assert.Equal(1, result.failCount);
        Assert.Equal(1, result.passCount);
        Assert.Equal("available", result.coverageStatus);
    }

    [Theory]
    [InlineData("infrastructure")]
    [InlineData("cancelled")]
    public void MyTestCallbacks_InfrastructureOrCancellationCannotBeReplacedByLateCompletedResult(string terminalKind)
    {
        string runId = "coverage-partial-" + terminalKind;
        UnityEngine.TestTools.Coverage.enabled = false;
        Assert.Equal(BeginGateResult.Started, UnityCommandGate.TryBegin(OperationKinds.Test, runId, OperationStatus.Running, out _));
        CoverageLifecycleManager.BeginCoverageAttempt(runId);
        PrepareCoverageForRun(runId);
        var state = new UnityLeanMcp.UnityTestRunState
        {
            runId = runId,
            status = OperationStatus.Running,
            mode = "EditMode",
            coverage = true,
            totalTests = 2
        };
        Directory.CreateDirectory(Path.GetDirectoryName(UnityLeanMcpPaths.TestRunningFile)!);
        File.WriteAllText(UnityLeanMcpPaths.TestRunningFile, UnityEngine.JsonUtility.ToJson(state));
        RunTestsHandler.ClearCachedRunState();

        var first = new MyTestCallbacks();
        first.BindRun(runId);
        first.RunStarted(new StubTestAdaptor { TestCaseCount = 2 });
        if (terminalKind == "infrastructure") first.OnInfrastructureFailure("Runner infrastructure failed.");
        else first.OnRunCancelled("Cancelled during the run.");

        var lateCallback = new MyTestCallbacks();
        lateCallback.BindRun(runId);
        lateCallback.RunFinished(new StubTestResultAdaptor
        {
            Name = "Suite",
            FullName = "Suite",
            ResultState = "Failed (Child)",
            TestStatus = UnityEditor.TestTools.TestRunner.Api.TestStatus.Failed,
            FailCount = 1,
            PassCount = 1
        });

        Assert.Empty(SessionState.GetString(CoverageLifecycleManager.CapturedCoverageKey, "")!);
        Assert.Equal("restoring", CoverageLifecycleManager.GetCoverageAttemptPhase(runId));
        CoverageLifecycleManager.ObserveCompilationStarted();
        CoverageLifecycleManager.ObserveCompilationFinished();
        for (int i = 0; i < 6; i++) EditorApplication.Tick();

        string resultPath = UnityLeanMcpPaths.GetTestResultsFile(runId);
        Assert.True(File.Exists(resultPath));
        var result = UnityEngine.JsonUtility.FromJson<UnityLeanMcp.UnityTestRunResult>(File.ReadAllText(resultPath));
        Assert.NotNull(result);
        Assert.False(result!.success);
        Assert.Equal("unavailable", result.coverageStatus);
        Assert.Null(UnityCommandGate.ReadSnapshot());
        Assert.Empty(SessionState.GetString(CoverageLifecycleManager.CapturedCoverageKey, "")!);
    }

    [Theory]
    [InlineData("OnError")]
    [InlineData("OnRunCancelled")]
    [InlineData("OnRunInterrupted")]
    [InlineData("OnInfrastructureFailure")]
    public void MyTestCallbacks_TestFinishedGuardsUnboundRunId_AndErrorCallbacksPreservePassAndSkipCounts(string callbackKind)
    {
        string runId = "op-counts-" + callbackKind;
        Assert.Equal(BeginGateResult.Started, UnityCommandGate.TryBegin(OperationKinds.Test, runId, OperationStatus.Running, out _));
        var state = new UnityLeanMcp.UnityTestRunState { runId = runId, status = OperationStatus.Running, totalTests = 3 };
        File.WriteAllText(UnityLeanMcpPaths.TestRunningFile, UnityEngine.JsonUtility.ToJson(state));
        RunTestsHandler.ClearCachedRunState();

        var callbacks = new MyTestCallbacks();

        // Unbound TestFinished (m_RunId is null) must be ignored
        callbacks.TestFinished(new StubTestResultAdaptor
        {
            Name = "UnboundPass",
            FullName = "Suite.UnboundPass",
            TestStatus = UnityEditor.TestTools.TestRunner.Api.TestStatus.Passed
        });

        callbacks.BindRun(runId);
        callbacks.TestFinished(new StubTestResultAdaptor
        {
            Name = "Pass1",
            FullName = "Suite.Pass1",
            TestStatus = UnityEditor.TestTools.TestRunner.Api.TestStatus.Passed
        });
        callbacks.TestFinished(new StubTestResultAdaptor
        {
            Name = "Pass2",
            FullName = "Suite.Pass2",
            TestStatus = UnityEditor.TestTools.TestRunner.Api.TestStatus.Passed
        });
        callbacks.TestFinished(new StubTestResultAdaptor
        {
            Name = "Skip1",
            FullName = "Suite.Skip1",
            TestStatus = UnityEditor.TestTools.TestRunner.Api.TestStatus.Skipped
        });

        switch (callbackKind)
        {
            case "OnError":
                callbacks.OnError("Runner error");
                break;
            case "OnRunCancelled":
                callbacks.OnRunCancelled("Cancelled mid-run");
                break;
            case "OnRunInterrupted":
                callbacks.OnRunInterrupted("Interrupted mid-run");
                break;
            case "OnInfrastructureFailure":
                callbacks.OnInfrastructureFailure("Infrastructure failure mid-run");
                break;
        }

        string resultPath = UnityLeanMcpPaths.GetTestResultsFile(runId);
        Assert.True(File.Exists(resultPath));
        var published = UnityEngine.JsonUtility.FromJson<UnityLeanMcp.UnityTestRunResult>(File.ReadAllText(resultPath));
        Assert.NotNull(published);
        Assert.False(published!.success);
        Assert.Equal(2, published.passCount);
        Assert.Equal(1, published.skipCount);
    }

    [Theory]
    [InlineData("OnError", 0)]
    [InlineData("OnError", 1)]
    [InlineData("OnRunCancelled", 0)]
    [InlineData("OnRunCancelled", 1)]
    [InlineData("OnRunInterrupted", 0)]
    [InlineData("OnRunInterrupted", 1)]
    [InlineData("OnInfrastructureFailure", 0)]
    [InlineData("OnInfrastructureFailure", 1)]
    public void MyTestCallbacks_ErrorCallbacksPreserveRestoredFailCountAcrossReload(string callbackKind, int postReloadFailures)
    {
        string runId = $"op-reload-failcount-{callbackKind}-{postReloadFailures}";
        Assert.Equal(BeginGateResult.Started, UnityCommandGate.TryBegin(OperationKinds.Test, runId, OperationStatus.Running, out _));
        var state = new UnityLeanMcp.UnityTestRunState
        {
            runId = runId,
            status = OperationStatus.Running,
            totalTests = 6,
            completedTests = 4,
            passCount = 1,
            failCount = 2,
            skipCount = 1
        };
        Directory.CreateDirectory(Path.GetDirectoryName(UnityLeanMcpPaths.TestRunningFile)!);
        File.WriteAllText(UnityLeanMcpPaths.TestRunningFile, UnityEngine.JsonUtility.ToJson(state));
        RunTestsHandler.ClearCachedRunState();

        // Simulate a recreated callback after domain reload: BindRun restores m_FailCount (2),
        // while the in-memory m_FailedTests list starts empty.
        var recovered = new MyTestCallbacks();
        recovered.BindRun(runId);

        for (int i = 0; i < postReloadFailures; i++)
        {
            recovered.TestFinished(new StubTestResultAdaptor
            {
                Name = $"PostReloadFail{i}",
                FullName = $"Suite.PostReloadFail{i}",
                TestStatus = UnityEditor.TestTools.TestRunner.Api.TestStatus.Failed,
                Message = "assertion failed"
            });
        }

        switch (callbackKind)
        {
            case "OnError":
                recovered.OnError("Runner error after reload");
                break;
            case "OnRunCancelled":
                recovered.OnRunCancelled("Cancelled after reload");
                break;
            case "OnRunInterrupted":
                recovered.OnRunInterrupted("Interrupted after reload");
                break;
            case "OnInfrastructureFailure":
                recovered.OnInfrastructureFailure("Infrastructure failure after reload");
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(callbackKind), callbackKind, null);
        }

        string resultPath = UnityLeanMcpPaths.GetTestResultsFile(runId);
        Assert.True(File.Exists(resultPath));
        var published = UnityEngine.JsonUtility.FromJson<UnityLeanMcp.UnityTestRunResult>(File.ReadAllText(resultPath));
        Assert.NotNull(published);
        Assert.False(published!.success);
        Assert.Equal(2 + postReloadFailures, published.failCount);
        Assert.Equal(1, published.passCount);
        Assert.Equal(1, published.skipCount);
        Assert.Equal(postReloadFailures, published.failedTests.Count);
    }

    [Theory]
    [InlineData("baseline-preparing")]
    [InlineData("enabling")]
    public void CancelledOrFailedCoveragePreparation_TransitionsToRestoringAndReleasesOwnership(string cancelPhase)
    {
        string runId = "coverage-cancel-" + cancelPhase;
        string resultPath = UnityLeanMcpPaths.GetTestResultsFile(runId);
        UnityEngine.TestTools.Coverage.enabled = false;
        TestRunnerApi.ActiveStateKnown = true;
        TestRunnerApi.Active = false;
        UnityEditor.EditorApplication.isCompiling = false;
        UnityEditor.EditorApplication.isUpdating = false;
        UnityLeanMcpCompilationTracker.IsCompiling = false;
        UnityLeanMcpCompilationTracker.IsUpdating = false;
        UnityLeanMcpCompilationTracker.RefreshRequired = false;
        UnityLeanMcpCompilationTracker.RefreshPending = false;
        UnityLeanMcpCompilationTracker.AwaitingCompilationStart = false;
        UnityLeanMcpCompilationTracker.CompilationInProgress = false;
        UnityLeanMcpCompilationTracker.ScriptCompilationFailed = false;
        UnityCommandGate.WriteAtomicHook = (p, json, _) => File.WriteAllText(p, json);

        Assert.Equal(BeginGateResult.Started, UnityCommandGate.TryBegin(OperationKinds.Test, runId, OperationStatus.Running, out _));
        var state = new UnityLeanMcp.UnityTestRunState { runId = runId, mode = "EditMode", coverage = true, status = OperationStatus.Running };
        Directory.CreateDirectory(Path.GetDirectoryName(UnityLeanMcpPaths.TestRunningFile)!);
        File.WriteAllText(UnityLeanMcpPaths.TestRunningFile, UnityEngine.JsonUtility.ToJson(state));
        RunTestsHandler.ClearCachedRunState();
        CoverageLifecycleManager.BeginCoverageAttempt(runId);
        CoverageLifecycleManager.ObserveCompilationStarted();

        if (cancelPhase == "enabling")
        {
            CoverageLifecycleManager.ObserveCompilationFinished();
            for (int i = 0; i < 5; i++)
                Assert.Equal(i == 4, CoverageLifecycleManager.AdvanceCoverageLifecycle(runId, restoration: false));
            Assert.True(CoverageLifecycleManager.EstablishCoverageBaseline(runId));
            Assert.Equal("enabling", CoverageLifecycleManager.GetCoverageAttemptPhase(runId));
            CoverageLifecycleManager.ObserveCompilationStarted();
        }

        Assert.True(UnityCommandGate.TryRequestCancellation(runId, out _));
        RunTestsHandler.WriteCancelledResult(runId);

        Assert.Equal("restoring", CoverageLifecycleManager.GetCoverageAttemptPhase(runId));
        Assert.True(UnityCommandGate.IsOwnedBy(runId, OperationKinds.Test));
        Assert.False(File.Exists(resultPath));

        CoverageLifecycleManager.ObserveCompilationStarted();
        CoverageLifecycleManager.ObserveCompilationFinished();
        for (int i = 0; i < 8 && !File.Exists(resultPath); i++)
            EditorApplication.Tick();

        Assert.True(File.Exists(resultPath));
        Assert.False(UnityCommandGate.IsOwnedBy(runId, OperationKinds.Test));
        Assert.Null(UnityCommandGate.ReadSnapshot());
        Assert.False(UnityEngine.TestTools.Coverage.enabled);
    }

    [Fact]
    public void CoverageRestorationAcrossReload_WhenRefreshRequiredResetsTrueAfterSettingApplied_CompletesRestoration()
    {
        const string runId = "coverage-reload-refresh-required";
        string path = Path.Combine(_root, "coverage-reload-restored.json");
        UnityEngine.TestTools.Coverage.enabled = false;
        Assert.Equal(BeginGateResult.Started, UnityCommandGate.TryBegin(OperationKinds.Test, runId, OperationStatus.Running, out _));
        CoverageLifecycleManager.BeginCoverageAttempt(runId);
        PrepareCoverageForRun(runId);
        RunTestsHandler.MarkCoverageRunStarted(runId);
        RunTestsHandler.MarkCoverageRunCompleted(runId, complete: true);
        UnityCommandGate.WriteAtomicHook = (_, _, _) => throw new IOException("locked during first publish");

        UnityCommandGate.PublishResult(OperationKinds.Test, runId, path,
            "{\"runId\":\"coverage-reload-refresh-required\",\"success\":true,\"resultState\":\"Passed\"}");

        Assert.False(UnityEngine.TestTools.Coverage.enabled);
        Assert.True(UnityCommandGate.IsOwnedBy(runId, OperationKinds.Test));
        Assert.True(UnityCommandGate.HasPendingResult(runId));

        // Simulate domain reload where static state is lost and RefreshRequired starts true.
        typeof(PendingResultPublisher).GetField("s_PendingResult", BindingFlags.NonPublic | BindingFlags.Static)!.SetValue(null, null);
        typeof(UnityCommandGate).GetField("s_Snapshot", BindingFlags.NonPublic | BindingFlags.Static)!.SetValue(null, null);
        UnityLeanMcpCompilationTracker.RefreshRequired = true;
        UnityCommandGate.WriteAtomicHook = (p, json, _) => File.WriteAllText(p, json);

        UnityCommandGate.InitializeMainThread();
        CoverageLifecycleManager.ObserveCompilationStarted();
        CoverageLifecycleManager.ObserveCompilationFinished();
        for (int i = 0; i < 8 && !File.Exists(path); i++)
            EditorApplication.Tick();

        Assert.True(File.Exists(path));
        Assert.Null(UnityCommandGate.ReadSnapshot());
        Assert.Empty(SessionState.GetString(CoverageLifecycleManager.CoverageAttemptKey, "")!);
        var result = UnityEngine.JsonUtility.FromJson<UnityLeanMcp.UnityTestRunResult>(File.ReadAllText(path));
        Assert.NotNull(result);
        Assert.Equal("available", result!.coverageStatus);
    }

    [Fact]
    public void BeginAttemptRestoration_WhenCaptureReturnsFalse_PreservesCaptureAttemptedAndPreventsRecapture()
    {
        const string runId = "coverage-capture-false-preserves-claim";
        UnityEngine.TestTools.Coverage.enabled = false;
        CoverageLifecycleManager.BeginCoverageAttempt(runId);
        PrepareCoverageForRun(runId);
        RunTestsHandler.MarkCoverageRunStarted(runId);
        RunTestsHandler.MarkCoverageRunCompleted(runId, complete: true);

        // Simulate Coverage.enabled turning false right before restoration attempts capture.
        UnityEngine.TestTools.Coverage.enabled = false;
        var outcome = CoverageLifecycleManager.CompleteCoverageAttempt(runId);
        Assert.Equal(CoverageCompletionState.Pending, outcome.State);

        using var document = System.Text.Json.JsonDocument.Parse(
            SessionState.GetString(CoverageLifecycleManager.CoverageAttemptKey, "")!);
        var root = document.RootElement;
        Assert.Equal(CoverageAttemptPhase.Restoring, root.GetProperty("phase").GetString());
        Assert.True(root.GetProperty("terminalResultClaimed").GetBoolean());
        Assert.True(root.GetProperty("captureAttempted").GetBoolean());
        Assert.Equal(CoverageCompletionOutcome.UnavailableStatus, root.GetProperty("captureStatus").GetString());
        Assert.Empty(SessionState.GetString(CoverageLifecycleManager.CapturedCoverageKey, "")!);

        // Re-enabling Coverage must not allow a second capture attempt.
        UnityEngine.TestTools.Coverage.enabled = true;
        Assert.False(CoverageLifecycleManager.CaptureCoverage(runId));
        Assert.Empty(SessionState.GetString(CoverageLifecycleManager.CapturedCoverageKey, "")!);
    }

    [Fact]
    public void BeginAttemptRestoration_WhenCaptureThrows_PreservesCaptureAttemptedAndPreventsRecapture()
    {
        const string runId = "coverage-capture-throw-preserves-claim";
        UnityEngine.TestTools.Coverage.enabled = true;
        CoverageLifecycleManager.BeginCoverageAttempt(runId);
        PrepareCoverageForRun(runId);
        RunTestsHandler.MarkCoverageRunStarted(runId);
        RunTestsHandler.MarkCoverageRunCompleted(runId, complete: true);

        UnityEditor.Compilation.CompilationPipeline.GetAssembliesFunc =
            () => throw new InvalidOperationException("Simulated identity failure during capture.");
        try
        {
            var outcome = CoverageLifecycleManager.CompleteCoverageAttempt(runId);
            Assert.Equal(CoverageCompletionState.Pending, outcome.State);
        }
        finally
        {
            UnityEditor.Compilation.CompilationPipeline.GetAssembliesFunc = null;
        }

        using var document = System.Text.Json.JsonDocument.Parse(
            SessionState.GetString(CoverageLifecycleManager.CoverageAttemptKey, "")!);
        var root = document.RootElement;
        Assert.Equal(CoverageAttemptPhase.Restoring, root.GetProperty("phase").GetString());
        Assert.True(root.GetProperty("terminalResultClaimed").GetBoolean());
        Assert.True(root.GetProperty("captureAttempted").GetBoolean());
        Assert.Equal(CoverageCompletionOutcome.UnavailableStatus, root.GetProperty("captureStatus").GetString());
        Assert.Contains("Simulated identity failure during capture.", root.GetProperty("captureMessage").GetString());
        Assert.Empty(SessionState.GetString(CoverageLifecycleManager.CapturedCoverageKey, "")!);

        // One-shot capture claim must remain set even after the exception.
        Assert.False(CoverageLifecycleManager.CaptureCoverage(runId));
        Assert.Empty(SessionState.GetString(CoverageLifecycleManager.CapturedCoverageKey, "")!);
    }

    [Fact]
    public void BeginAttemptRestoration_WhenTerminalResultNotYetClaimed_PersistsClaimBeforeCaptureAndCapturesCoverage()
    {
        const string runId = "coverage-persist-terminal-claim-before-capture";
        UnityEngine.TestTools.Coverage.enabled = true;
        CoverageLifecycleManager.BeginCoverageAttempt(runId);
        PrepareCoverageForRun(runId);
        RunTestsHandler.MarkCoverageRunStarted(runId);
        RunTestsHandler.MarkCoverageRunCompleted(runId, complete: true);

        // Reset terminalResultClaimed in persisted SessionState while keeping testCompleted and runnerStarted true.
        var json = System.Text.Json.Nodes.JsonNode.Parse(
            SessionState.GetString(CoverageLifecycleManager.CoverageAttemptKey, "")!)!.AsObject();
        json["terminalResultClaimed"] = false;
        SessionState.SetString(CoverageLifecycleManager.CoverageAttemptKey, json.ToJsonString());

        var outcome = CoverageLifecycleManager.CompleteCoverageAttempt(runId);
        Assert.Equal(CoverageCompletionState.Pending, outcome.State);

        using var document = System.Text.Json.JsonDocument.Parse(
            SessionState.GetString(CoverageLifecycleManager.CoverageAttemptKey, "")!);
        var root = document.RootElement;
        Assert.Equal(CoverageAttemptPhase.Restoring, root.GetProperty("phase").GetString());
        Assert.True(root.GetProperty("terminalResultClaimed").GetBoolean());
        Assert.True(root.GetProperty("captureAttempted").GetBoolean());
        Assert.Equal(CoverageCompletionOutcome.AvailableStatus, root.GetProperty("captureStatus").GetString());
        Assert.NotEmpty(SessionState.GetString(CoverageLifecycleManager.CapturedCoverageKey, "")!);
    }

    [Fact]
    public void BeginAttemptRestoration_WhenCaptureSucceeds_PersistsCaptureAttempted()
    {
        const string runId = "coverage-capture-success-persists-claim";
        UnityEngine.TestTools.Coverage.enabled = true;
        CoverageLifecycleManager.BeginCoverageAttempt(runId);
        PrepareCoverageForRun(runId);
        RunTestsHandler.MarkCoverageRunStarted(runId);
        RunTestsHandler.MarkCoverageRunCompleted(runId, complete: true);

        var outcome = CoverageLifecycleManager.CompleteCoverageAttempt(runId);
        Assert.Equal(CoverageCompletionState.Pending, outcome.State);

        using var document = System.Text.Json.JsonDocument.Parse(
            SessionState.GetString(CoverageLifecycleManager.CoverageAttemptKey, "")!);
        var root = document.RootElement;
        Assert.Equal(CoverageAttemptPhase.Restoring, root.GetProperty("phase").GetString());
        Assert.True(root.GetProperty("terminalResultClaimed").GetBoolean());
        Assert.True(root.GetProperty("captureAttempted").GetBoolean());
        Assert.Equal(CoverageCompletionOutcome.AvailableStatus, root.GetProperty("captureStatus").GetString());
        Assert.NotEmpty(SessionState.GetString(CoverageLifecycleManager.CapturedCoverageKey, "")!);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ApplyCoverageRestoration_WhenSynchronousCompilationStartsDuringRefreshOrSetting_DoesNotOverwriteStartedFlag(bool duringRefresh)
    {
        string runId = "coverage-sync-start-" + (duringRefresh ? "refresh" : "setting");
        string path = Path.Combine(_root, runId + ".json");
        UnityEngine.TestTools.Coverage.enabled = false;
        Assert.Equal(BeginGateResult.Started, UnityCommandGate.TryBegin(OperationKinds.Test, runId, OperationStatus.Running, out _));
        CoverageLifecycleManager.BeginCoverageAttempt(runId);
        PrepareCoverageForRun(runId);
        RunTestsHandler.MarkCoverageRunStarted(runId);
        RunTestsHandler.MarkCoverageRunCompleted(runId, complete: true);

        if (duringRefresh)
        {
            UnityLeanMcpCompilationTracker.RefreshRequired = true;
            UnityEditor.AssetDatabase.RefreshFunc = _ => CoverageLifecycleManager.ObserveCompilationStarted();
        }
        else
        {
            UnityLeanMcpCompilationTracker.RefreshRequired = false;
            UnityEngine.TestTools.Coverage.SetEnabledAction = enabled =>
            {
                if (!enabled) CoverageLifecycleManager.ObserveCompilationStarted();
            };
        }

        UnityCommandGate.WriteAtomicHook = (p, json, _) => File.WriteAllText(p, json);
        UnityCommandGate.PublishResult(OperationKinds.Test, runId, path,
            "{\"runId\":\"" + runId + "\",\"success\":true,\"resultState\":\"Passed\"}");

        UnityEngine.TestTools.Coverage.SetEnabledAction = null;
        UnityEditor.AssetDatabase.RefreshFunc = null;
        Assert.False(File.Exists(path));

        // Only finish is observed (start already fired synchronously inside Refresh/Coverage.enabled).
        CoverageLifecycleManager.ObserveCompilationFinished();
        for (int i = 0; i < 8 && !File.Exists(path); i++)
            EditorApplication.Tick();

        Assert.True(File.Exists(path));
        Assert.Null(UnityCommandGate.ReadSnapshot());
    }

    [Theory]
    [InlineData("refresh")]
    [InlineData("recompile")]
    [InlineData("eval")]
    [InlineData("test")]
    public void InitializeMainThread_WithInterruptedStatusAndNoPendingResult_PublishesInterruptionAndClearsOwnership(string kind)
    {
        string? published = null;
        string opId = "interrupted-" + kind;
        UnityCommandGate.WriteAtomicHook = (_, json, _) => published = json;
        Assert.Equal(BeginGateResult.Started, UnityCommandGate.TryBegin(kind, opId, OperationStatus.Interrupted, out _));
        typeof(UnityCommandGate).GetField("s_Snapshot", BindingFlags.NonPublic | BindingFlags.Static)!.SetValue(null, null);

        UnityCommandGate.InitializeMainThread();

        Assert.NotNull(published);
        using var document = System.Text.Json.JsonDocument.Parse(published);
        Assert.Equal(opId, document.RootElement.GetProperty("operationId").GetString());
        Assert.True(document.RootElement.GetProperty("interrupted").GetBoolean());
        Assert.False(document.RootElement.GetProperty("success").GetBoolean());
        Assert.Null(UnityCommandGate.ReadSnapshot());
    }

    [Fact]
    public void RecoverTestRun_StaysSubscribedWhileActiveAndPublishesInterruptionWhenRunnerStopsWithoutCallback()
    {
        string? published = null;
        UnityCommandGate.WriteAtomicHook = (_, json, _) => published = json;
        Assert.Equal(BeginGateResult.Started, UnityCommandGate.TryBegin(OperationKinds.Test, "dropped-callback-run", OperationStatus.Running, out _));

        TestRunnerApi.Active = false;
        UnityCommandGate.InitializeMainThread();
        Assert.Null(published);

        TestRunnerApi.Active = true;
        EditorApplication.Tick();
        EditorApplication.Tick();
        Assert.Null(published);
        Assert.True(UnityCommandGate.IsOwnedBy("dropped-callback-run", OperationKinds.Test));

        TestRunnerApi.Active = false;
        EditorApplication.Tick();
        Assert.NotNull(published);
        Assert.Contains("Interrupted", published);
        Assert.Null(UnityCommandGate.ReadSnapshot());
    }

    [Fact]
    public void CancelOperationHandler_EvalOwnedInGateBeforeEngineRegistration_ReturnsCancelling()
    {
        Assert.Equal(BeginGateResult.Started, UnityCommandGate.TryBegin(OperationKinds.Eval, "eval-pre-exec", OperationStatus.Compiling, out _));
        using var stream = new MemoryStream();
        using var writer = new StreamWriter(stream) { AutoFlush = true };

        new CancelOperationHandler().Handle("eval-pre-exec", writer);

        string response = System.Text.Encoding.UTF8.GetString(stream.ToArray()).Trim();
        Assert.Equal("CANCELLING", response);
        Assert.True(UnityCommandGate.IsCancellationRequested("eval-pre-exec"));
    }

    private sealed class StubTestResultAdaptor : UnityEditor.TestTools.TestRunner.Api.ITestResultAdaptor
    {
        public UnityEditor.TestTools.TestRunner.Api.ITestAdaptor? Test => null;
        public string Name { get; set; } = "";
        public string FullName { get; set; } = "";
        public string ResultState { get; set; } = "";
        public UnityEditor.TestTools.TestRunner.Api.TestStatus TestStatus { get; set; }
        public double Duration { get; set; } = 0.01;
        public string Message { get; set; } = "";
        public string StackTrace { get; set; } = "";
        public string Output { get; set; } = "";
        public int FailCount { get; set; }
        public int PassCount { get; set; }
        public int SkipCount { get; set; }
        public bool HasChildren => Children != null && Children.Any();
        public IEnumerable<UnityEditor.TestTools.TestRunner.Api.ITestResultAdaptor>? Children { get; set; }
    }

    private sealed class StubTestAdaptor : UnityEditor.TestTools.TestRunner.Api.ITestAdaptor
    {
        public string Name { get; set; } = "Suite";
        public string FullName { get; set; } = "Suite";
        public int TestCaseCount { get; set; }
        public bool HasChildren { get; set; } = true;
    }

    private static void PrepareCoverageForRun(string runId)
    {
        UnityEditor.EditorApplication.isCompiling = false;
        UnityEditor.EditorApplication.isUpdating = false;
        UnityLeanMcpCompilationTracker.IsCompiling = false;
        UnityLeanMcpCompilationTracker.IsUpdating = false;
        UnityLeanMcpCompilationTracker.RefreshRequired = false;
        UnityLeanMcpCompilationTracker.RefreshPending = false;
        UnityLeanMcpCompilationTracker.AwaitingCompilationStart = false;
        UnityLeanMcpCompilationTracker.CompilationInProgress = false;
        UnityLeanMcpCompilationTracker.ScriptCompilationFailed = false;
        CoverageLifecycleManager.ObserveCompilationStarted();
        CoverageLifecycleManager.ObserveCompilationFinished();
        for (int i = 0; i < 5; i++)
            Assert.Equal(i == 4, CoverageLifecycleManager.AdvanceCoverageLifecycle(runId, restoration: false));
        Assert.True(CoverageLifecycleManager.CoverageBaselineDiskInputsMatch(runId));
        Assert.True(CoverageLifecycleManager.EstablishCoverageBaseline(runId));

        if (CoverageLifecycleManager.GetCoverageAttemptPhase(runId) == "enabling")
        {
            CoverageLifecycleManager.ObserveCompilationStarted();
            CoverageLifecycleManager.ObserveCompilationFinished();
            for (int i = 0; i < 5; i++)
                Assert.Equal(i == 4, CoverageLifecycleManager.AdvanceCoverageLifecycle(runId, restoration: false));
            Assert.True(CoverageLifecycleManager.CoverageInputsMatchAttempt(runId));
            CoverageLifecycleManager.MarkCoverageInstrumentationSettled(runId);
        }
        Assert.Equal("preparing", CoverageLifecycleManager.GetCoverageAttemptPhase(runId));
    }

    [Theory]
    [InlineData("eval", true, false, false)]
    [InlineData("eval", false, true, false)]
    [InlineData("eval", false, false, true)]
    [InlineData("test", true, false, false)]
    [InlineData("test", false, true, false)]
    [InlineData("test", false, false, true)]
    public void TryPreflightWorkerCommand_SameIdRetry_SkipsCompilationSettledCheck(
        string kind,
        bool isCompiling,
        bool refreshPending,
        bool refreshRequired)
    {
        const string opId = "active-op";
        Assert.Equal(BeginGateResult.Started, UnityCommandGate.TryBegin(kind, opId, OperationStatus.Executing, out _));
        UnityLeanMcpCompilationTracker.IsCompiling = isCompiling;
        UnityLeanMcpCompilationTracker.RefreshPending = refreshPending;
        UnityLeanMcpCompilationTracker.RefreshRequired = refreshRequired;
        UnityLeanMcpServer.IsPlayModeActive = false;

        ICommandHandler handler = kind == OperationKinds.Eval ? new EvalHandler() : new RunTestsHandler();
        string payload = kind == OperationKinds.Eval ? $"{opId} return 1;" : $"{opId} {{\"mode\":\"editmode\"}}";

        using var retryStream = new MemoryStream();
        using var retryWriter = new StreamWriter(retryStream) { AutoFlush = true };
        Assert.True(CommandHelper.TryPreflightWorkerCommand(handler, payload, kind, isExitHandler: false, retryWriter));
        Assert.Equal(string.Empty, System.Text.Encoding.UTF8.GetString(retryStream.ToArray()));

        string foreignPayload = kind == OperationKinds.Eval ? "foreign-op return 1;" : "foreign-op {\"mode\":\"editmode\"}";
        using var foreignStream = new MemoryStream();
        using var foreignWriter = new StreamWriter(foreignStream) { AutoFlush = true };
        Assert.False(CommandHelper.TryPreflightWorkerCommand(handler, foreignPayload, kind, isExitHandler: false, foreignWriter));
        Assert.Equal($"BUSY {kind} {opId}", System.Text.Encoding.UTF8.GetString(foreignStream.ToArray()).Trim());

        UnityCommandGate.ForceReset();
        using var idleCompileStream = new MemoryStream();
        using var idleCompileWriter = new StreamWriter(idleCompileStream) { AutoFlush = true };
        Assert.False(CommandHelper.TryPreflightWorkerCommand(handler, payload, kind, isExitHandler: false, idleCompileWriter));
        Assert.Equal("BUSY compile", System.Text.Encoding.UTF8.GetString(idleCompileStream.ToArray()).Trim());
    }

    [Theory]
    [InlineData(true, false, false, false)]
    [InlineData(false, true, false, false)]
    [InlineData(false, false, true, false)]
    [InlineData(false, false, false, true)]
    public void EvalHandler_SameIdRetryDuringCompilationOrFailedState_ReturnsRunning(
        bool isCompiling,
        bool refreshPending,
        bool refreshRequired,
        bool scriptCompilationFailed)
    {
        const string opId = "eval-retry";
        Assert.Equal(BeginGateResult.Started, UnityCommandGate.TryBegin(OperationKinds.Eval, opId, OperationStatus.Executing, out _));
        UnityLeanMcpCompilationTracker.IsCompiling = isCompiling;
        UnityLeanMcpCompilationTracker.RefreshPending = refreshPending;
        UnityLeanMcpCompilationTracker.RefreshRequired = refreshRequired;
        UnityLeanMcpCompilationTracker.ScriptCompilationFailed = scriptCompilationFailed;
        UnityLeanMcpServer.IsPlayModeActive = false;

        using var stream = new MemoryStream();
        using var writer = new StreamWriter(stream) { AutoFlush = true };
        new EvalHandler().Handle($"{opId} return 1;", writer);

        Assert.Equal("RUNNING", System.Text.Encoding.UTF8.GetString(stream.ToArray()).Trim());
    }

    [Theory]
    [InlineData(true, false, false, false)]
    [InlineData(false, true, false, false)]
    [InlineData(false, false, true, false)]
    [InlineData(false, false, false, true)]
    public void RunTestsHandler_SameIdRetryDuringCompilationOrFailedState_ReturnsRunning(
        bool isCompiling,
        bool refreshPending,
        bool refreshRequired,
        bool scriptCompilationFailed)
    {
        const string opId = "test-retry";
        Assert.Equal(BeginGateResult.Started, UnityCommandGate.TryBegin(OperationKinds.Test, opId, OperationStatus.Running, out _));
        UnityLeanMcpCompilationTracker.IsCompiling = isCompiling;
        UnityLeanMcpCompilationTracker.RefreshPending = refreshPending;
        UnityLeanMcpCompilationTracker.RefreshRequired = refreshRequired;
        UnityLeanMcpCompilationTracker.ScriptCompilationFailed = scriptCompilationFailed;

        using var stream = new MemoryStream();
        using var writer = new StreamWriter(stream) { AutoFlush = true };
        new RunTestsHandler().Handle($"{opId} {{\"mode\":\"editmode\"}}", writer);

        Assert.Equal("RUNNING", System.Text.Encoding.UTF8.GetString(stream.ToArray()).Trim());
    }

    [Fact]
    public void EnablingPhase_SettlesViaFallbackWhenUnitySkipsCompilation()
    {
        const string runId = "coverage-enable-noop";
        int compilationRequests = 0;
        UnityEngine.TestTools.Coverage.enabled = false;
        UnityEditor.EditorApplication.isCompiling = false;
        UnityEditor.EditorApplication.isUpdating = false;
        UnityLeanMcpCompilationTracker.IsCompiling = false;
        UnityLeanMcpCompilationTracker.IsUpdating = false;
        UnityLeanMcpCompilationTracker.RefreshRequired = false;
        UnityLeanMcpCompilationTracker.RefreshPending = false;
        UnityLeanMcpCompilationTracker.AwaitingCompilationStart = false;
        UnityLeanMcpCompilationTracker.CompilationInProgress = false;
        UnityLeanMcpCompilationTracker.ScriptCompilationFailed = false;
        UnityEditor.Compilation.CompilationPipeline.RequestScriptCompilationAction = () => compilationRequests++;

        CoverageLifecycleManager.BeginCoverageAttempt(runId);
        Assert.Equal(1, compilationRequests);

        CoverageLifecycleManager.ObserveCompilationStarted();
        CoverageLifecycleManager.ObserveCompilationFinished();
        for (int i = 0; i < 5; i++)
            Assert.Equal(i == 4, CoverageLifecycleManager.AdvanceCoverageLifecycle(runId, restoration: false));
        Assert.True(CoverageLifecycleManager.EstablishCoverageBaseline(runId));
        Assert.Equal("enabling", CoverageLifecycleManager.GetCoverageAttemptPhase(runId));
        Assert.True(UnityEngine.TestTools.Coverage.enabled);

        // 1 tick to issue enable compilation request + FallbackTriggerUpdates ticks no-op fallback (settles immediately).
        int totalTicks = 1 + CoverageLifecycleManager.FallbackTriggerUpdates;
        SessionState.SetStringCount = 0;
        for (int i = 0; i < totalTicks; i++)
            Assert.Equal(i == totalTicks - 1, CoverageLifecycleManager.AdvanceCoverageLifecycle(runId, restoration: false));

        // 1 write when enableRequestIssued flips true + 1 write when fallback marks enableCompilationFinished.
        Assert.Equal(2, SessionState.SetStringCount);
        Assert.Equal(2, compilationRequests);
        Assert.Equal("enabling", CoverageLifecycleManager.GetCoverageAttemptPhase(runId));
        CoverageLifecycleManager.MarkCoverageInstrumentationSettled(runId);
        Assert.Equal("preparing", CoverageLifecycleManager.GetCoverageAttemptPhase(runId));
    }

    [Fact]
    public void BaselinePhase_NoOpFallback_SettlesInFallbackWindowWithoutPerTickSessionStateWrites()
    {
        const string runId = "coverage-baseline-noop";
        UnityEngine.TestTools.Coverage.enabled = false;
        UnityEditor.EditorApplication.isCompiling = false;
        UnityEditor.EditorApplication.isUpdating = false;
        UnityLeanMcpCompilationTracker.IsCompiling = false;
        UnityLeanMcpCompilationTracker.IsUpdating = false;
        UnityLeanMcpCompilationTracker.RefreshRequired = false;
        UnityLeanMcpCompilationTracker.RefreshPending = false;
        UnityLeanMcpCompilationTracker.AwaitingCompilationStart = false;
        UnityLeanMcpCompilationTracker.CompilationInProgress = false;
        UnityLeanMcpCompilationTracker.ScriptCompilationFailed = false;

        CoverageLifecycleManager.BeginCoverageAttempt(runId);
        SessionState.SetStringCount = 0;

        for (int i = 0; i < CoverageLifecycleManager.FallbackTriggerUpdates; i++)
        {
            bool settled = CoverageLifecycleManager.AdvanceCoverageLifecycle(runId, restoration: false);
            bool isFinalTick = i == CoverageLifecycleManager.FallbackTriggerUpdates - 1;
            Assert.Equal(isFinalTick, settled);
            Assert.Equal(isFinalTick ? 1 : 0, SessionState.SetStringCount);
        }

        Assert.True(CoverageLifecycleManager.EstablishCoverageBaseline(runId));
    }

    [Fact]
    public void BaselinePhase_DeferredCompileBeforeFallback_ResetsIdleCounterAndWaitsForRealCompletion()
    {
        const string runId = "coverage-deferred-compile";
        UnityEngine.TestTools.Coverage.enabled = false;
        UnityEditor.EditorApplication.isCompiling = false;
        UnityEditor.EditorApplication.isUpdating = false;
        UnityLeanMcpCompilationTracker.IsCompiling = false;
        UnityLeanMcpCompilationTracker.IsUpdating = false;
        UnityLeanMcpCompilationTracker.RefreshRequired = false;
        UnityLeanMcpCompilationTracker.RefreshPending = false;
        UnityLeanMcpCompilationTracker.AwaitingCompilationStart = false;
        UnityLeanMcpCompilationTracker.CompilationInProgress = false;
        UnityLeanMcpCompilationTracker.ScriptCompilationFailed = false;

        CoverageLifecycleManager.BeginCoverageAttempt(runId);
        SessionState.SetStringCount = 0;

        // Advance right up to the tick before fallback would trigger.
        for (int i = 0; i < CoverageLifecycleManager.FallbackTriggerUpdates - 1; i++)
            Assert.False(CoverageLifecycleManager.AdvanceCoverageLifecycle(runId, restoration: false));
        Assert.Equal(0, SessionState.SetStringCount);

        // Unity starts a deferred compile before fallback triggers.
        UnityEditor.EditorApplication.isCompiling = true;
        for (int i = 0; i < 10; i++)
            Assert.False(CoverageLifecycleManager.AdvanceCoverageLifecycle(runId, restoration: false));
        Assert.Equal(0, SessionState.SetStringCount);

        CoverageLifecycleManager.ObserveCompilationStarted();
        UnityEditor.EditorApplication.isCompiling = false;

        // Fallback must not trigger once compilation has started, even across many idle ticks.
        for (int i = 0; i < CoverageLifecycleManager.FallbackTriggerUpdates + 5; i++)
            Assert.False(CoverageLifecycleManager.AdvanceCoverageLifecycle(runId, restoration: false));

        CoverageLifecycleManager.ObserveCompilationFinished();
        SessionState.SetStringCount = 0;

        // Must still wait the full IdleSettleUpdates after compilation finishes, with zero SessionState writes.
        for (int i = 0; i < CoverageLifecycleManager.IdleSettleUpdates; i++)
            Assert.Equal(i == CoverageLifecycleManager.IdleSettleUpdates - 1,
                CoverageLifecycleManager.AdvanceCoverageLifecycle(runId, restoration: false));
        Assert.Equal(0, SessionState.SetStringCount);
    }

    [Fact]
    public void RunTestsHandler_SynchronousEditModeCompletion_ClearsJobGuidAndDoesNotBlockNextRunCancellation()
    {
        TestRunnerApi.ActiveStateKnown = true;
        TestRunnerApi.Active = false;
        UnityLeanMcpCompilationTracker.IsCompiling = false;
        UnityLeanMcpCompilationTracker.IsUpdating = false;
        UnityLeanMcpCompilationTracker.RefreshRequired = false;
        UnityLeanMcpCompilationTracker.RefreshPending = false;
        UnityLeanMcpCompilationTracker.AwaitingCompilationStart = false;
        UnityLeanMcpCompilationTracker.CompilationInProgress = false;
        UnityLeanMcpCompilationTracker.ScriptCompilationFailed = false;
        UnityEditor.EditorApplication.isCompiling = false;
        UnityEditor.EditorApplication.isUpdating = false;

        var cancelledJobGuids = new List<string>();
        UnityEditor.TestTools.TestRunner.Api.TestRunnerApi.OnCancelTestRun = guid => cancelledJobGuids.Add(guid);
        UnityEditor.TestTools.TestRunner.Api.TestRunnerApi.OnExecuteWithGuid = _ =>
        {
            UnityEditor.TestTools.TestRunner.Api.TestRunnerApi.LastRegisteredCallbacks!.RunFinished(
                new StubTestResultAdaptor
                {
                    ResultState = "Passed",
                    PassCount = 1
                });
            return "sync-job-guid-1";
        };

        using (var response1 = new MemoryStream())
        using (var writer1 = new StreamWriter(response1) { AutoFlush = true })
        {
            new RunTestsHandler().Handle("sync-run-1 {\"mode\":\"editmode\"}", writer1);
            Assert.Equal("RUNNING", System.Text.Encoding.UTF8.GetString(response1.ToArray()).Trim());
        }

        Assert.Null(RunTestsHandler.s_CurrentTestJobGuid);
        Assert.False(UnityCommandGate.IsOwnedBy("sync-run-1", OperationKinds.Test));
        Assert.True(File.Exists(UnityLeanMcpPaths.GetTestResultsFile("sync-run-1")));

        UnityEditor.TestTools.TestRunner.Api.TestRunnerApi.OnExecuteWithGuid = _ =>
        {
            TestRunnerApi.Active = true;
            Assert.Equal(OperationCancelResult.Cancelling, RunTestsHandler.CancelActiveTestRun("async-run-2"));
            UnityLeanMcpDispatcher.Update();
            Assert.Empty(cancelledJobGuids);
            return "async-job-guid-2";
        };

        using (var response2 = new MemoryStream())
        using (var writer2 = new StreamWriter(response2) { AutoFlush = true })
        {
            new RunTestsHandler().Handle("async-run-2 {\"mode\":\"editmode\"}", writer2);
            Assert.Equal("RUNNING", System.Text.Encoding.UTF8.GetString(response2.ToArray()).Trim());
        }

        Assert.Equal("async-job-guid-2", RunTestsHandler.s_CurrentTestJobGuid);
        Assert.Equal(new[] { "async-job-guid-2" }, cancelledJobGuids);

        RunTestsHandler.CleanupTestRun("async-run-2");
        Assert.Null(RunTestsHandler.s_CurrentTestJobGuid);
    }

    public void Dispose()
    {
        UnityCommandGate.ForceReset();
        UnityCommandGate.RetryThrottleMs = 100;
        SessionState.EraseString("UnityLeanMcp_PendingResult");
        SessionState.EraseString("UnityLeanMcp_RefreshDiagnostics");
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
        UnityEngine.TestTools.Coverage.GetSequencePointsForFunc = null;
        UnityEditor.Compilation.CompilationPipeline.GetAssembliesFunc = null;
        UnityEditor.Compilation.CompilationPipeline.GetPrecompiledAssemblyPathsFunc = null;
        UnityEditor.Compilation.CompilationPipeline.RequestScriptCompilationAction = null;
        UnityEditor.AssetDatabase.RefreshFunc = null;
        UnityEditor.PackageManager.PackageInfo.GetAllRegisteredPackagesFunc = null;
        CancelOperationHandler.CancelRouteHook = null;
        UnityCommandGate.WriteAtomicHook = null;
        UnityLeanMcpDispatcher.Clear();
        UnityLeanMcpServer.IsPlayModeActive = false;
        UnityLeanMcpServer.IsPlayModeChanging = false;
        UnityLeanMcpCompilationTracker.IsCompiling = false;
        UnityLeanMcpCompilationTracker.IsUpdating = false;
        UnityLeanMcpCompilationTracker.ScriptCompilationFailed = false;
        UnityLeanMcpCompilationTracker.RefreshRequired = true;
        UnityLeanMcpCompilationTracker.RefreshPending = false;
        UnityLeanMcpCompilationTracker.AwaitingCompilationStart = false;
        UnityLeanMcpCompilationTracker.ClearCapturedDiagnostics();
        UnityLeanMcpPaths.ProjectRoot = _previousProjectRoot;
        Directory.Delete(_root, true);
    }
}
