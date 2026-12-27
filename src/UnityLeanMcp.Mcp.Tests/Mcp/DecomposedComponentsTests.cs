using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol;
using Xunit;

namespace UnityLeanMcp.Mcp.Tests;

[Trait("Category", "Unit")]
[Collection("CommandGate")]
public class DecomposedComponentsTests
{
    [Fact]
    public void UnityLogScanner_HasCompilationErrors_IdentifiesErrorsAccurately()
    {
        var scanner = new UnityLogScanner();

        string logWithError = "Random info line\r\nAssets/Scripts/Test.cs(10,5): error CS0103: The name 'x' does not exist in the current context\r\nAnother line";
        string logWithPackageError = "Library/PackageCache/com.unity.test-framework@1.1.33/Folder/Test.cs(42,10): error CS0246: The type or namespace name could not be found";
        string logWithUnicodeError = @"C:\Users\José\Projetos\Script.cs(15,20): error CS1002: ; expected";
        string logWithWarningOnly = "Random info line\r\nAssets/Scripts/Test.cs(10,5): warning CS0168: The variable 'x' is declared but never used\r\nAnother line";
        string cleanLog = "Compilation succeeded.\r\nAsset database refreshed.";

        Assert.True(scanner.HasCompilationErrors(logWithError));
        Assert.True(scanner.HasCompilationErrors(logWithPackageError));
        Assert.True(scanner.HasCompilationErrors(logWithUnicodeError));
        Assert.False(scanner.HasCompilationErrors(logWithWarningOnly));
        Assert.False(scanner.HasCompilationErrors(cleanLog));
        Assert.False(scanner.HasCompilationErrors(""));
    }

    [Fact]
    public void UnityLogScanner_ExtractUniqueCompilationLines_DeduplicatesDiagnostics()
    {
        var scanner = new UnityLogScanner();

        string log = string.Join(Environment.NewLine, new[]
        {
            "Building project...",
            @"C:\Unity\Assets\Script.cs(12,34): error CS0103: The name 'bar' does not exist",
            @"C:\Unity\Assets\Script.cs(12,34): error CS0103: The name 'bar' does not exist",
            @"C:\Unity\Assets\Script.cs(5,10): warning CS0219: Variable is assigned but its value is never used",
            "Done."
        });

        var lines = scanner.ExtractUniqueCompilationLines(log);

        Assert.Equal(2, lines.Count);
        Assert.Equal(@"C:\Unity\Assets\Script.cs(12,34): error CS0103: The name 'bar' does not exist", lines[0]);
        Assert.Equal(@"C:\Unity\Assets\Script.cs(5,10): warning CS0219: Variable is assigned but its value is never used", lines[1]);
    }

    [Fact]
    public void UnityLogScanner_GetLogSnippet_ReturnsLastLinesOrMissingNotice()
    {
        var scanner = new UnityLogScanner();
        string tempFile = Path.GetTempFileName();

        try
        {
            var lines = new StringBuilder();
            for (int i = 1; i <= 40; i++)
            {
                lines.AppendLine($"Line {i}");
            }
            File.WriteAllText(tempFile, lines.ToString());

            string snippet = scanner.GetLogSnippet(tempFile);
            Assert.Contains("Last log lines:", snippet);
            Assert.Contains("Line 40", snippet);
            Assert.DoesNotContain("Line 5\n", snippet); // Only last 25 lines

            string missingSnippet = scanner.GetLogSnippet(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")));
            Assert.Equal("No Unity log file found.", missingSnippet);
        }
        finally
        {
            try { File.Delete(tempFile); } catch { }
        }
    }

    [Fact]
    public void UnityLogScanner_ExtractLatestStartupMilestone_IdentifiesCoarseMilestonesAndReturnsLatest()
    {
        var scanner = new UnityLogScanner();

        Assert.Null(scanner.ExtractLatestStartupMilestone(""));
        Assert.Null(scanner.ExtractLatestStartupMilestone("Unrelated Unity diagnostic line"));

        Assert.Contains("Resolving packages", scanner.ExtractLatestStartupMilestone("[Package Manager] Done resolving packages."));
        Assert.Contains("Importing assets", scanner.ExtractLatestStartupMilestone("Start importing Assets/Foo.cs using Guid(1234)"));
        Assert.Contains("Compiling scripts", scanner.ExtractLatestStartupMilestone("Compilation started: Assembly-CSharp"));
        Assert.Contains("Reloading domain", scanner.ExtractLatestStartupMilestone("Begin MonoManager ReloadAssembly"));

        string combined = """
            [Package Manager] Done resolving packages.
            Start importing Assets/Foo.cs
            Compilation started
            Begin MonoManager ReloadAssembly
            """;
        Assert.Contains("Reloading domain", scanner.ExtractLatestStartupMilestone(combined));
    }

    [Fact]
    public void UnityLogScanner_ExtractLatestStartupMilestone_HandlesMixedLineEndingsAndWhitespaceLines()
    {
        var scanner = new UnityLogScanner();

        string mixed = "\r\n   \r[Package Manager] Resolving packages\r\n\t\n  Compilation started  \rStart importing Assets/Bar.cs\n";
        Assert.Contains("Importing assets", scanner.ExtractLatestStartupMilestone(mixed));
        Assert.Null(scanner.ExtractLatestStartupMilestone("   \r\n\t\n  "));
    }

    [Fact]
    public async Task UnitySocketTransport_SendCommandAsync_SendsAndReceivesLine()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        var serverTask = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync(cts.Token);
            using var stream = client.GetStream();
            using var reader = new StreamReader(stream, Encoding.UTF8);
            using var writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true };

