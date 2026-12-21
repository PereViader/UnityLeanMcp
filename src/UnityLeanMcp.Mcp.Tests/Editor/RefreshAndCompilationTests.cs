using System;
using System.IO;
using System.Text;
using UnityEngine;
using Xunit;

namespace UnityLeanMcp.Mcp.Tests
{
    [Trait("Category", "Unit")]
    [Collection("CommandGate")]
    public class RefreshAndCompilationTests
    {
        [Fact]
        public void AssemblyDiagnosticsSurviveReloadAndNoOpRefreshUntilReplacedPerAssembly()
        {
            const string key = UnityLeanMcpCompilationTracker.AssemblyDiagnosticsKey;
            string previous = UnityEditor.SessionState.GetString(key, "")!;
            var callback = typeof(UnityLeanMcpCompilationTracker).GetMethod("OnAssemblyCompilationFinished",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
            var diagnostics = (System.Collections.IDictionary)typeof(UnityLeanMcpCompilationTracker).GetField("s_AssemblyDiagnostics",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.GetValue(null)!;
            var previousMap = new Dictionary<string, List<string>>((Dictionary<string, List<string>>)diagnostics);
            UnityCommandGate.ForceReset();
            RefreshErrorLogCapture.Clear();
            try
            {
                diagnostics.Clear();
                foreach (string assembly in new[] { "Assembly-A", "Assembly-B" })
                    callback.Invoke(null, new object[] { assembly, new[] { new UnityEditor.Compilation.CompilerMessage
                    {
                        message = "CS1030: " + assembly,
                        file = "Assets/" + assembly + ".cs", line = 1, column = 1,
                        type = UnityEditor.Compilation.CompilerMessageType.Warning
                    } } });

                diagnostics.Clear(); // Domain reload discards managed dictionaries.
                UnityLeanMcpCompilationTracker.RestoreAssemblyDiagnostics();
                UnityLeanMcpCompilationTracker.ClearCapturedDiagnostics(); // No-op refresh has no compiler callbacks.
                var restored = UnityLeanMcpCompilationTracker.WriteActiveErrorsToFile();
                Assert.Contains(restored, d => d.Contains("warning CS1030: Assembly-A"));
                Assert.Contains(restored, d => d.Contains("warning CS1030: Assembly-B"));

                callback.Invoke(null, new object[] { "Assembly-A", Array.Empty<UnityEditor.Compilation.CompilerMessage>() });
                diagnostics.Clear();
                UnityLeanMcpCompilationTracker.RestoreAssemblyDiagnostics();
                restored = UnityLeanMcpCompilationTracker.WriteActiveErrorsToFile();
                Assert.DoesNotContain(restored, d => d.Contains("Assembly-A"));
                Assert.Contains(restored, d => d.Contains("Assembly-B"));

                callback.Invoke(null, new object[] { "Assembly-B", Array.Empty<UnityEditor.Compilation.CompilerMessage>() });
                diagnostics.Clear();
                UnityLeanMcpCompilationTracker.RestoreAssemblyDiagnostics();
                Assert.Empty(UnityLeanMcpCompilationTracker.WriteActiveErrorsToFile());
            }
            finally
            {
                UnityEditor.SessionState.SetString(key, previous);
                diagnostics.Clear();
                foreach (var entry in previousMap) diagnostics.Add(entry.Key, entry.Value);
            }
        }

        [Fact]
        public void AssemblyErrorDiagnostics_PrunedOnCacheHitCompilationPassAndDomainReloadWhenCompilationSucceeded()
        {
            const string key = UnityLeanMcpCompilationTracker.AssemblyDiagnosticsKey;
            string previous = UnityEditor.SessionState.GetString(key, "")!;
            var onAssemblyFinished = typeof(UnityLeanMcpCompilationTracker).GetMethod("OnAssemblyCompilationFinished",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
            var onCompilationStarted = typeof(UnityLeanMcpCompilationTracker).GetMethod("OnCompilationStarted",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
            var onCompilationFinished = typeof(UnityLeanMcpCompilationTracker).GetMethod("OnCompilationFinished",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
            var diagnostics = (System.Collections.IDictionary)typeof(UnityLeanMcpCompilationTracker).GetField("s_AssemblyDiagnostics",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.GetValue(null)!;
            var previousMap = new Dictionary<string, List<string>>((Dictionary<string, List<string>>)diagnostics);
            UnityCommandGate.ForceReset();
            RefreshErrorLogCapture.Clear();
            try
            {
                diagnostics.Clear();
                UnityEditor.EditorUtility.scriptCompilationFailed = true;

                // Assembly-Warning compiled with a warning; Assembly-Broken1 and Assembly-Broken2 failed with errors.
                onAssemblyFinished.Invoke(null, new object[] { "Assembly-Warning", new[] { new UnityEditor.Compilation.CompilerMessage
                {
                    message = "CS0219: unused variable",
                    file = "Assets/Warning.cs", line = 10, column = 5,
                    type = UnityEditor.Compilation.CompilerMessageType.Warning
                } } });
                onAssemblyFinished.Invoke(null, new object[] { "Assembly-Broken1", new[] { new UnityEditor.Compilation.CompilerMessage
                {
                    message = "CS1002: ; expected",
                    file = "Assets/Broken1.cs", line = 4, column = 12,
                    type = UnityEditor.Compilation.CompilerMessageType.Error
                } } });
                onAssemblyFinished.Invoke(null, new object[] { "Assembly-Broken2", new[] { new UnityEditor.Compilation.CompilerMessage
                {
                    message = "CS0103: The name 'foo' does not exist",
                    file = "Assets/Broken2.cs", line = 8, column = 9,
                    type = UnityEditor.Compilation.CompilerMessageType.Error
                } } });

                // 1. Partial fix where Assembly-Broken1 is fixed and compiled with no errors,
                // while Assembly-Broken2 still fails in the compilation pass.
                onCompilationStarted.Invoke(null, new object?[] { null });
                onAssemblyFinished.Invoke(null, new object[] { "Assembly-Broken1", Array.Empty<UnityEditor.Compilation.CompilerMessage>() });
                onAssemblyFinished.Invoke(null, new object[] { "Assembly-Broken2", new[] { new UnityEditor.Compilation.CompilerMessage
                {
                    message = "CS0103: The name 'foo' does not exist",
                    file = "Assets/Broken2.cs", line = 8, column = 9,
                    type = UnityEditor.Compilation.CompilerMessageType.Error
                } } });
                onCompilationFinished.Invoke(null, new object?[] { null });

                var afterPartialFix = UnityLeanMcpCompilationTracker.WriteActiveErrorsToFile();
                Assert.DoesNotContain(afterPartialFix, d => d.Contains("Broken1.cs"));
                Assert.Contains(afterPartialFix, d => d.Contains("Assets/Broken2.cs(8,9): error CS0103"));
                Assert.Contains(afterPartialFix, d => d.Contains("Assets/Warning.cs(10,5): warning CS0219"));

                // 2. Remaining error in Assembly-Broken2 is fixed on Unity side via cache hit (0 items updated -> no OnAssemblyCompilationFinished)
                // followed by domain reload where scriptCompilationFailed is false.
                UnityEditor.EditorUtility.scriptCompilationFailed = false;
                UnityEditor.EditorApplication.isCompiling = false;
                diagnostics.Clear();
                UnityLeanMcpCompilationTracker.RestoreAssemblyDiagnostics();

                var afterFullFixReload = UnityLeanMcpCompilationTracker.WriteActiveErrorsToFile();
                Assert.DoesNotContain(afterFullFixReload, d => d.Contains("Broken2.cs"));
                Assert.Contains(afterFullFixReload, d => d.Contains("Assets/Warning.cs(10,5): warning CS0219"));
                Assert.DoesNotContain("Broken2.cs", UnityEditor.SessionState.GetString(key, "")!);
            }
            finally
            {
                UnityEditor.EditorUtility.scriptCompilationFailed = false;
                UnityEditor.EditorApplication.isCompiling = false;
                UnityLeanMcpCompilationTracker.IsCompiling = false;
                UnityLeanMcpCompilationTracker.ScriptCompilationFailed = false;
                UnityLeanMcpCompilationTracker.CompilationFinished = false;
                UnityEditor.SessionState.SetString(key, previous);
                diagnostics.Clear();
                foreach (var entry in previousMap) diagnostics.Add(entry.Key, entry.Value);
            }
        }

        [Fact]
        public void ObserveOperationUntilSettled_AfterErrorsResolvedInUnity_DoesNotReturnStaleCompilerOrScopedDiagnostics()
        {
            const string key = UnityLeanMcpCompilationTracker.AssemblyDiagnosticsKey;
            string previous = UnityEditor.SessionState.GetString(key, "")!;
            var onAssemblyFinished = typeof(UnityLeanMcpCompilationTracker).GetMethod("OnAssemblyCompilationFinished",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
            var diagnostics = (System.Collections.IDictionary)typeof(UnityLeanMcpCompilationTracker).GetField("s_AssemblyDiagnostics",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.GetValue(null)!;
            var previousMap = new Dictionary<string, List<string>>((Dictionary<string, List<string>>)diagnostics);
            UnityCommandGate.ForceReset();
            RefreshErrorLogCapture.Clear();
            try
            {
                diagnostics.Clear();

                // First refresh fails with a C# compile error and a scoped log error.
                UnityEditor.EditorUtility.scriptCompilationFailed = true;
                UnityLeanMcpCompilationTracker.ScriptCompilationFailed = true;
                Assert.Equal(BeginGateResult.Started, UnityCommandGate.TryBegin(OperationKinds.Refresh, "refresh-fail-1", OperationStatus.Refreshing, out _));
                RefreshErrorLogCapture.StartCapture("refresh-fail-1");
                RefreshErrorLogCapture.RecordError("Shader error in 'Custom/Broken': syntax error at Assets/Broken.shader(3)", "", LogType.Error);
                onAssemblyFinished.Invoke(null, new object[] { "Assembly-CSharp", new[] { new UnityEditor.Compilation.CompilerMessage
                {
                    message = "CS1002: ; expected",
                    file = "Assets/BrokenScript.cs", line = 12, column = 1,
                    type = UnityEditor.Compilation.CompilerMessageType.Error
                } } });

                for (int i = 0; i < 5; i++)
                {
                    UnityLeanMcpCompilationTracker.ObserveOperationUntilSettled();
                }

                string failResultFile = UnityLeanMcpPaths.GetRefreshResultFile("refresh-fail-1");
                Assert.True(File.Exists(failResultFile));
                var failResult = JsonUtility.FromJson<UnityLeanMcp.UnityRefreshResult>(File.ReadAllText(failResultFile))!;
                Assert.False(failResult.success);
                Assert.Contains("Assets/BrokenScript.cs(12,1): error CS1002", failResult.message);
                Assert.Contains("Assets/Broken.shader(3): error", failResult.message);
                File.Delete(failResultFile);

                // User fixes all issues on the Unity side; Unity finishes compiling via cache hit (no OnAssemblyCompilationFinished).
                UnityEditor.EditorUtility.scriptCompilationFailed = false;
                UnityLeanMcpCompilationTracker.ScriptCompilationFailed = false;

                // Subsequent unity_refresh runs and settles.
                Assert.Equal(BeginGateResult.Started, UnityCommandGate.TryBegin(OperationKinds.Refresh, "refresh-clean-2", OperationStatus.Refreshing, out _));
                RefreshErrorLogCapture.StartCapture("refresh-clean-2");
                for (int i = 0; i < 5; i++)
                {
                    UnityLeanMcpCompilationTracker.ObserveOperationUntilSettled();
                }

                string cleanResultFile = UnityLeanMcpPaths.GetRefreshResultFile("refresh-clean-2");
                Assert.True(File.Exists(cleanResultFile));
                var cleanResult = JsonUtility.FromJson<UnityLeanMcp.UnityRefreshResult>(File.ReadAllText(cleanResultFile))!;
                Assert.True(cleanResult.success);
                Assert.Equal("", cleanResult.message);
                Assert.False(UnityLeanMcpCompilationTracker.RefreshRequired);
                Assert.False(File.Exists(UnityLeanMcpPaths.DiagnosticsFile));
                File.Delete(cleanResultFile);
            }
            finally
            {
                UnityEditor.EditorUtility.scriptCompilationFailed = false;
                UnityLeanMcpCompilationTracker.ScriptCompilationFailed = false;
                UnityLeanMcpCompilationTracker.RefreshRequired = true;
                RefreshErrorLogCapture.Clear();
                UnityCommandGate.ForceReset();
                UnityEditor.SessionState.SetString(key, previous);
                diagnostics.Clear();
                foreach (var entry in previousMap) diagnostics.Add(entry.Key, entry.Value);
            }
        }

        [Fact]
        public void RefreshErrorLogCapture_StartAndStopCapture_CapturesOnlyErrorsAndExceptions()
        {
            UnityCommandGate.ForceReset();
            Assert.Equal(BeginGateResult.Started, UnityCommandGate.TryBegin(OperationKinds.Refresh, "op-capture-test", OperationStatus.Refreshing, out _));
            RefreshErrorLogCapture.Clear("op-flood");

            using (var capture = RefreshErrorLogCapture.StartCapture("op-capture-test"))
            {
                // Internal logs should be ignored
                RefreshErrorLogCapture.RecordError("UnityLeanMcp: internal harness log", "", LogType.Error);

                // Non-error logs should be ignored
                RefreshErrorLogCapture.RecordError("Normal log message", "", LogType.Log);
                RefreshErrorLogCapture.RecordError("Warning log message", "", LogType.Warning);

                // Error, Exception, Assert should be captured
                RefreshErrorLogCapture.RecordError("Shader error in 'Custom/Shader': syntax error at Assets/Shaders/Test.shader(10)", "", LogType.Error);
                RefreshErrorLogCapture.RecordError("Exception: NullReferenceException", "in Assets/Scripts/Test.cs:line 42", LogType.Exception);
                RefreshErrorLogCapture.RecordError("Assertion failed: value > 0", "in Assets/Scripts/Test.cs:line 88", LogType.Assert);

                var captured = RefreshErrorLogCapture.GetCapturedErrors("op-capture-test");
                Assert.Equal(3, captured.Count);
                Assert.Contains(captured, d => d.Contains("Assets/Shaders/Test.shader(10)"));
                Assert.Contains(captured, d => d.Contains("Assets/Scripts/Test.cs(42)"));
                Assert.Contains(captured, d => d.Contains("Assets/Scripts/Test.cs(88)"));
            }

            UnityCommandGate.ForceReset();
        }

        [Fact]
        public void RefreshErrorLogCapture_DefersPersistenceOffMainThread_AndFlushesOnTrackerTick()
        {
            const string sessionKey = "UnityLeanMcp_RefreshDiagnostics";
            string previousSession = UnityEditor.SessionState.GetString(sessionKey, "")!;
            bool previousRefreshPending = UnityLeanMcpCompilationTracker.RefreshPending;
            UnityCommandGate.ForceReset();
            RefreshErrorLogCapture.ResetForTesting();
            UnityEditor.SessionState.EraseString(sessionKey);

            try
            {
                UnityLeanMcpCompilationTracker.RefreshPending = true;
                Assert.Equal(BeginGateResult.Started, UnityCommandGate.TryBegin(OperationKinds.Refresh, "op-deferred-persist", OperationStatus.Refreshing, out _));

                // Before InitializeMainThread (s_MainThreadId == 0), RecordError must capture in memory without touching SessionState.
                int setBeforeInit = UnityEditor.SessionState.SetStringCount;
                RefreshErrorLogCapture.RecordError("Shader error in 'Custom/A': syntax error at Assets/Shaders/A.shader(1)", "", LogType.Error);
                Assert.Equal(setBeforeInit, UnityEditor.SessionState.SetStringCount);
                Assert.Equal("", UnityEditor.SessionState.GetString(sessionKey, ""));
                Assert.Contains(RefreshErrorLogCapture.GetCapturedErrors("op-deferred-persist"), d => d.Contains("Assets/Shaders/A.shader(1)"));

                // InitializeMainThread establishes main-thread affinity and flushes pending diagnostics to SessionState.
                RefreshErrorLogCapture.InitializeMainThread();
                Assert.True(UnityEditor.SessionState.SetStringCount > setBeforeInit);
                string afterInit = UnityEditor.SessionState.GetString(sessionKey, "")!;
                Assert.Contains("Assets/Shaders/A.shader(1)", afterInit);

                // Background thread RecordError must not throw or call SessionState.SetString directly.
                int setBeforeWorker = UnityEditor.SessionState.SetStringCount;
                Exception? workerFailure = null;
                var worker = new System.Threading.Thread(() =>
                {
                    try
                    {
                        RefreshErrorLogCapture.RecordError("Shader error in 'Custom/B': syntax error at Assets/Shaders/B.shader(2)", "", LogType.Error);
                    }
                    catch (Exception ex)
                    {
                        workerFailure = ex;
                    }
                });
                worker.Start();
                worker.Join();

                Assert.Null(workerFailure);
                Assert.Equal(setBeforeWorker, UnityEditor.SessionState.SetStringCount);
                Assert.DoesNotContain("Assets/Shaders/B.shader(2)", UnityEditor.SessionState.GetString(sessionKey, "")!);

                // Main-thread tracker tick flushes background-captured diagnostics to SessionState.
                UnityLeanMcpCompilationTracker.ObserveOperationUntilSettled();
                Assert.True(UnityEditor.SessionState.SetStringCount > setBeforeWorker);
                string afterFlush = UnityEditor.SessionState.GetString(sessionKey, "")!;
                Assert.Contains("Assets/Shaders/A.shader(1)", afterFlush);
                Assert.Contains("Assets/Shaders/B.shader(2)", afterFlush);
            }
            finally
            {
                UnityLeanMcpCompilationTracker.RefreshPending = previousRefreshPending;
                RefreshErrorLogCapture.ResetForTesting();
                UnityCommandGate.ForceReset();
                if (string.IsNullOrEmpty(previousSession))
                {
                    UnityEditor.SessionState.EraseString(sessionKey);
                }
                else
                {
                    UnityEditor.SessionState.SetString(sessionKey, previousSession);
                }
            }
        }

        [Fact]
        public void RefreshErrorLogCapture_FormatDiagnostic_ExtractsFileAndStackTrace()
        {
            string formattedShader = RefreshErrorLogCapture.FormatDiagnostic(
                "Shader error in 'Hidden/Fx': failed at Assets/Shaders/Fx.shader(25,10)", "");
            Assert.Equal("Assets/Shaders/Fx.shader(25,10): error Shader error in 'Hidden/Fx': failed at Assets/Shaders/Fx.shader(25,10)", formattedShader);

            string formattedQuoted = RefreshErrorLogCapture.FormatDiagnostic(
                "Failed to import 'Assets/Textures/Sprite.png'. Corrupt header.", "");
            Assert.Equal("Assets/Textures/Sprite.png: error Failed to import 'Assets/Textures/Sprite.png'. Corrupt header.", formattedQuoted);

            string formattedStackTrace = RefreshErrorLogCapture.FormatDiagnostic(
                "NullReferenceException: Object reference not set",
                "  at Example.DoWork () [0x00000] in Assets/Scripts/Worker.cs:55\n");
            Assert.Equal("Assets/Scripts/Worker.cs(55): error NullReferenceException: Object reference not set", formattedStackTrace);
        }

        [Fact]
        public void PollRefreshHandler_WhenForeignOperationInGate_DoesNotLeakForeignOpId()
        {
            UnityCommandGate.ForceReset();
            Assert.Equal(BeginGateResult.Started, UnityCommandGate.TryBegin(OperationKinds.Test, "super-secret-test-id", OperationStatus.Running, out _));

            var handler = new PollRefreshHandler();

            // Bare poll
            using (var stream = new MemoryStream())
            using (var writer = new StreamWriter(stream) { AutoFlush = true })
            {
                handler.Handle("", writer);
                string response = Encoding.UTF8.GetString(stream.ToArray()).Trim();
                Assert.Equal("BUSY test", response);
                Assert.DoesNotContain("super-secret-test-id", response);
            }

            // Correlated poll for a different operationId
            using (var stream = new MemoryStream())
            using (var writer = new StreamWriter(stream) { AutoFlush = true })
            {
                handler.Handle("my-polled-refresh-op", writer);
                string response = Encoding.UTF8.GetString(stream.ToArray()).Trim();
                Assert.Equal("BUSY test", response);
                Assert.DoesNotContain("super-secret-test-id", response);
            }

            UnityCommandGate.ForceReset();
        }

        [Fact]
        public void PollRefreshHandler_WhenCorrelatedOpNotRunningAndNoResult_ReturnsIdle()
        {
            UnityCommandGate.ForceReset();
            var handler = new PollRefreshHandler();

            // Set global compiler flags to simulating Unity doing background work
            UnityLeanMcpCompilationTracker.IsCompiling = true;
            UnityLeanMcpCompilationTracker.ScriptCompilationFailed = true;

            try
            {
                using (var stream = new MemoryStream())
                using (var writer = new StreamWriter(stream) { AutoFlush = true })
                {
                    handler.Handle("op-never-started-12345", writer);
                    string response = Encoding.UTF8.GetString(stream.ToArray()).Trim();
                    Assert.Equal("IDLE", response);
                }
            }
            finally
            {
                UnityLeanMcpCompilationTracker.IsCompiling = false;
                UnityLeanMcpCompilationTracker.ScriptCompilationFailed = false;
            }
        }

        [Fact]
        public void PollRefreshHandler_WhenBuildFailedAndDiagnosticsFileMissing_ReturnsCompilationError()
        {
            UnityCommandGate.ForceReset();
            var handler = new PollRefreshHandler();

            string diagFile = UnityLeanMcpPaths.DiagnosticsFile;
            if (File.Exists(diagFile))
            {
                File.Delete(diagFile);
            }

            UnityLeanMcpCompilationTracker.ScriptCompilationFailed = true;
            try
            {
                using (var stream = new MemoryStream())
                using (var writer = new StreamWriter(stream) { AutoFlush = true })
                {
                    handler.Handle("", writer);
                    string response = Encoding.UTF8.GetString(stream.ToArray()).Trim();
                    // Must NOT return COMPILING indefinitely:
                    Assert.Equal("COMPILATION_ERROR", response);
                }
            }
            finally
            {
                UnityLeanMcpCompilationTracker.ScriptCompilationFailed = false;
            }
        }

        [Fact]
        public void CompilationTracker_StateLatching_TransitionsCleanly()
        {
            UnityLeanMcpCompilationTracker.AwaitingCompilationStart = false;
            Assert.False(UnityLeanMcpCompilationTracker.AwaitingCompilationStart);
            Assert.False(UnityLeanMcpCompilationTracker.CompilationInProgress);
            Assert.False(UnityLeanMcpCompilationTracker.CompilationFinished);

            // 1. Compilation requested
            UnityLeanMcpCompilationTracker.AwaitingCompilationStart = true;
            Assert.True(UnityLeanMcpCompilationTracker.AwaitingCompilationStart);
            Assert.False(UnityLeanMcpCompilationTracker.CompilationInProgress);
            Assert.False(UnityLeanMcpCompilationTracker.CompilationFinished);

            // 2. Compilation starts
            UnityLeanMcpCompilationTracker.CompilationInProgress = true;
            Assert.False(UnityLeanMcpCompilationTracker.AwaitingCompilationStart);
            Assert.True(UnityLeanMcpCompilationTracker.CompilationInProgress);
            Assert.False(UnityLeanMcpCompilationTracker.CompilationFinished);

            // 3. Compilation finishes
            UnityLeanMcpCompilationTracker.CompilationFinished = true;
            Assert.False(UnityLeanMcpCompilationTracker.AwaitingCompilationStart);
            Assert.False(UnityLeanMcpCompilationTracker.CompilationInProgress);
            Assert.True(UnityLeanMcpCompilationTracker.CompilationFinished);

            // Reset
            UnityLeanMcpCompilationTracker.CompilationFinished = false;
            Assert.False(UnityLeanMcpCompilationTracker.CompilationFinished);
        }

        [Fact]
        public void ConsoleLogCapture_CapturesAndPreservesStackTraceForErrorsAndExceptions()
        {
            using (var capture = new ConsoleLogCapture())
            {
                var method = typeof(ConsoleLogCapture).GetMethod("OnLogReceived",
                    System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
                Assert.NotNull(method);

                // Error with stack trace
                method.Invoke(capture, new object[] { "Error occurred", "  at Foo.Bar () in Assets/Foo.cs:12", LogType.Error });

                // Exception with stack trace
                method.Invoke(capture, new object[] { "Unhandled exception", "  at Baz.Qux () in Assets/Baz.cs:34", LogType.Exception });

                // Log without stack trace
                method.Invoke(capture, new object[] { "Standard log", "  at Normal.Run () in Assets/Normal.cs:56", LogType.Log });

                var logs = capture.GetLogs();
                Assert.Equal(3, logs.Count);

                Assert.Equal("Error occurred", logs[0].message);
                Assert.Equal("Error", logs[0].logType);
                Assert.Equal("  at Foo.Bar () in Assets/Foo.cs:12", logs[0].stackTrace);

                Assert.Equal("Unhandled exception", logs[1].message);
                Assert.Equal("Exception", logs[1].logType);
                Assert.Equal("  at Baz.Qux () in Assets/Baz.cs:34", logs[1].stackTrace);

                Assert.Equal("Standard log", logs[2].message);
                Assert.Equal("Log", logs[2].logType);
                Assert.Null(logs[2].stackTrace);
            }
        }

        [Fact]
        public void PollRefreshHandler_BarePollWhileOperationInInterruptedStatus_ReturnsCompilingNotInterruption()
        {
            UnityCommandGate.ForceReset();
            try
            {
                Assert.Equal(BeginGateResult.Started,
                    UnityCommandGate.TryBegin(OperationKinds.Refresh, "interrupted-refresh-op", OperationStatus.Interrupted, out _));
                var handler = new PollRefreshHandler();

                using (var bareStream = new MemoryStream())
                using (var bareWriter = new StreamWriter(bareStream) { AutoFlush = true })
                {
                    handler.Handle("", bareWriter);
                    Assert.Equal("COMPILING", Encoding.UTF8.GetString(bareStream.ToArray()).Trim());
                }

                using (var corrStream = new MemoryStream())
                using (var corrWriter = new StreamWriter(corrStream) { AutoFlush = true })
                {
                    handler.Handle("interrupted-refresh-op", corrWriter);
                    Assert.StartsWith("INTERRUPTION ", Encoding.UTF8.GetString(corrStream.ToArray()).Trim());
                }
            }
            finally
            {
                UnityCommandGate.ForceReset();
            }
        }

        [Fact]
        public void PollTestsHandler_WhenGateIsIdleAndStaleTestRunningFileExists_ReturnsIdle()
        {
            UnityCommandGate.ForceReset();
            RunTestsHandler.ClearCachedRunState();
            string runningFile = UnityLeanMcpPaths.TestRunningFile;
            string? dir = Path.GetDirectoryName(runningFile);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(runningFile, "{\"runId\":\"stale-run-id\",\"status\":\"Running\"}");

            try
            {
                var handler = new PollTestsHandler();

                using (var corrStream = new MemoryStream())
                using (var corrWriter = new StreamWriter(corrStream) { AutoFlush = true })
                {
                    handler.Handle("stale-run-id", corrWriter);
                    Assert.Equal("IDLE", Encoding.UTF8.GetString(corrStream.ToArray()).Trim());
                }

                using (var bareStream = new MemoryStream())
                using (var bareWriter = new StreamWriter(bareStream) { AutoFlush = true })
                {
                    handler.Handle("", bareWriter);
                    Assert.Equal("IDLE", Encoding.UTF8.GetString(bareStream.ToArray()).Trim());
                }
            }
            finally
            {
                RunTestsHandler.ClearCachedRunState();
                try { if (File.Exists(runningFile)) File.Delete(runningFile); } catch { }
            }
        }

        [Theory]
        [InlineData(OperationKinds.Test, OperationStatus.Running)]
        [InlineData(OperationKinds.Refresh, OperationStatus.Refreshing)]
        public void PollEvalHandler_WhenForeignKindOwnsGate_ReturnsBusyForBareMatchingAndMismatchedOperationId(
            string foreignKind,
            string foreignStatus)
        {
            const string foreignOpId = "foreign-op-123";
            UnityCommandGate.ForceReset();
            try
            {
                Assert.Equal(BeginGateResult.Started, UnityCommandGate.TryBegin(foreignKind, foreignOpId, foreignStatus, out _));
                var handler = new PollEvalHandler();
                string expectedBusy = $"BUSY {foreignKind} {foreignOpId}";

                foreach (string pollPayload in new[] { "", foreignOpId, "different-eval-op" })
                {
                    using var stream = new MemoryStream();
                    using var writer = new StreamWriter(stream) { AutoFlush = true };
                    handler.Handle(pollPayload, writer);
                    string response = Encoding.UTF8.GetString(stream.ToArray()).Trim();
                    Assert.Equal(expectedBusy, response);
                }
            }
            finally
            {
                UnityCommandGate.ForceReset();
            }
        }

        [Fact]
        public void PollEvalHandler_WhenEvalOwnsGate_ReturnsRunningForBareAndMatchingAndBusyForMismatched()
        {
            const string evalOpId = "eval-op-456";
            UnityCommandGate.ForceReset();
            try
            {
                Assert.Equal(BeginGateResult.Started, UnityCommandGate.TryBegin(OperationKinds.Eval, evalOpId, OperationStatus.Executing, out _));
                var handler = new PollEvalHandler();

                foreach (string pollPayload in new[] { "", evalOpId })
                {
                    using var stream = new MemoryStream();
                    using var writer = new StreamWriter(stream) { AutoFlush = true };
                    handler.Handle(pollPayload, writer);
                    string response = Encoding.UTF8.GetString(stream.ToArray()).Trim();
                    Assert.Equal("RUNNING", response);
                }

                using (var stream = new MemoryStream())
                using (var writer = new StreamWriter(stream) { AutoFlush = true })
                {
                    handler.Handle("other-eval-op", writer);
                    string response = Encoding.UTF8.GetString(stream.ToArray()).Trim();
                    Assert.Equal($"BUSY {OperationKinds.Eval} {evalOpId}", response);
                }
            }
            finally
            {
                UnityCommandGate.ForceReset();
            }
        }

        [Theory]
        [InlineData(OperationKinds.Eval, "BUSY eval")]
        [InlineData(OperationKinds.Test, "BUSY test")]
        public void PollRefreshHandler_WhenNonRefreshOperationSharesOperationId_ReturnsBusy(string activeKind, string expectedResponse)
        {
            const string sharedOpId = "shared-op-id-123";
            UnityCommandGate.ForceReset();
            try
            {
                Assert.Equal(BeginGateResult.Started, UnityCommandGate.TryBegin(activeKind, sharedOpId, OperationStatus.Running, out _));
                var handler = new PollRefreshHandler();

                using var stream = new MemoryStream();
                using var writer = new StreamWriter(stream) { AutoFlush = true };
                handler.Handle(sharedOpId, writer);
                string response = Encoding.UTF8.GetString(stream.ToArray()).Trim();
                Assert.Equal(expectedResponse, response);
            }
            finally
            {
                UnityCommandGate.ForceReset();
            }
        }

        [Theory]
        [InlineData("refresh")]
        [InlineData("REFRESH")]
        [InlineData("Refresh")]
        [InlineData("recompile")]
        [InlineData("RECOMPILE")]
        [InlineData("Recompile")]
        public void PollRefreshHandler_WhenRefreshOrRecompileSharesOperationIdCaseInsensitive_ReturnsCompiling(string activeKind)
        {
            const string refreshOpId = "refresh-op-id-456";
            UnityCommandGate.ForceReset();
            try
            {
                Assert.Equal(BeginGateResult.Started, UnityCommandGate.TryBegin(activeKind, refreshOpId, OperationStatus.Refreshing, out _));
                var handler = new PollRefreshHandler();

                using var stream = new MemoryStream();
                using var writer = new StreamWriter(stream) { AutoFlush = true };
                handler.Handle(refreshOpId, writer);
                string response = Encoding.UTF8.GetString(stream.ToArray()).Trim();
                Assert.Equal("COMPILING", response);
            }
            finally
            {
                UnityCommandGate.ForceReset();
            }
        }

        [Fact]
        public void PollRefreshHandler_WhenTestRunnerCleanupDraining_ReturnsBusyTestFromWorkerUntilCleared()
        {
            UnityCommandGate.ForceReset();
            EditorWakeUpScheduler.TickActionOverride = () => { };
            EditorWakeUpScheduler.PulseIntervalMs = 5000;
            EditorWakeUpScheduler.EnsureInitialized();
            UnityEditor.TestTools.TestRunner.Api.TestRunnerApi.ActiveStateKnown = true;
            UnityEditor.TestTools.TestRunner.Api.TestRunnerApi.Active = false;

            try
            {
                Assert.Equal(BeginGateResult.Started,
                    UnityCommandGate.TryBegin(OperationKinds.Test, "cleanup-drain-test-op", OperationStatus.Running, out _));

                UnityEditor.TestTools.TestRunner.Api.TestRunnerApi.Active = true;
                RunTestsHandler.CleanupTestRun("cleanup-drain-test-op");

                Assert.Null(UnityCommandGate.ReadSnapshot());
                Assert.True(EditorWakeUpScheduler.IsTestRunnerCleanupDraining);

                // Verify worker-thread safety: bare POLL_REFRESH reads only managed volatile state.
                string? workerResponse = null;
                Exception? workerException = null;
                var worker = new System.Threading.Thread(() =>
                {
                    try
                    {
                        var handler = new PollRefreshHandler();
                        using var stream = new MemoryStream();
                        using var writer = new StreamWriter(stream) { AutoFlush = true };
                        handler.Handle("", writer);
                        workerResponse = Encoding.UTF8.GetString(stream.ToArray()).Trim();
                    }
                    catch (Exception ex)
                    {
                        workerException = ex;
                    }
                });
                worker.Start();
                worker.Join();

                Assert.Null(workerException);
                Assert.Equal("BUSY test", workerResponse);

                // Once Test Runner finishes cleanup and Editor update observes inactivity, bare POLL_REFRESH returns READY.
                UnityEditor.TestTools.TestRunner.Api.TestRunnerApi.Active = false;
                UnityEditor.EditorApplication.Tick();

                Assert.False(EditorWakeUpScheduler.IsTestRunnerCleanupDraining);
                var pollHandler = new PollRefreshHandler();
                using (var stream = new MemoryStream())
                using (var writer = new StreamWriter(stream) { AutoFlush = true })
                {
                    pollHandler.Handle("", writer);
                    Assert.Equal("READY", Encoding.UTF8.GetString(stream.ToArray()).Trim());
                }
            }
            finally
            {
                RunTestsHandler.StopTestRunnerCleanupDrain();
                UnityEditor.TestTools.TestRunner.Api.TestRunnerApi.Active = false;
                UnityEditor.TestTools.TestRunner.Api.TestRunnerApi.ActiveStateKnown = true;
                EditorWakeUpScheduler.Shutdown();
                EditorWakeUpScheduler.TickActionOverride = null!;
                EditorWakeUpScheduler.PulseIntervalMs = EditorWakeUpScheduler.DefaultPulseIntervalMs;
                UnityCommandGate.ForceReset();
            }
        }

        [Fact]
        public void PollRefreshHandler_WhenCleanupDrainingClearedByShutdownOrStop_ReturnsReady()
        {
            UnityCommandGate.ForceReset();
            EditorWakeUpScheduler.TickActionOverride = () => { };
            EditorWakeUpScheduler.PulseIntervalMs = 5000;
            EditorWakeUpScheduler.EnsureInitialized();
            UnityEditor.TestTools.TestRunner.Api.TestRunnerApi.ActiveStateKnown = true;
            UnityEditor.TestTools.TestRunner.Api.TestRunnerApi.Active = true;

            try
            {
                var handler = new PollRefreshHandler();

                // 1. Domain reload / Editor shutdown clears cleanup-drain flag via EditorWakeUpScheduler.Shutdown().
                RunTestsHandler.BeginTestRunnerCleanupDrain();
                Assert.True(EditorWakeUpScheduler.IsTestRunnerCleanupDraining);
                Assert.Equal("BUSY test", InvokePollRefresh(handler, ""));

                EditorWakeUpScheduler.Shutdown();
                Assert.False(EditorWakeUpScheduler.IsTestRunnerCleanupDraining);
                Assert.Equal("READY", InvokePollRefresh(handler, ""));

                // 2. Explicit StopTestRunnerCleanupDrain() clears cleanup-drain flag.
                EditorWakeUpScheduler.EnsureInitialized();
                RunTestsHandler.BeginTestRunnerCleanupDrain();
                Assert.Equal("BUSY test", InvokePollRefresh(handler, ""));

                RunTestsHandler.StopTestRunnerCleanupDrain();
                Assert.False(EditorWakeUpScheduler.IsTestRunnerCleanupDraining);
                Assert.Equal("READY", InvokePollRefresh(handler, ""));
            }
            finally
            {
                RunTestsHandler.StopTestRunnerCleanupDrain();
                UnityEditor.TestTools.TestRunner.Api.TestRunnerApi.Active = false;
                UnityEditor.TestTools.TestRunner.Api.TestRunnerApi.ActiveStateKnown = true;
                EditorWakeUpScheduler.Shutdown();
                EditorWakeUpScheduler.TickActionOverride = null!;
                EditorWakeUpScheduler.PulseIntervalMs = EditorWakeUpScheduler.DefaultPulseIntervalMs;
                UnityCommandGate.ForceReset();
            }
        }

        [Fact]
        public void PollRefreshHandler_WhenTestRunnerCleanupDraining_PreservesCorrelatedPollBehavior()
        {
            const string completedOpId = "completed-refresh-during-drain";
            string completedResultFile = UnityLeanMcpPaths.GetRefreshResultFile(completedOpId);
            string? dir = Path.GetDirectoryName(completedResultFile);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            UnityCommandGate.ForceReset();
            EditorWakeUpScheduler.TickActionOverride = () => { };
            EditorWakeUpScheduler.PulseIntervalMs = 5000;
            EditorWakeUpScheduler.EnsureInitialized();
            UnityEditor.TestTools.TestRunner.Api.TestRunnerApi.ActiveStateKnown = true;
            UnityEditor.TestTools.TestRunner.Api.TestRunnerApi.Active = true;

            try
            {
                RunTestsHandler.BeginTestRunnerCleanupDrain();
                Assert.True(EditorWakeUpScheduler.IsTestRunnerCleanupDraining);

                var handler = new PollRefreshHandler();

                // Bare poll reports BUSY test during cleanup drain.
                Assert.Equal("BUSY test", InvokePollRefresh(handler, ""));

                // Correlated poll for an unknown operation ID still returns IDLE.
                Assert.Equal("IDLE", InvokePollRefresh(handler, "unknown-refresh-op-id"));

                // Correlated poll for a completed refresh result file still returns READY.
                File.WriteAllText(completedResultFile,
                    $"{{\"operationId\":\"{completedOpId}\",\"success\":true,\"interrupted\":false,\"message\":\"\"}}");
                Assert.Equal("READY", InvokePollRefresh(handler, completedOpId));
            }
            finally
            {
                try { if (File.Exists(completedResultFile)) File.Delete(completedResultFile); } catch { }
                RunTestsHandler.StopTestRunnerCleanupDrain();
                UnityEditor.TestTools.TestRunner.Api.TestRunnerApi.Active = false;
                UnityEditor.TestTools.TestRunner.Api.TestRunnerApi.ActiveStateKnown = true;
                EditorWakeUpScheduler.Shutdown();
                EditorWakeUpScheduler.TickActionOverride = null!;
                EditorWakeUpScheduler.PulseIntervalMs = EditorWakeUpScheduler.DefaultPulseIntervalMs;
                UnityCommandGate.ForceReset();
            }
        }

        private static string InvokePollRefresh(PollRefreshHandler handler, string payload)
        {
            using var stream = new MemoryStream();
            using var writer = new StreamWriter(stream) { AutoFlush = true };
            handler.Handle(payload, writer);
            return Encoding.UTF8.GetString(stream.ToArray()).Trim();
        }

        private sealed class TestCompilationHandler : CompilationCommandHandlerBase
        {
            private readonly string _kind;
            private readonly Action _execute;

            public TestCompilationHandler(string kind, Action execute)
            {
                _kind = kind;
                _execute = execute;
            }

            protected override string OperationKind => _kind;
            protected override string StatusWord => _kind == OperationKinds.Refresh ? "REFRESHING" : "RECOMPILING";
            protected override void ExecuteCompilation() => _execute();
        }

        [Fact]
        public void OnAssemblyCompilationFinished_SkipsSessionStateAndDiskIO_WhenDiagnosticsUnchanged_AndPersistsWhenChanged()
        {
            const string key = UnityLeanMcpCompilationTracker.AssemblyDiagnosticsKey;
            string previousSession = UnityEditor.SessionState.GetString(key, "")!;
            var onAssemblyFinished = typeof(UnityLeanMcpCompilationTracker).GetMethod("OnAssemblyCompilationFinished",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
            var diagnostics = (Dictionary<string, List<string>>)typeof(UnityLeanMcpCompilationTracker).GetField("s_AssemblyDiagnostics",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.GetValue(null)!;
            var previousMap = new Dictionary<string, List<string>>(diagnostics);
            var previousWriteHook = UnityCommandGate.WriteAtomicHook;
            UnityCommandGate.ForceReset();
            RefreshErrorLogCapture.Clear();

            try
            {
                diagnostics.Clear();
                UnityEditor.SessionState.SetString(key, "");
                int atomicWrites = 0;
                UnityCommandGate.WriteAtomicHook = (_, _, _) => atomicWrites++;

                // 1. Clean assembly with no prior entry: zero SessionState writes, zero disk writes.
                int setBefore = UnityEditor.SessionState.SetStringCount;
                onAssemblyFinished.Invoke(null, new object[] { "Assembly-Clean-1", Array.Empty<UnityEditor.Compilation.CompilerMessage>() });
                onAssemblyFinished.Invoke(null, new object[] { "Assembly-InfoOnly", new[] { new UnityEditor.Compilation.CompilerMessage
                {
                    message = "info message",
                    file = "Assets/Info.cs", line = 1, column = 1,
                    type = UnityEditor.Compilation.CompilerMessageType.Info
                } } });
                Assert.Equal(setBefore, UnityEditor.SessionState.SetStringCount);
                Assert.Equal(0, atomicWrites);

                // 2. Assembly with warning: persists to SessionState and writes diagnostics snapshot once.
                var warningV1 = new[] { new UnityEditor.Compilation.CompilerMessage
                {
                    message = "CS0219: unused variable",
                    file = "Assets/Warn.cs", line = 10, column = 5,
                    type = UnityEditor.Compilation.CompilerMessageType.Warning
                } };
                setBefore = UnityEditor.SessionState.SetStringCount;
                onAssemblyFinished.Invoke(null, new object[] { "Assembly-Warn", warningV1 });
                Assert.Equal(setBefore + 1, UnityEditor.SessionState.SetStringCount);
                Assert.Equal(1, atomicWrites);

                // 3. Re-emitting identical warning and compiling other clean assemblies: zero extra I/O.
                setBefore = UnityEditor.SessionState.SetStringCount;
                onAssemblyFinished.Invoke(null, new object[] { "Assembly-Warn", warningV1 });
                onAssemblyFinished.Invoke(null, new object[] { "Assembly-Clean-2", Array.Empty<UnityEditor.Compilation.CompilerMessage>() });
                onAssemblyFinished.Invoke(null, new object[] { "Assembly-Clean-3", Array.Empty<UnityEditor.Compilation.CompilerMessage>() });
                Assert.Equal(setBefore, UnityEditor.SessionState.SetStringCount);
                Assert.Equal(1, atomicWrites);

                // 4. Changed warning on Assembly-Warn: persists and writes.
                var warningV2 = new[] { new UnityEditor.Compilation.CompilerMessage
                {
                    message = "CS0168: declared but never used",
                    file = "Assets/Warn.cs", line = 12, column = 5,
                    type = UnityEditor.Compilation.CompilerMessageType.Warning
                } };
                setBefore = UnityEditor.SessionState.SetStringCount;
                onAssemblyFinished.Invoke(null, new object[] { "Assembly-Warn", warningV2 });
                Assert.Equal(setBefore + 1, UnityEditor.SessionState.SetStringCount);
                Assert.Equal(2, atomicWrites);

                // 5. Clearing warning on Assembly-Warn (Remove returns true): persists removal to SessionState.
                setBefore = UnityEditor.SessionState.SetStringCount;
                onAssemblyFinished.Invoke(null, new object[] { "Assembly-Warn", Array.Empty<UnityEditor.Compilation.CompilerMessage>() });
                Assert.Equal(setBefore + 1, UnityEditor.SessionState.SetStringCount);
                Assert.False(diagnostics.ContainsKey("Assembly-Warn"));
                Assert.DoesNotContain("Warn.cs", UnityEditor.SessionState.GetString(key, "")!);

                // 6. Second clean compile of Assembly-Warn after removal: zero extra I/O.
                setBefore = UnityEditor.SessionState.SetStringCount;
                onAssemblyFinished.Invoke(null, new object[] { "Assembly-Warn", Array.Empty<UnityEditor.Compilation.CompilerMessage>() });
                Assert.Equal(setBefore, UnityEditor.SessionState.SetStringCount);
            }
            finally
            {
                UnityCommandGate.WriteAtomicHook = previousWriteHook;
                UnityEditor.SessionState.SetString(key, previousSession);
                diagnostics.Clear();
                foreach (var entry in previousMap) diagnostics.Add(entry.Key, entry.Value);
                UnityCommandGate.ForceReset();
            }
        }

        [Fact]
        public void ObserveOperationUntilSettled_SettlesImmediatelyForCleanExecutedRefresh_AfterDomainLoadOrNonScriptProjectChanged()
        {
            var onProjectChanged = typeof(UnityLeanMcpCompilationTracker).GetMethod("OnProjectChanged",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
            UnityCommandGate.ForceReset();
            RefreshErrorLogCapture.Clear();

            try
            {
                var handler = new TestCompilationHandler(OperationKinds.Refresh, () => { });

                // Case 1: Initial domain load (RefreshRequired == true), ExecuteCompilation observes zero activity.
                UnityLeanMcpCompilationTracker.RefreshRequired = true;
                string opAfterLoad = "clean-refresh-after-load";
                string fileAfterLoad = UnityLeanMcpPaths.GetRefreshResultFile(opAfterLoad);
                if (File.Exists(fileAfterLoad)) File.Delete(fileAfterLoad);

                using (var ms = new MemoryStream())
                using (var writer = new StreamWriter(ms) { AutoFlush = true })
                {
                    handler.Handle(opAfterLoad, writer);
                }

                Assert.True(File.Exists(fileAfterLoad));
                Assert.Null(UnityCommandGate.ReadSnapshot());
                Assert.False(UnityLeanMcpCompilationTracker.RefreshRequired);
                File.Delete(fileAfterLoad);

                // Case 2: Non-script projectChanged fired before refresh, ExecuteCompilation observes zero activity.
                onProjectChanged.Invoke(null, null);
                Assert.True(UnityLeanMcpCompilationTracker.RefreshRequired);

                string opAfterNonScript = "clean-refresh-after-nonscript";
                string fileAfterNonScript = UnityLeanMcpPaths.GetRefreshResultFile(opAfterNonScript);
                if (File.Exists(fileAfterNonScript)) File.Delete(fileAfterNonScript);

                using (var ms = new MemoryStream())
                using (var writer = new StreamWriter(ms) { AutoFlush = true })
                {
                    handler.Handle(opAfterNonScript, writer);
                }

                Assert.True(File.Exists(fileAfterNonScript));
                Assert.Null(UnityCommandGate.ReadSnapshot());
                Assert.False(UnityLeanMcpCompilationTracker.RefreshRequired);
                File.Delete(fileAfterNonScript);
            }
            finally
            {
                UnityLeanMcpCompilationTracker.RefreshRequired = true;
                RefreshErrorLogCapture.Clear();
                UnityCommandGate.ForceReset();
            }
        }

        [Fact]
        public void ObserveOperationUntilSettled_KeepsMultiTickSettlement_WhenActivityObservedDuringRefreshOrRecompile()
        {
            var onProjectChanged = typeof(UnityLeanMcpCompilationTracker).GetMethod("OnProjectChanged",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
            var onCompilationStarted = typeof(UnityLeanMcpCompilationTracker).GetMethod("OnCompilationStarted",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
            var onCompilationFinished = typeof(UnityLeanMcpCompilationTracker).GetMethod("OnCompilationFinished",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
            UnityCommandGate.ForceReset();
            RefreshErrorLogCapture.Clear();

            try
            {
                // Case 1: Refresh where projectChanged fires during ExecuteCompilation -> must wait 5 ticks.
                string opDirtyRefresh = "dirty-refresh-project-changed";
                string fileDirtyRefresh = UnityLeanMcpPaths.GetRefreshResultFile(opDirtyRefresh);
                if (File.Exists(fileDirtyRefresh)) File.Delete(fileDirtyRefresh);

                var dirtyRefreshHandler = new TestCompilationHandler(OperationKinds.Refresh, () => onProjectChanged.Invoke(null, null));
                using (var ms = new MemoryStream())
                using (var writer = new StreamWriter(ms) { AutoFlush = true })
                {
                    dirtyRefreshHandler.Handle(opDirtyRefresh, writer);
                }

                Assert.False(File.Exists(fileDirtyRefresh));
                for (int i = 0; i < 3; i++)
                {
                    UnityLeanMcpCompilationTracker.ObserveOperationUntilSettled();
                    Assert.False(File.Exists(fileDirtyRefresh));
                }
                UnityLeanMcpCompilationTracker.ObserveOperationUntilSettled();
                Assert.True(File.Exists(fileDirtyRefresh));
                File.Delete(fileDirtyRefresh);

                // Case 2: Refresh where compilation starts & finishes during ExecuteCompilation -> must wait 5 ticks.
                string opCompiledRefresh = "dirty-refresh-compiled";
                string fileCompiledRefresh = UnityLeanMcpPaths.GetRefreshResultFile(opCompiledRefresh);
                if (File.Exists(fileCompiledRefresh)) File.Delete(fileCompiledRefresh);

                var compiledRefreshHandler = new TestCompilationHandler(OperationKinds.Refresh, () =>
                {
                    onCompilationStarted.Invoke(null, new object?[] { null });
                    onCompilationFinished.Invoke(null, new object?[] { null });
                });
                using (var ms = new MemoryStream())
                using (var writer = new StreamWriter(ms) { AutoFlush = true })
                {
                    compiledRefreshHandler.Handle(opCompiledRefresh, writer);
                }

                Assert.False(File.Exists(fileCompiledRefresh));
                for (int i = 0; i < 3; i++)
                {
                    UnityLeanMcpCompilationTracker.ObserveOperationUntilSettled();
                    Assert.False(File.Exists(fileCompiledRefresh));
                }
                UnityLeanMcpCompilationTracker.ObserveOperationUntilSettled();
                Assert.True(File.Exists(fileCompiledRefresh));
                File.Delete(fileCompiledRefresh);

                // Case 3: Recompile (clean: true) -> must still wait 5 ticks before reload/compilation starts.
                string opRecompile = "dirty-recompile-wait";
                string fileRecompile = UnityLeanMcpPaths.GetRefreshResultFile(opRecompile);
                if (File.Exists(fileRecompile)) File.Delete(fileRecompile);

                var recompileHandler = new TestCompilationHandler(OperationKinds.Recompile, () => { });
                using (var ms = new MemoryStream())
                using (var writer = new StreamWriter(ms) { AutoFlush = true })
                {
                    recompileHandler.Handle(opRecompile, writer);
                }

                Assert.False(File.Exists(fileRecompile));
                for (int i = 0; i < 3; i++)
                {
                    UnityLeanMcpCompilationTracker.ObserveOperationUntilSettled();
                    Assert.False(File.Exists(fileRecompile));
                }
                UnityLeanMcpCompilationTracker.ObserveOperationUntilSettled();
                Assert.True(File.Exists(fileRecompile));
                File.Delete(fileRecompile);
            }
            finally
            {
                UnityLeanMcpCompilationTracker.IsCompiling = false;
                UnityLeanMcpCompilationTracker.CompilationFinished = false;
                UnityLeanMcpCompilationTracker.RefreshRequired = true;
                RefreshErrorLogCapture.Clear();
                UnityCommandGate.ForceReset();
            }
        }

        [Theory]
        [InlineData(OperationKinds.Refresh)]
        [InlineData(OperationKinds.Recompile)]
        public void ObserveOperationUntilSettled_PostReloadRecovery_SettlesOnFirstIdleTickUnlessNewActivityOccurs(string kind)
        {
            var onProjectChanged = typeof(UnityLeanMcpCompilationTracker).GetMethod("OnProjectChanged",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
            var initMainThread = typeof(UnityLeanMcpCompilationTracker).GetMethod("InitializeMainThread",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
            UnityCommandGate.ForceReset();
            RefreshErrorLogCapture.Clear();

            try
            {
                // Case 1: Post-reload recovery with no new activity in the new domain -> settles on tick 1.
                initMainThread.Invoke(null, null);
                Assert.True(UnityLeanMcpCompilationTracker.RefreshRequired);

                string opCleanReload = $"post-reload-clean-{kind}";
                string fileCleanReload = UnityLeanMcpPaths.GetRefreshResultFile(opCleanReload);
                if (File.Exists(fileCleanReload)) File.Delete(fileCleanReload);

                Assert.Equal(BeginGateResult.Started, UnityCommandGate.TryBegin(kind, opCleanReload, OperationStatus.Reloading, out _));
                UnityLeanMcpCompilationTracker.ObserveOperationUntilSettled();
                Assert.True(File.Exists(fileCleanReload));
                Assert.Null(UnityCommandGate.ReadSnapshot());
                Assert.False(UnityLeanMcpCompilationTracker.RefreshRequired);
                File.Delete(fileCleanReload);

                // Case 2: Post-reload recovery where projectChanged fires in the new domain -> must wait 5 ticks.
                initMainThread.Invoke(null, null);
                onProjectChanged.Invoke(null, null);

                string opDirtyReload = $"post-reload-dirty-{kind}";
                string fileDirtyReload = UnityLeanMcpPaths.GetRefreshResultFile(opDirtyReload);
                if (File.Exists(fileDirtyReload)) File.Delete(fileDirtyReload);

                Assert.Equal(BeginGateResult.Started, UnityCommandGate.TryBegin(kind, opDirtyReload, OperationStatus.Reloading, out _));
                for (int i = 0; i < 4; i++)
                {
                    UnityLeanMcpCompilationTracker.ObserveOperationUntilSettled();
                    Assert.False(File.Exists(fileDirtyReload));
                }
                UnityLeanMcpCompilationTracker.ObserveOperationUntilSettled();
                Assert.True(File.Exists(fileDirtyReload));
                File.Delete(fileDirtyReload);

                // Case 3: Post-reload recovery where Unity starts compiling again -> transitions to WaitingForUnity and waits 5 idle ticks.
                initMainThread.Invoke(null, null);
                string opSecondCompile = $"post-reload-recompile-{kind}";
                string fileSecondCompile = UnityLeanMcpPaths.GetRefreshResultFile(opSecondCompile);
                if (File.Exists(fileSecondCompile)) File.Delete(fileSecondCompile);

                Assert.Equal(BeginGateResult.Started, UnityCommandGate.TryBegin(kind, opSecondCompile, OperationStatus.Reloading, out _));
                UnityEditor.EditorApplication.isCompiling = true;
                UnityLeanMcpCompilationTracker.ObserveOperationUntilSettled();
                Assert.Equal(OperationStatus.WaitingForUnity, UnityCommandGate.ReadSnapshot()?.Status);

                UnityEditor.EditorApplication.isCompiling = false;
                for (int i = 0; i < 4; i++)
                {
                    UnityLeanMcpCompilationTracker.ObserveOperationUntilSettled();
                    Assert.False(File.Exists(fileSecondCompile));
                }
                UnityLeanMcpCompilationTracker.ObserveOperationUntilSettled();
                Assert.True(File.Exists(fileSecondCompile));
                File.Delete(fileSecondCompile);
            }
            finally
            {
                UnityEditor.EditorApplication.isCompiling = false;
                UnityLeanMcpCompilationTracker.RefreshRequired = true;
                RefreshErrorLogCapture.Clear();
                UnityCommandGate.ForceReset();
            }
        }

        [Fact]
        public void ObserveOperationUntilSettled_SkipsRedundantScopedDiagnosticsPersistBeforeClear_WhilePreservingResultErrors()
        {
            const string scopedKey = "UnityLeanMcp_RefreshDiagnostics";
            string previousScoped = UnityEditor.SessionState.GetString(scopedKey, "")!;
            UnityCommandGate.ForceReset();
            RefreshErrorLogCapture.InitializeMainThread();
            RefreshErrorLogCapture.Clear();

            try
            {
                UnityLeanMcpCompilationTracker.RefreshRequired = false;
                string opId = "settle-no-redundant-persist";
                string resultFile = UnityLeanMcpPaths.GetRefreshResultFile(opId);
                if (File.Exists(resultFile)) File.Delete(resultFile);

                Assert.Equal(BeginGateResult.Started, UnityCommandGate.TryBegin(OperationKinds.Refresh, opId, OperationStatus.Refreshing, out _));
                RefreshErrorLogCapture.StartCapture(opId);
                RefreshErrorLogCapture.RecordError("Shader error in 'Custom/NoRedundant': syntax error at Assets/NoRedundant.shader(7)", "", LogType.Error);

                // Settlement should not call SessionState.SetString at all on the happy path:
                // PendingResultPublisher takes the direct atomic write fast path for refresh,
                // and RefreshErrorLogCapture.Persist() is skipped right before Clear().
                int setBefore = UnityEditor.SessionState.SetStringCount;
                UnityLeanMcpCompilationTracker.ObserveOperationUntilSettled();
                Assert.Equal(setBefore, UnityEditor.SessionState.SetStringCount);
                Assert.Equal("", UnityEditor.SessionState.GetString(scopedKey, ""));

                Assert.True(File.Exists(resultFile));
                var result = JsonUtility.FromJson<UnityLeanMcp.UnityRefreshResult>(File.ReadAllText(resultFile))!;
                Assert.False(result.success);
                Assert.Contains("Assets/NoRedundant.shader(7): error", result.message);
                File.Delete(resultFile);
            }
            finally
            {
                UnityLeanMcpCompilationTracker.RefreshRequired = true;
                RefreshErrorLogCapture.Clear();
                UnityCommandGate.ForceReset();
                if (string.IsNullOrEmpty(previousScoped))
                {
                    UnityEditor.SessionState.EraseString(scopedKey);
                }
                else
                {
                    UnityEditor.SessionState.SetString(scopedKey, previousScoped);
                }
            }
        }
    }
}