            string? cmd = await reader.ReadLineAsync(cts.Token);
            if (UnityLeanMcp.ProjectCommandEnvelope.TryDecode(cmd!, Path.GetTempPath(), out var command) && command == "PING")
            {
                await writer.WriteLineAsync("PONG");
            }
            else
            {
                await writer.WriteLineAsync($"ECHO: {cmd}");
            }
        }, cts.Token);

        try
        {
            var transport = new UnitySocketTransport(NullLogger.Instance);

            bool isReady = await transport.IsSocketReadyAsync(port, Path.GetTempPath(), timeoutSeconds: 2, cts.Token);
            Assert.True(isReady);
        }
        finally
        {
            listener.Stop();
            await serverTask;
        }
    }

    [Fact]
    public async Task UnitySocketTransport_RejectsStalePortForAnotherProjectBeforeDispatch()
    {
        int dispatches = 0;
        await using var server = await MockUnityServer.StartAsync((_, _) =>
        {
            Interlocked.Increment(ref dispatches);
            return "PONG";
        });
        var transport = new UnitySocketTransport(NullLogger.Instance);
        string otherProject = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Assert.False(await transport.IsSocketReadyAsync(server.Port, otherProject));
        string? result = await transport.SendCommandAsync(server.Port, otherProject, "EVAL op-id return 1;");
        Assert.StartsWith("ERROR:", result);
        Assert.Equal(0, dispatches);
        Assert.True(await transport.IsSocketReadyAsync(server.Port, server.ProjectRoot));
        Assert.Equal(1, dispatches);
    }

    [Fact]
    public void ProjectCommandEnvelope_RejectsMissingOrMalformedIdentity()
    {
        string root = Path.GetTempPath();
        Assert.False(UnityLeanMcp.ProjectCommandEnvelope.TryDecode("PING", root, out _));
        Assert.False(UnityLeanMcp.ProjectCommandEnvelope.TryDecode("PROJECT bad! EVAL operation return 1;", root, out _));
        string line = UnityLeanMcp.ProjectCommandEnvelope.Encode(root, "EVAL operation return 1;");
        Assert.True(UnityLeanMcp.ProjectCommandEnvelope.TryDecode(line, root, out var command));
        Assert.Equal("EVAL operation return 1;", command);
    }

    [Fact]
    public void ProjectCommandEnvelope_MatchesWhenSymlinksOrDifferentPathRepresentationsResolveToSameRealPath()
    {
        string canonical = Path.Combine(Path.GetTempPath(), "real_project_" + Guid.NewGuid().ToString("N"));
        string symlink = Path.Combine(Path.GetTempPath(), "link_project_" + Guid.NewGuid().ToString("N"));

        UnityLeanMcp.RealPathResolver.CustomRealPathResolver = p =>
        {
            if (p.Contains("link_project_")) return canonical;
            return p;
        };

        try
        {
            string line = UnityLeanMcp.ProjectCommandEnvelope.Encode(symlink, "PING");
            Assert.True(UnityLeanMcp.ProjectCommandEnvelope.TryDecode(line, canonical, out var command));
            Assert.Equal("PING", command);
        }
        finally
        {
            UnityLeanMcp.RealPathResolver.CustomRealPathResolver = null;
        }
    }

    [Fact]
    public async Task UnitySocketTransport_SendCommandAsync_RethrowsCallerCancellation()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;

        using var cancellation = new CancellationTokenSource();
        var accepted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseServer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var serverTask = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync();
            accepted.SetResult();
            await releaseServer.Task;
        });

        try
        {
            var transport = new UnitySocketTransport(NullLogger.Instance);
            Task<string?> commandTask = transport.SendCommandAsync(port, Path.GetTempPath(), "WAIT", timeoutSeconds: 30, cancellation.Token);

            await accepted.Task;
            cancellation.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => commandTask);
        }
        finally
        {
            releaseServer.TrySetResult();
            listener.Stop();
            await serverTask;
        }
    }

    [Fact]
    public async Task UnitySocketTransport_SendCommandAsync_ReturnsNullForInternalTimeout()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;

        var releaseServer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var serverTask = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync();
            await releaseServer.Task;
        });

        try
        {
            var transport = new UnitySocketTransport(NullLogger.Instance);

            string? response = await transport.SendCommandWithTimeoutAsync(port, Path.GetTempPath(), "WAIT", TimeSpan.FromMilliseconds(100));

            Assert.Null(response);
        }
        finally
        {
            releaseServer.TrySetResult();
            listener.Stop();
            await serverTask;
        }
    }

    [Fact]
    public async Task OperationPoller_PollOperationUntilTerminalAsync_ReadsResultFile()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "unity_poller_test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        string resultFile = Path.Combine(tempDir, "result.json");
        string opFile = Path.Combine(tempDir, "op.json");

        var pathResolver = new UnityPathResolver(tempDir);
        var pm = new UnityProcessManager(pathResolver, NullLogger<UnityProcessManager>.Instance);
        var transport = new UnitySocketTransport(NullLogger.Instance);
        var poller = new OperationPoller(pm, pathResolver, transport, NullLogger.Instance);

        string opId = "test_op_123";

        // Write terminal result file
        File.WriteAllText(resultFile, $"{{\"operationId\":\"{opId}\",\"success\":true,\"message\":\"Completed successfully\"}}");

        var spec = new OperationPollingSpec<UnityOperationResult>
        {
            OperationId = opId,
            Kind = "test",
            ResultFilePath = resultFile,
            IsMatch = r => r.OperationId == opId,
            PollCommand = $"POLL {opId}",
            PollIntervalMs = 50
        };

        var result = await poller.PollOperationUntilTerminalAsync(spec, CancellationToken.None);

        Assert.NotNull(result);
        Assert.True(result.Success);
        Assert.Equal(opId, result.OperationId);
        Assert.Equal("Completed successfully", result.Message);

        try { Directory.Delete(tempDir, true); } catch { }
    }

    [Fact]
    public async Task OperationPoller_PollOperationUntilTerminalAsync_WhenOnResultFoundThrows_PreservesResultFile()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "unity_poller_preserve_" + Guid.NewGuid().ToString("N"));
        var pathResolver = new UnityPathResolver(tempDir);
        string opId = "op_throw_" + Guid.NewGuid().ToString("N");
        string resultFile = pathResolver.GetResultFilePath(UnityOperationKind.Eval, opId);
        Directory.CreateDirectory(Path.GetDirectoryName(resultFile)!);
        File.WriteAllText(resultFile, $"{{\"operationId\":\"{opId}\",\"success\":true,\"message\":\"Completed\"}}");

        try
        {
            var pm = new StubProcessManager(pathResolver);
            var transport = new StubSocketTransport("READY");
            var poller = new OperationPoller(pm, pathResolver, transport, NullLogger.Instance);

            var spec = new OperationPollingSpec<UnityOperationResult>
            {
                OperationId = opId,
                Kind = "eval",
                ResultFilePath = resultFile,
                IsMatch = r => r.OperationId == opId,
                PollCommand = $"POLL_EVAL {opId}",
                PollIntervalMs = 50,
                OnResultFound = _ => throw new InvalidOperationException("Simulated callback failure")
            };

            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                poller.PollOperationUntilTerminalAsync(spec, CancellationToken.None));

            Assert.True(File.Exists(resultFile), "Result file must be preserved when OnResultFound throws.");
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    [Fact]
    public void OperationPoller_CalculatePollDelay_AdaptiveProgression_BacksOffAndCapsAtPollInterval()
    {
        var spec = new OperationPollingSpec<UnityOperationResult>
        {
            OperationId = "op1",
            ResultFilePath = "dummy",
            IsMatch = _ => true,
            PollCommand = "POLL op1",
            PollIntervalMs = 500,
            AdaptivePolling = true
        };

        Assert.Equal(10, OperationPoller.CalculatePollDelay(spec, 0));
        Assert.Equal(25, OperationPoller.CalculatePollDelay(spec, 1));
        Assert.Equal(50, OperationPoller.CalculatePollDelay(spec, 2));
        Assert.Equal(100, OperationPoller.CalculatePollDelay(spec, 3));
        Assert.Equal(250, OperationPoller.CalculatePollDelay(spec, 4));
        Assert.Equal(500, OperationPoller.CalculatePollDelay(spec, 5));
        Assert.Equal(500, OperationPoller.CalculatePollDelay(spec, 10));
    }

    [Fact]
    public void OperationPoller_CalculatePollDelay_LowIntervalCap_ClampsAdaptiveValues()
    {
        var spec = new OperationPollingSpec<UnityOperationResult>
        {
            OperationId = "op1",
            ResultFilePath = "dummy",
            IsMatch = _ => true,
            PollCommand = "POLL op1",
            PollIntervalMs = 40,
            AdaptivePolling = true
        };

        Assert.Equal(10, OperationPoller.CalculatePollDelay(spec, 0));
        Assert.Equal(25, OperationPoller.CalculatePollDelay(spec, 1));
        Assert.Equal(40, OperationPoller.CalculatePollDelay(spec, 2));
        Assert.Equal(40, OperationPoller.CalculatePollDelay(spec, 3));
    }

    [Fact]
    public void OperationPoller_CalculatePollDelay_AdaptiveDisabled_AlwaysReturnsPollInterval()
    {
        var spec = new OperationPollingSpec<UnityOperationResult>
        {
            OperationId = "op1",
            ResultFilePath = "dummy",
            IsMatch = _ => true,
            PollCommand = "POLL op1",
            PollIntervalMs = 500,
            AdaptivePolling = false
        };

        Assert.Equal(500, OperationPoller.CalculatePollDelay(spec, 0));
        Assert.Equal(500, OperationPoller.CalculatePollDelay(spec, 1));
        Assert.Equal(500, OperationPoller.CalculatePollDelay(spec, 2));
    }

    [Fact]
    public void DiagnosticFormatter_SanitizeTestStackTrace_SyncTestWithReflectionPlumbing_PreservesUserCodeAndStripsPlumbing()
    {
        var formatter = new DiagnosticFormatter();
        string rawTrace = string.Join(Environment.NewLine, new[]
        {
            "  at MyProject.Engine.Compute () [0x00010] in C:\\Engine.cs:10",
            "  at MyProject.Tests.PlayerTests.MoveTest () [0x00025] in C:\\PlayerTests.cs:42",
            "  at (wrapper managed-to-native) System.Reflection.RuntimeMethodInfo.InternalInvoke(System.Reflection.RuntimeMethodInfo,object,object[],System.Exception&)",
            "  at System.Reflection.RuntimeMethodInfo.Invoke (System.Object obj, System.Reflection.BindingFlags invokeAttr, System.Reflection.Binder binder, System.Object[] parameters, System.Globalization.CultureInfo culture) [0x0006a] in <...>:0",
            "  at System.Reflection.MethodBase.Invoke (System.Object obj, System.Object[] parameters) [0x00000] in <...>:0",
            "  at NUnit.Framework.Internal.Commands.TestMethodCommand.Execute (NUnit.Framework.Internal.TestExecutionContext context) [0x0001c] in <...>:0",
            "  at UnityEditor.TestTools.TestRunner.EditorEnumeratorTestWorkItem.Execute () [0x0003b] in <...>:0",
            "  at UnityEditor.TestTools.TestRunner.TestWorkItem.PerformWork () [0x00000] in <...>:0"
        });

        string sanitized = formatter.SanitizeTestStackTrace(rawTrace);

        Assert.Contains("MyProject.Engine.Compute", sanitized);
        Assert.Contains("MyProject.Tests.PlayerTests.MoveTest", sanitized);
        Assert.DoesNotContain("System.Reflection", sanitized);
        Assert.DoesNotContain("TestMethodCommand", sanitized);
        Assert.DoesNotContain("EditorEnumeratorTestWorkItem", sanitized);
    }

    [Fact]
    public void DiagnosticFormatter_SanitizeTestStackTrace_UserCodeUsesReflection_DoesNotCreateFalsePositive()
    {
        var formatter = new DiagnosticFormatter();
        string rawTrace = string.Join(Environment.NewLine, new[]
        {
            "  at System.Reflection.MethodBase.Invoke (System.Object obj, System.Object[] parameters) [0x00000] in <...>:0",
            "  at MyProject.ReflectionHelper.Call (System.String name) [0x00005] in C:\\ReflectionHelper.cs:15",
            "  at MyProject.Tests.PlayerTests.MoveTest () [0x00025] in C:\\PlayerTests.cs:42",
            "  at (wrapper managed-to-native) System.Reflection.RuntimeMethodInfo.InternalInvoke(System.Reflection.RuntimeMethodInfo,object,object[],System.Exception&)",
            "  at System.Reflection.RuntimeMethodInfo.Invoke (System.Object obj, System.Reflection.BindingFlags invokeAttr, System.Reflection.Binder binder, System.Object[] parameters, System.Globalization.CultureInfo culture) [0x0006a] in <...>:0",
            "  at NUnit.Framework.Internal.Commands.TestMethodCommand.Execute (NUnit.Framework.Internal.TestExecutionContext context) [0x0001c] in <...>:0"
        });

        string sanitized = formatter.SanitizeTestStackTrace(rawTrace);

        // User reflection and user code must be preserved in full
        Assert.Contains("System.Reflection.MethodBase.Invoke", sanitized);
        Assert.Contains("MyProject.ReflectionHelper.Call", sanitized);
        Assert.Contains("MyProject.Tests.PlayerTests.MoveTest", sanitized);

        // Framework runner reflection and commands must be stripped
        Assert.DoesNotContain("InternalInvoke", sanitized);
        Assert.DoesNotContain("TestMethodCommand", sanitized);
    }

    [Fact]
    public void DiagnosticFormatter_SanitizeTestStackTrace_CoroutineTest_StripsRunnerPlumbing()
    {
        var formatter = new DiagnosticFormatter();
        string rawTrace = string.Join(Environment.NewLine, new[]
        {
            "  at UnityEngine.Assertions.Assert.AreEqual[T] (T expected, T actual) [0x00000] in <...>:0",
            "  at MyProject.Player.Move (UnityEngine.Vector3 dir) [0x00010] in C:\\Player.cs:25",
            "  at MyProject.Tests.PlayerTests+<MoveOverTime>d__1.MoveNext () [0x00030] in C:\\PlayerTests.cs:51",
            "  at UnityEngine.TestTools.EnumerableTestMethodCommand.AdvanceEnumerator (System.Collections.IEnumerator enumerator) [0x00010] in <...>:0",
            "  at UnityEditor.TestTools.TestRunner.EditorEnumeratorTestWorkItem.Execute () [0x0003b] in <...>:0"
        });

        string sanitized = formatter.SanitizeTestStackTrace(rawTrace);

        Assert.Contains("UnityEngine.Assertions.Assert.AreEqual", sanitized);
        Assert.Contains("MyProject.Player.Move", sanitized);
        Assert.Contains("MyProject.Tests.PlayerTests+<MoveOverTime>d__1.MoveNext", sanitized);
        Assert.DoesNotContain("EnumerableTestMethodCommand", sanitized);
        Assert.DoesNotContain("EditorEnumeratorTestWorkItem", sanitized);
    }

    [Fact]
    public void DiagnosticFormatter_SanitizeTestStackTrace_AsyncTaskTest_StripsRunnerPlumbing()
    {
        var formatter = new DiagnosticFormatter();
        string rawTrace = string.Join(Environment.NewLine, new[]
        {
            "  at MyProject.Service.CallAsync () [0x00010] in C:\\Service.cs:30",
            "  at MyProject.Tests.ServiceTests+<MyAsyncTest>d__0.MoveNext () [0x00020] in C:\\ServiceTests.cs:40",
            "  at UnityEngine.TestTools.TaskTestMethodCommand.ExecuteEnumerable (NUnit.Framework.Internal.ITestExecutionContext context) [0x00015] in <...>:0",
            "  at UnityEditor.TestTools.TestRunner.EditorEnumeratorTestWorkItem.Execute () [0x0003b] in <...>:0"
        });

        string sanitized = formatter.SanitizeTestStackTrace(rawTrace);

        Assert.Contains("MyProject.Service.CallAsync", sanitized);
        Assert.Contains("MyProject.Tests.ServiceTests+<MyAsyncTest>d__0.MoveNext", sanitized);
        Assert.DoesNotContain("TaskTestMethodCommand", sanitized);
        Assert.DoesNotContain("EditorEnumeratorTestWorkItem", sanitized);
    }

    [Fact]
    public void DiagnosticFormatter_SanitizeTestStackTrace_DirectAssertFailureInTestMethod_KeepsOnlyTestMethod()
    {
        var formatter = new DiagnosticFormatter();
        string rawTrace = string.Join(Environment.NewLine, new[]
        {
            "  at MyProject.Tests.PlayerTests.DirectFailTest () [0x00001] in C:\\PlayerTests.cs:20",
            "  at (wrapper managed-to-native) System.Reflection.RuntimeMethodInfo.InternalInvoke(System.Reflection.RuntimeMethodInfo,object,object[],System.Exception&)",
            "  at NUnit.Framework.Internal.Commands.TestMethodCommand.Execute (NUnit.Framework.Internal.TestExecutionContext context) [0x0001c] in <...>:0"
        });

        string sanitized = formatter.SanitizeTestStackTrace(rawTrace);

        Assert.Equal("  at MyProject.Tests.PlayerTests.DirectFailTest () [0x00001] in C:\\PlayerTests.cs:20", sanitized);
    }

    [Fact]
    public void DiagnosticFormatter_SanitizeTestStackTrace_NoFrameworkMarker_ReturnsOriginalStackTrace()
    {
        var formatter = new DiagnosticFormatter();
        string customTrace = "  at SomeCustomTool.Run ()\r\n  at SomeOtherTool.Start ()";

        string sanitized = formatter.SanitizeTestStackTrace(customTrace);

        Assert.Equal(customTrace, sanitized);
    }

    [Fact]
    public void DiagnosticFormatter_SanitizeTestStackTrace_NullOrEmpty_ReturnsEmpty()
    {
        var formatter = new DiagnosticFormatter();

        Assert.Equal(string.Empty, formatter.SanitizeTestStackTrace(null));
        Assert.Equal(string.Empty, formatter.SanitizeTestStackTrace(""));
        Assert.Equal(string.Empty, formatter.SanitizeTestStackTrace("   \r\n  "));
    }

    [Fact]
    public void UnityTestRunResult_InterruptedSetter_SettingTrue_SetsResultStateToInterrupted()
    {
        var result = new UnityTestRunResult
        {
            Success = true,
            ResultState = "Passed"
        };

        result.Interrupted = true;

        Assert.True(result.Interrupted);
        Assert.Equal("Interrupted", result.ResultState);
    }

    [Fact]
    public void UnityTestRunResult_InterruptedSetter_SettingFalse_WhenInterruptedAndSuccess_RestoresPassed()
    {
        var result = new UnityTestRunResult
        {
            Success = true,
            FailCount = 0,
            ResultState = "Interrupted"
        };

        Assert.True(result.Interrupted);

        result.Interrupted = false;

        Assert.False(result.Interrupted);
        Assert.Equal("Passed", result.ResultState);
    }

    [Fact]
    public void UnityTestRunResult_InterruptedSetter_SettingFalse_WhenInterruptedAndFailCount_RestoresFailed()
    {
        var result = new UnityTestRunResult
        {
            Success = false,
            FailCount = 2,
            ResultState = "Interrupted"
        };

        Assert.True(result.Interrupted);

        result.Interrupted = false;

        Assert.False(result.Interrupted);
        Assert.Equal("Failed", result.ResultState);
    }

    [Fact]
    public void UnityTestRunResult_InterruptedSetter_SettingFalse_WhenInterruptedAndNoFailures_ClearsResultState()
    {
        var result = new UnityTestRunResult
        {
            Success = false,
            FailCount = 0,
            ResultState = "Interrupted"
        };

        Assert.True(result.Interrupted);

        result.Interrupted = false;

        Assert.False(result.Interrupted);
        Assert.Equal(string.Empty, result.ResultState);
    }

    [Fact]
    public void UnityTestRunResult_InterruptedSetter_SettingFalse_WhenNotInterrupted_PreservesOriginalResultState()
    {
        var result = new UnityTestRunResult
        {
            Success = true,
            ResultState = "Passed"
        };

        result.Interrupted = false;

        Assert.False(result.Interrupted);
        Assert.Equal("Passed", result.ResultState);
    }

    [Fact]
    public void UnityTestRunResult_InterruptedSetter_ViaIOperationResultInterface_MaintainsContractSymmetry()
    {
        IOperationResult result = new UnityTestRunResult
        {
            Success = true,
            ResultState = "Passed"
        };

        result.Interrupted = true;
        Assert.True(result.Interrupted);

        result.Interrupted = false;
        Assert.False(result.Interrupted);
        Assert.Equal("Passed", ((UnityTestRunResult)result).ResultState);
    }

    [Theory]
    [InlineData("ERROR: Missing argument", "Missing argument")]
    [InlineData("ERROR:Missing", "Missing")]
    [InlineData("ERROR Missing argument", "Missing argument")]
    [InlineData("ERROR", "")]
    [InlineData("FAILURE: Runner failed", "Runner failed")]
    [InlineData("FAILURE:Runner", "Runner")]
    [InlineData("FAILURE Runner failed", "Runner failed")]
    [InlineData("FAILURE", "")]
    [InlineData("SUCCESS All tests passed", "All tests passed")]
    [InlineData("SUCCESS:All tests passed", "All tests passed")]
    [InlineData("SUCCESS", "")]
    [InlineData("INTERRUPTION Test was cancelled", "Test was cancelled")]
    [InlineData("INTERRUPTION: Test was cancelled", "Test was cancelled")]
    [InlineData("INTERRUPTION", "")]
    [InlineData("Compilation failed for some reason", "Compilation failed for some reason")]
    [InlineData("Some random text with multiple words", "Some random text with multiple words")]
    public void UnityClient_StripStatusPrefix_StripsAllPrefixVariants(string input, string expected)
    {
        string actual = ProtocolCodec.StripStatusPrefix(input);
        Assert.Equal(expected, actual);
    }

    [Theory]
    [InlineData("INTERRUPTION: Domain reload", "Domain reload")]
    [InlineData("INTERRUPTION:Domain reload", "Domain reload")]
    [InlineData("INTERRUPTION Domain reload", "Domain reload")]
    [InlineData("INTERRUPTION: Line 1\\nLine 2", "Line 1\nLine 2")]
    [InlineData("INTERRUPTION", "Operation interrupted.")]
    [InlineData("INTERRUPTION:", "Operation interrupted.")]
    [InlineData("INTERRUPTION:   ", "Operation interrupted.")]
    public void ProtocolCodec_TryCreateImmediateTerminalResult_HandlesInterruptionVariants(string response, string expectedMessage)
    {
        var result = ProtocolCodec.TryCreateImmediateTerminalResult<UnityOperationResult>(response, "op_int_1");

        Assert.NotNull(result);
        Assert.Equal("op_int_1", result!.OperationId);
        Assert.False(result.Success);
        Assert.True(result.Interrupted);
        Assert.Equal(expectedMessage, result.Message);
    }

    [Fact]
    public async Task OperationPoller_PollOperationUntilTerminalAsync_WhenSocketReturnsErrorWithColon_StripsPrefixAndUnescapes()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "poller_err_test_" + Guid.NewGuid().ToString("N"));
        var pathResolver = new UnityPathResolver(tempDir);
        var mockPm = new StubProcessManager(pathResolver);
        var mockTransport = new StubSocketTransport("ERROR: Something failed\\nDetails at line 10\\tCode 42");
        var poller = new OperationPoller(mockPm, pathResolver, mockTransport, NullLogger.Instance);

        var spec = new OperationPollingSpec<UnityOperationResult>
        {
            OperationId = "op_err_1",
            Kind = "test",
            ResultFilePath = Path.Combine(tempDir, "nonexistent.json"),
            IsMatch = r => r.OperationId == "op_err_1",
            PollCommand = "POLL op_err_1"
        };

        var result = await poller.PollOperationUntilTerminalAsync(spec, CancellationToken.None);

        Assert.False(result.Success);
        Assert.DoesNotContain("ERROR", result.Message);
        Assert.Equal("Something failed\nDetails at line 10\tCode 42", result.Message);
    }

    [Fact]
    public async Task OperationPoller_PollOperationUntilTerminalAsync_WhenSocketReturnsErrorWithoutColon_StripsPrefixAndUnescapes()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "poller_err_test_" + Guid.NewGuid().ToString("N"));
        var pathResolver = new UnityPathResolver(tempDir);
        var mockPm = new StubProcessManager(pathResolver);
        var mockTransport = new StubSocketTransport("ERROR Runner crashed\\nFatal exception");
        var poller = new OperationPoller(mockPm, pathResolver, mockTransport, NullLogger.Instance);

        var spec = new OperationPollingSpec<UnityOperationResult>
        {
            OperationId = "op_err_2",
            Kind = "test",
            ResultFilePath = Path.Combine(tempDir, "nonexistent.json"),
            IsMatch = r => r.OperationId == "op_err_2",
            PollCommand = "POLL op_err_2"
        };

        var result = await poller.PollOperationUntilTerminalAsync(spec, CancellationToken.None);

        Assert.False(result.Success);
        Assert.DoesNotContain("ERROR", result.Message);
        Assert.Equal("Runner crashed\nFatal exception", result.Message);
    }

    [Fact]
    public async Task OperationPoller_PollOperationUntilTerminalAsync_WhenSocketReturnsBareError_ReturnsEmptyMessage()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "poller_err_test_" + Guid.NewGuid().ToString("N"));
        var pathResolver = new UnityPathResolver(tempDir);
        var mockPm = new StubProcessManager(pathResolver);
        var mockTransport = new StubSocketTransport("ERROR");
        var poller = new OperationPoller(mockPm, pathResolver, mockTransport, NullLogger.Instance);

        var spec = new OperationPollingSpec<UnityOperationResult>
        {
            OperationId = "op_err_3",
            Kind = "test",
            ResultFilePath = Path.Combine(tempDir, "nonexistent.json"),
            IsMatch = r => r.OperationId == "op_err_3",
            PollCommand = "POLL op_err_3"
        };

        var result = await poller.PollOperationUntilTerminalAsync(spec, CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal(string.Empty, result.Message);
    }

    [Fact]
    public void UnityClient_WithCustomOptions_SetsPropertiesProperly()
    {
        string projectRoot = Path.Combine(Path.GetTempPath(), "unity_client_opts_" + Guid.NewGuid().ToString("N"));
        var resolver = new UnityPathResolver(projectRoot);
        var pm = new StubProcessManager(resolver);
        var options = new UnityClientOptions(PollIntervalMs: 123);
        using var client = new UnityClient(pm, NullLogger<UnityClient>.Instance, options: options);

        Assert.Equal(123, ((IUnityClient)client).PollIntervalMs);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UnityClient_Dispose_DisposesOwnedOperationPollerAndIsIdempotent(bool useShortConstructor)
    {
        string projectRoot = Path.Combine(Path.GetTempPath(), "unity_client_dispose_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(projectRoot);
        try
        {
            var resolver = new UnityPathResolver(projectRoot);
            var pm = new StubProcessManager(resolver);
            var client = useShortConstructor
                ? new UnityClient(pm, NullLogger<UnityClient>.Instance)
                : new UnityClient(pm, resolver, NullLogger<UnityClient>.Instance);

            var ownedPoller = Assert.IsType<OperationPoller>(client.Poller);
            string resultFilePath = Path.Combine(projectRoot, "result.json");
            using (var waiter = ownedPoller.WatcherPool.CreateWaiter(resultFilePath))
            {
                Assert.True(waiter.IsWatching);
                Assert.Equal(1, ownedPoller.WatcherPool.ActiveWatcherCount);

                client.Dispose();
                client.Dispose();
            }

            Assert.Equal(0, ownedPoller.WatcherPool.ActiveWatcherCount);
            using var afterDisposeWaiter = ownedPoller.WatcherPool.CreateWaiter(resultFilePath);
            Assert.False(afterDisposeWaiter.IsWatching);
        }
        finally
        {
            try { Directory.Delete(projectRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public void UnityClient_Dispose_DoesNotDisposeInjectedOperationPoller()
    {
        string projectRoot = Path.Combine(Path.GetTempPath(), "unity_client_injected_" + Guid.NewGuid().ToString("N"));
        var resolver = new UnityPathResolver(projectRoot);
        var pm = new StubProcessManager(resolver);
        var injectedPoller = new DisposableSpyOperationPoller();

        var client = new UnityClient(
            pm,
            resolver,
            NullLogger<UnityClient>.Instance,
            operationPoller: injectedPoller);

        Assert.Same(injectedPoller, client.Poller);

        client.Dispose();
        client.Dispose();

        Assert.Equal(0, injectedPoller.DisposeCount);
    }

    private sealed class DisposableSpyOperationPoller : IOperationPoller, IDisposable
    {
        public int DisposeCount { get; private set; }

        public Task<TResult> PollOperationUntilTerminalAsync<TResult>(
            OperationPollingSpec<TResult> spec,
            CancellationToken cancellationToken) where TResult : class, IOperationResult, new() =>
            throw new NotSupportedException();

        public Task CancelOperationAsync(string opId, string kind, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public void Dispose() => DisposeCount++;
    }

    [Fact]
    public void UnityProcessManager_ConstructorInjection_InitializesDelegates()
    {
        string projectRoot = Path.Combine(Path.GetTempPath(), "unity_pm_inject_" + Guid.NewGuid().ToString("N"));
        var resolver = new UnityPathResolver(projectRoot);
        using var dummyProc = System.Diagnostics.Process.GetCurrentProcess();
        var pm = new UnityProcessManager(
            resolver,
            NullLogger<UnityProcessManager>.Instance,
            processProvider: () => new[] { dummyProc },
            processStarter: _ => dummyProc);

        Assert.NotNull(pm.ProcessProvider);
        Assert.NotNull(pm.ProcessStarter);
        Assert.Same(dummyProc, pm.ProcessProvider()[0]);
        Assert.Same(dummyProc, pm.ProcessStarter(new System.Diagnostics.ProcessStartInfo()));
    }

    [Fact]
    public async Task OperationPoller_WhenSocketResponds_DoesNotScanProcesses()
    {
        string projectRoot = Path.Combine(Path.GetTempPath(), "unity_poller_proc_test_" + Guid.NewGuid().ToString("N"));
        try
        {
            var resolver = new UnityPathResolver(projectRoot);
            var pm = new CountingProcessManager(resolver);
            var transport = new StubSocketTransport("SUCCESS {\"OperationId\":\"op123\",\"Success\":true,\"Message\":\"Done\"}");
            var poller = new OperationPoller(pm, resolver, transport);

            var spec = new OperationPollingSpec<UnityOperationResult>
            {
                OperationId = "op123",
                PollCommand = "POLL op123",
                ResultFilePath = Path.Combine(projectRoot, "result.json"),
                IsMatch = r => r.OperationId == "op123",
                PollIntervalMs = 50,
                RequireDurableResult = false
            };

            var result = await poller.PollOperationUntilTerminalAsync(spec, CancellationToken.None);

            Assert.True(result.Success);
            Assert.Equal(0, pm.IsUnityRunningCallCount);
        }
        finally
        {
            try { Directory.Delete(projectRoot, true); } catch { }
        }
    }

    [Fact]
    public async Task OperationPoller_WhenSocketFails_ChecksProcessLiveness()
    {
        string projectRoot = Path.Combine(Path.GetTempPath(), "unity_poller_fail_test_" + Guid.NewGuid().ToString("N"));
        try
        {
            var resolver = new UnityPathResolver(projectRoot);
            var pm = new CountingProcessManager(resolver, isRunning: false);
            var transport = new StubSocketTransport(null);
            var poller = new OperationPoller(pm, resolver, transport);

            var spec = new OperationPollingSpec<UnityOperationResult>
            {
                OperationId = "op456",
                PollCommand = "POLL op456",
                ResultFilePath = Path.Combine(projectRoot, "result.json"),
                IsMatch = r => r.OperationId == "op456",
                PollIntervalMs = 50,
                RequireDurableResult = false
            };

            var result = await poller.PollOperationUntilTerminalAsync(spec, CancellationToken.None);

            Assert.False(result.Success);
            Assert.True(result.Interrupted);
            Assert.Contains("exited unexpectedly", result.Message);
            Assert.True(pm.IsUnityRunningCallCount >= 1);
        }
        finally
        {
            try { Directory.Delete(projectRoot, true); } catch { }
        }
    }

    [Fact]
    public async Task OperationPoller_WhenSocketFailsDuringTestRun_SetsInterruptedAndResultState()
    {
        string projectRoot = Path.Combine(Path.GetTempPath(), "unity_poller_test_fail_" + Guid.NewGuid().ToString("N"));
        try
        {
            var resolver = new UnityPathResolver(projectRoot);
            var pm = new CountingProcessManager(resolver, isRunning: false);
            var transport = new StubSocketTransport(null);
            var poller = new OperationPoller(pm, resolver, transport);

            var spec = new OperationPollingSpec<UnityTestRunResult>
            {
                OperationId = "op_test_exit",
                OperationDisplayName = "test run",
                PollCommand = "POLL op_test_exit",
                ResultFilePath = Path.Combine(projectRoot, "result.json"),
                IsMatch = r => r.OperationId == "op_test_exit",
                PollIntervalMs = 50,
                RequireDurableResult = true
            };

            var result = await poller.PollOperationUntilTerminalAsync(spec, CancellationToken.None);

            Assert.False(result.Success);
            Assert.True(result.Interrupted);
            Assert.Equal("Interrupted", result.ResultState);
            Assert.Contains("exited unexpectedly", result.Message);
        }
        finally
        {
            try { Directory.Delete(projectRoot, true); } catch { }
        }
    }

    [Fact]
    public async Task OperationPoller_CustomResponseHandler_ReturnsResultImmediatelyAndCleansUp()
    {
        string projectRoot = Path.Combine(Path.GetTempPath(), "unity_poller_custom_test_" + Guid.NewGuid().ToString("N"));
        string resultFile = Path.Combine(projectRoot, "unity_refresh_op789.json");
        Directory.CreateDirectory(projectRoot);
        try
        {
            File.WriteAllText(resultFile, "{\"OperationId\":\"op789\",\"Success\":true,\"Message\":\"Settled\"}");
            var resolver = new UnityPathResolver(projectRoot);
            var pm = new StubProcessManager(resolver);
            var transport = new StubSocketTransport("READY");
            var poller = new OperationPoller(pm, resolver, transport);

            bool onResultFoundCalled = false;
            var spec = new OperationPollingSpec<UnityRefreshResult>
            {
                OperationId = "op789",
                PollCommand = "POLL_REFRESH op789",
                ResultFilePath = resultFile,
                IsMatch = r => r.OperationId == "op789",
                PollIntervalMs = 500,
                CustomResponseHandler = (resp, ct) =>
                {
                    if (resp == "READY")
                    {
                        var read = OperationPoller.TryReadJsonFile<UnityRefreshResult>(resultFile, r => r.OperationId == "op789");
                        return Task.FromResult(read);
                    }
                    return Task.FromResult<UnityRefreshResult?>(null);
                },
                OnResultFound = r =>
                {
                    onResultFoundCalled = true;
                    return r;
                }
            };

            var result = await poller.PollOperationUntilTerminalAsync(spec, CancellationToken.None);

            Assert.True(result.Success);
            Assert.True(onResultFoundCalled);
            Assert.False(File.Exists(resultFile)); // Operation-scoped file was deleted
        }
        finally
        {
            try { Directory.Delete(projectRoot, true); } catch { }
        }
    }

    [Fact]
    public void UnityProcessManager_CommandLineTargetsProject_MatchesRelativeProjectPathFromTargetWorkingDirectory()
    {
        string projectRoot = Directory.GetCurrentDirectory();
        var resolver = new UnityPathResolver(projectRoot);
        var pm = new UnityProcessManager(resolver, NullLogger<UnityProcessManager>.Instance)
        {
            LinuxProcessCwdProvider = _ => projectRoot
        };

        // Standard absolute matching
        Assert.True(pm.CommandLineTargetsProject($"Unity.exe -projectPath \"{projectRoot}\" -batchmode"));

        // Relative matching requires verified target process working directory.
        Assert.True(pm.CommandLineTargetsProject("Unity.exe -projectPath . -batchmode", 123));
        Assert.True(pm.CommandLineTargetsProject("Unity.exe -projectPath ./ -batchmode", 123));
        Assert.True(pm.CommandLineTargetsProject("Unity.exe -projectPath=\".\" -batchmode", 123));

        // Unrelated project
        Assert.False(pm.CommandLineTargetsProject("Unity.exe -projectPath \"C:/Other/Project\" -batchmode"));
    }

    [Fact]
    public void UnityProcessManager_TryExtractProjectPathArgument_ParsesVariousFormats()
    {
        Assert.True(UnityProcessCommandLineReader.TryExtractProjectPathArgument("-batchmode -projectPath /foo/bar -nographics", out var path1));
        Assert.Equal("/foo/bar", path1);

        Assert.True(UnityProcessCommandLineReader.TryExtractProjectPathArgument("-batchmode -projectPath=\"/foo/bar\" -nographics", out var path2));
        Assert.Equal("/foo/bar", path2);

        Assert.True(UnityProcessCommandLineReader.TryExtractProjectPathArgument("Unity\0-batchmode\0-projectPath\0.\0-nographics", out var path3));
        Assert.Equal(".", path3);

        Assert.False(UnityProcessCommandLineReader.TryExtractProjectPathArgument("-batchmode -nographics", out _));
    }

    private sealed class CountingProcessManager : IUnityProcessManager
    {
        private readonly bool _isRunning;
        public int IsUnityRunningCallCount { get; private set; }
        public IUnityPathResolver PathResolver { get; }
        public IUnityExecutableLocator ExecutableLocator => throw new NotImplementedException();
        public CountingProcessManager(IUnityPathResolver pathResolver, bool isRunning = true)
        {
            PathResolver = pathResolver;
            _isRunning = isRunning;
        }
        public bool IsUnityRunning(out int? processId)
        {
            IsUnityRunningCallCount++;
            processId = _isRunning ? 1234 : null;
            return _isRunning;
        }
        public string GetUnityMode(int? pid = null) => "Batchmode";
        public int ReadPortFile() => 12345;
        public void InvalidatePortCache(int failedPort = 0) { }
        public Task EnsureUnityRunningAsync(IProgress<ProgressNotificationValue>? progress = null, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<bool> StopUnityAsync(bool force = false, CancellationToken cancellationToken = default) => Task.FromResult(true);
        public void PurgeOperationState() { }
    }

    [Fact]
    public async Task OperationPoller_CancelOperationAsync_PassesCancellationTokenToTransport()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "poller_cancel_test_" + Guid.NewGuid().ToString("N"));
        var pathResolver = new UnityPathResolver(tempDir);
        var mockPm = new StubProcessManager(pathResolver);
        var mockTransport = new StubSocketTransport("CANCELLED");
        var poller = new OperationPoller(mockPm, pathResolver, mockTransport, NullLogger.Instance);

        using var cts = new CancellationTokenSource();
        await poller.CancelOperationAsync("op_test_cancel", "test", cts.Token);

        Assert.Equal("CANCEL_OPERATION op_test_cancel", mockTransport.LastCommand);
        Assert.Equal(cts.Token, mockTransport.LastCancellationToken);
    }

    [Fact]
    public async Task OperationPoller_PollOperationUntilTerminalAsync_WhenCanceled_PassesCancellationTokenNoneToCancel()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "poller_cancel_on_abort_" + Guid.NewGuid().ToString("N"));
        var pathResolver = new UnityPathResolver(tempDir);
        var mockPm = new StubProcessManager(pathResolver);
        var mockTransport = new StubSocketTransport("CANCELLED");
        var poller = new OperationPoller(mockPm, pathResolver, mockTransport, NullLogger.Instance);

        var spec = new OperationPollingSpec<UnityOperationResult>
        {
            OperationId = "op_abort_1",
            Kind = "test",
            ResultFilePath = Path.Combine(tempDir, "nonexistent.json"),
            IsMatch = r => r.OperationId == "op_abort_1",
            PollCommand = "POLL op_abort_1",
            PollIntervalMs = 10
        };

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => poller.PollOperationUntilTerminalAsync(spec, cts.Token));

        Assert.Equal("CANCEL_OPERATION op_abort_1", mockTransport.LastCommand);
        Assert.Equal(CancellationToken.None, mockTransport.LastCancellationToken);
    }

    private sealed class StubSocketTransport : IUnitySocketTransport
    {
        private readonly string? _response;
        public string? LastCommand { get; private set; }
        public CancellationToken LastCancellationToken { get; private set; }

        public StubSocketTransport(string? response) => _response = response;
        public Task<string?> SendCommandAsync(int port, string projectRoot, string command, int timeoutSeconds = 10, CancellationToken cancellationToken = default)
        {
            LastCommand = command;
            LastCancellationToken = cancellationToken;
            return Task.FromResult(_response);
        }
        public Task<bool> IsSocketReadyAsync(int port, string projectRoot, int timeoutSeconds = 2, CancellationToken cancellationToken = default) => Task.FromResult(true);
    }
}
