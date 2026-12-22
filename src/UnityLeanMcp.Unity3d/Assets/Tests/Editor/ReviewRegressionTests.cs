using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using NUnit.Framework;
using NUnit.Framework.Interfaces;
using UnityEditor;
using UnityEditor.TestTools.TestRunner.Api;
using UnityEngine;
using UnityEngine.TestTools;
using UnityLeanMcp;

namespace UnityLeanMcpTests
{
    public class ReviewRegressionTests
    {
        [Test]
        public void WorkerTestCancellationAvoidsNativeStateUntilMainThreadPersistence()
        {
            using (var scope = new IsolatedOperation(OperationKinds.Test))
            {
                var state = new UnityTestRunState { runId = scope.Id, status = OperationStatus.Running };
                File.WriteAllText(UnityLeanMcpPaths.TestRunningFile, JsonUtility.ToJson(state));
                RunTestsHandler.ClearCachedRunState();
                string owner = SessionState.GetString("UnityLeanMcp_ActiveOp", "");
                Exception failure = null;
                OperationCancelResult result = OperationCancelResult.NotFound;
                var worker = new System.Threading.Thread(() =>
                {
                    try { result = RunTestsHandler.CancelActiveTestRun(scope.Id); }
                    catch (Exception ex) { failure = ex; }
                });
                worker.Start();
                worker.Join();

                Assert.That(failure, Is.Null);
                Assert.That(result, Is.EqualTo(OperationCancelResult.Cancelling));
                Assert.That(SessionState.GetString("UnityLeanMcp_ActiveOp", ""), Is.EqualTo(owner));
                Assert.That(RunTestsHandler.IsCancellationRequested(scope.Id), Is.True);
                UnityCommandGate.PersistCancellationRequest();
                Assert.That(SessionState.GetString("UnityLeanMcp_ActiveOp", ""), Does.Contain(OperationStatus.Cancelling));
                // Do not run the queued cancellation callback against the test runner
                // executing this regression. Scope disposal restores its ownership.
            }
        }

        [TestCase("eval")]
        [TestCase("test")]
        [TestCase("refresh")]
        [TestCase("recompile")]
        public void CancelBeforeAdmissionPreventsMainThreadDispatchAndSameIdRetries(string kind)
        {
            using (var scope = new IsolatedOperation(kind))
            {
                UnityCommandGate.Complete(scope.Id);
                using (var cancelStream = new MemoryStream())
                using (var cancelWriter = new StreamWriter(cancelStream) { AutoFlush = true })
                    CancelOperationHandler.CancelActiveOperation(scope.Id, cancelWriter);
                ICommandHandler handler = kind == "eval" ? (ICommandHandler)new EvalHandler() :
                    kind == "test" ? new RunTestsHandler() : kind == "refresh" ?
                    new RefreshHandler() : new RecompileHandler();
                var dispatch = typeof(UnityLeanMcpServer).GetMethod("ExecuteMainThreadCommand", BindingFlags.NonPublic | BindingFlags.Static);
                using (var stream = new MemoryStream())
                using (var writer = new StreamWriter(stream) { AutoFlush = true })
                {
                    dispatch.Invoke(null, new object[] { handler, scope.Id + " must never execute", writer });
                    Assert.That(System.Text.Encoding.UTF8.GetString(stream.ToArray()), Does.StartWith("INTERRUPTION"));
                }
                Assert.That(UnityCommandGate.TryBegin(kind, scope.Id, OperationStatus.Executing, out _), Is.EqualTo(BeginGateResult.Cancelled));
                Assert.That(UnityCommandGate.ReadSnapshot(), Is.Null);
            }
        }

        [Test]
        public void EvalCancellationBeforeEngineRegistrationCancelsToken()
        {
            using (var scope = new IsolatedOperation(OperationKinds.Eval))
            {
                using (var cancelStream = new MemoryStream())
                using (var cancelWriter = new StreamWriter(cancelStream) { AutoFlush = true })
                {
                    CancelOperationHandler.CancelActiveOperation(scope.Id, cancelWriter);
                    Assert.That(System.Text.Encoding.UTF8.GetString(cancelStream.ToArray()).Trim(), Is.EqualTo("CANCELLING"));
                }

                var cts = OperationExecutionEngine.RegisterActiveOperation(scope.Id, isCancelable: true);
                Assert.That(cts.IsCancellationRequested, Is.True);
                OperationExecutionEngine.FinishOperation(
                    scope.Id,
                    OperationKinds.Eval,
                    Path.Combine(scope.Root, "eval_cancel.json"),
                    false,
                    "Evaluation was canceled.",
                    0,
                    null,
                    null,
                    interrupted: true);
            }
        }

        [Test]
        public void EvalTerminalPayloadSurvivesUnavailableResultDirectory()
        {
            using (var scope = new IsolatedOperation(OperationKinds.Eval))
            {
                string blocker = Path.Combine(scope.Root, "blocked");
                File.WriteAllText(blocker, "directory unavailable");
                scope.SetPath("s_TempDir", blocker);
                string resultPath = Path.Combine(blocker, "result.json");
                bool ignore = LogAssert.ignoreFailingMessages;
                try
                {
                    LogAssert.ignoreFailingMessages = true;
                    OperationExecutionEngine.FinishOperation(scope.Id, OperationKinds.Eval,
                        resultPath, true, "completed", 1.5, "original-payload");
                    Assert.That(UnityCommandGate.IsOwnedBy(scope.Id, OperationKinds.Eval), Is.True);
                    Assert.That(SessionState.GetString("UnityLeanMcp_PendingResult", ""), Does.Contain("original-payload"),
                        "Exact completion must be persisted before any filesystem operation can fail.");
                    File.Delete(blocker);
                    // Reinitialize the real gate as domain reload recovery does.
                    UnityCommandGate.InitializeMainThread();
                    Assert.That(File.Exists(resultPath), Is.True);
                    var result = JsonUtility.FromJson<UnityOperationResult>(File.ReadAllText(resultPath));
                    Assert.That(result.success, Is.True);
                    Assert.That(result.payload, Is.EqualTo("original-payload"));
                    Assert.That(UnityCommandGate.IsOwnedBy(scope.Id, OperationKinds.Eval), Is.False);
                }
                finally { LogAssert.ignoreFailingMessages = ignore; }
            }
        }

        [Test]
        public void UnawaitedAwaitableReturnsDiagnosticGuidance()
        {
            Assert.That(OperationExecutionEngine.IsUnawaitedAwaitable(null), Is.False);
            Assert.That(OperationExecutionEngine.IsUnawaitedAwaitable("string"), Is.False);
            Assert.That(OperationExecutionEngine.IsUnawaitedAwaitable(123), Is.False);

            var asmName = new AssemblyName("MockAwaitableAssembly_" + Guid.NewGuid().ToString("N"));
            var asmBuilder = AppDomain.CurrentDomain.DefineDynamicAssembly(asmName, System.Reflection.Emit.AssemblyBuilderAccess.Run);
            var moduleBuilder = asmBuilder.DefineDynamicModule("MockModule");

            var nonGenericBuilder = moduleBuilder.DefineType("UnityEngine.Awaitable", TypeAttributes.Public | TypeAttributes.Class);
            var mockNonGenericType = nonGenericBuilder.CreateType();
            var mockNonGeneric = Activator.CreateInstance(mockNonGenericType);
            Assert.That(OperationExecutionEngine.IsUnawaitedAwaitable(mockNonGeneric), Is.True);

            var genericBuilder = moduleBuilder.DefineType("UnityEngine.Awaitable`1", TypeAttributes.Public | TypeAttributes.Class);
            genericBuilder.DefineGenericParameters("T");
            var mockGenericType = genericBuilder.CreateType().MakeGenericType(typeof(int));
            var mockGeneric = Activator.CreateInstance(mockGenericType);
            Assert.That(OperationExecutionEngine.IsUnawaitedAwaitable(mockGeneric), Is.True);

            using (var scope = new IsolatedOperation(OperationKinds.Eval))
            {
                string resultPath = Path.Combine(scope.Root, "eval_result.json");
                OperationExecutionEngine.Execute(
                    operationId: scope.Id,
                    operationKind: OperationKinds.Eval,
                    resultFilePath: resultPath,
                    isVoid: false,
                    invoker: _ => mockNonGeneric,
                    canCancel: false
                );

                Assert.That(File.Exists(resultPath), Is.True);
                var result = JsonUtility.FromJson<UnityOperationResult>(File.ReadAllText(resultPath));
                Assert.That(result.success, Is.True);
                Assert.That(result.payload, Is.EqualTo(OperationExecutionEngine.UnawaitedAwaitableMessage));
            }
        }

        [TestCase("{\"keep\":\"untouched\"}")]
        [TestCase("{\"keep\":\"untouched\",\"mcpServers\":{\"unity-lean-mcp\":{\"command\":\"old } quoted brace\"},\"other\":{\"command\":\"preserved\"}}}")]
        public void InstallerPreservesOtherSettingsAndReplacesOnlyItsServer(string existing)
        {
            string root = Path.Combine(Path.GetTempPath(), "installer-regression-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            try
            {
                string path = Path.Combine(root, "mcp.json");
                File.WriteAllText(path, existing);
                McpConfigurationWriter.UpdateOrWriteMcpConfig(path, root, root, "mcpServers", root);
                string actual = File.ReadAllText(path);
                var parsed = JsonUtility.FromJson<InstallerDocument>(actual);
                Assert.That(parsed.keep, Is.EqualTo("untouched"));
                Assert.That(actual, Does.Contain("unity-lean-mcp"));
                Assert.That(actual, Does.Not.Contain("old } quoted brace"));
                if (existing.Contains("preserved"))
                    Assert.That(parsed.mcpServers.other.command, Is.EqualTo("preserved"));
            }
            finally { Directory.Delete(root, true); }
        }

        [Test]
        public void RecreatedTestCallbacksRecoverFailuresFromFinalTree()
        {
            using (var scope = new IsolatedOperation(OperationKinds.Test))
            {
                var state = new UnityTestRunState { runId = scope.Id, failCount = 0, completedTests = 0, totalTests = 2 };
                File.WriteAllText(UnityLeanMcpPaths.TestRunningFile, JsonUtility.ToJson(state));
                RunTestsHandler.ClearCachedRunState();
                // The old callback had received TestFinished, but managed state vanished.
                var leaf = new ResultNode { FullName = "Suite.FailedBeforeReload", Name = "FailedBeforeReload", Message = "assertion detail", StackTrace = "fixture.cs:12" };
                var original = new MyTestCallbacks();
                original.BindRun(scope.Id);
                original.TestFinished(leaf);
                RunTestsHandler.ClearCachedRunState();
                var recovered = new MyTestCallbacks();
                recovered.BindRun(scope.Id);
                recovered.RunFinished(new ResultNode { Children = new[] { new ResultNode { Children = new[] { leaf } } } });
                var result = JsonUtility.FromJson<UnityTestRunResult>(File.ReadAllText(UnityLeanMcpPaths.GetTestResultsFile(scope.Id)));
                Assert.That(result.failCount, Is.EqualTo(1));
                Assert.That(result.failedTests.Count, Is.EqualTo(1));
                Assert.That(result.failedTests[0].fullName, Is.EqualTo(leaf.FullName));
                Assert.That(result.failedTests[0].message, Is.EqualTo(leaf.Message));
                Assert.That(result.failedTests[0].stackTrace, Is.EqualTo(leaf.StackTrace));
            }
        }

        [Test]
        public void TestCallbacksRecordSuiteFailureWhenNoChildFailedAndPreservePassSkipCountsOnError()
        {
            using (var scope = new IsolatedOperation(OperationKinds.Test))
            {
                var state = new UnityTestRunState { runId = scope.Id, status = OperationStatus.Running, totalTests = 2 };
                File.WriteAllText(UnityLeanMcpPaths.TestRunningFile, JsonUtility.ToJson(state));
                RunTestsHandler.ClearCachedRunState();

                var skippedChild = new ResultNode
                {
                    FullName = "Suite.SkippedLeaf",
                    Name = "SkippedLeaf",
                    ResultState = "Skipped",
                    TestStatus = UnityEditor.TestTools.TestRunner.Api.TestStatus.Skipped,
                    FailCount = 0
                };
                var failedSuite = new ResultNode
                {
                    FullName = "Suite",
                    Name = "Suite",
                    ResultState = "Failed: Error",
                    TestStatus = UnityEditor.TestTools.TestRunner.Api.TestStatus.Failed,
                    Message = "OneTimeSetUp failed",
                    StackTrace = "Suite.cs:5",
                    Children = new[] { skippedChild }
                };

                var callbacks = new MyTestCallbacks();
                callbacks.BindRun(scope.Id);
                callbacks.RunFinished(failedSuite);
                var result = JsonUtility.FromJson<UnityTestRunResult>(File.ReadAllText(UnityLeanMcpPaths.GetTestResultsFile(scope.Id)));
                Assert.That(result.failedTests.Count, Is.EqualTo(1));
                Assert.That(result.failedTests[0].fullName, Is.EqualTo("Suite"));
                Assert.That(result.failedTests[0].message, Is.EqualTo("OneTimeSetUp failed"));
            }
        }

        [Test]
        public void RoslynCompilerHelperReusesBaseCompilationAcrossUncachedEvalsAndExecutesDistinctSnippets()
        {
            if (!RoslynCompilerHelper.IsSupported)
            {
                Assert.Ignore("Roslyn is not supported in this Editor: " + RoslynCompilerHelper.UnsupportedReason);
            }

            RoslynCompilerHelper.InvalidateCompilationCache();
            Assert.That(RoslynCompilerHelper.HasCachedBaseCompilation, Is.False);

            string source1 = EvalHandler.BuildSource("return 101;", isVoid: false);
            string source2 = EvalHandler.BuildSource("return 202;", isVoid: false);

            Assert.That(RoslynCompilerHelper.CompileAndEmit(source1, out byte[] bytes1, out List<string> errors1), Is.True,
                string.Join("\n", errors1 ?? new List<string>()));
            Assert.That(RoslynCompilerHelper.HasCachedBaseCompilation, Is.True);
            Array firstRefs = RoslynCompilerHelper.CachedMetadataReferences;
            Assert.That(firstRefs, Is.Not.Null);

            // Loading emitted eval assembly bytes must NOT invalidate the cached base compilation
            Assembly asm1 = Assembly.Load(bytes1);
            Assert.That(RoslynCompilerHelper.HasCachedBaseCompilation, Is.True);
            Assert.That(RoslynCompilerHelper.CachedMetadataReferences, Is.SameAs(firstRefs));

            Assert.That(RoslynCompilerHelper.CompileAndEmit(source2, out byte[] bytes2, out List<string> errors2), Is.True,
                string.Join("\n", errors2 ?? new List<string>()));
            Assert.That(RoslynCompilerHelper.CachedMetadataReferences, Is.SameAs(firstRefs));

            Assembly asm2 = Assembly.Load(bytes2);
            Assert.That(asm2, Is.Not.SameAs(asm1));

            var task1 = (System.Threading.Tasks.Task<object>)asm1.GetType("__UnityLeanMcpEvalRunner")
                .GetMethod("Execute", BindingFlags.Public | BindingFlags.Static)
                .Invoke(null, new object[] { System.Threading.CancellationToken.None });
            var task2 = (System.Threading.Tasks.Task<object>)asm2.GetType("__UnityLeanMcpEvalRunner")
                .GetMethod("Execute", BindingFlags.Public | BindingFlags.Static)
                .Invoke(null, new object[] { System.Threading.CancellationToken.None });

            Assert.That(task1.GetAwaiter().GetResult(), Is.EqualTo(101));
            Assert.That(task2.GetAwaiter().GetResult(), Is.EqualTo(202));

            // CompilationEpoch change must invalidate the cached base compilation and metadata references
            int previousEpoch = UnityLeanMcpCompilationTracker.CurrentCompilationEpoch;
            try
            {
                UnityLeanMcpCompilationTracker.IncrementCompilationEpoch();
                Assert.That(RoslynCompilerHelper.HasCachedBaseCompilation, Is.False);
                Assert.That(RoslynCompilerHelper.CachedMetadataReferences, Is.Null);
            }
            finally
            {
                SessionState.SetInt(UnityLeanMcpCompilationTracker.CompilationEpochKey, previousEpoch);
            }
        }

        [Test]
        public void EvalHandlerCachesTypedDelegateAndPreservesRoslynReturnAndUsingClassification()
        {
            if (!RoslynCompilerHelper.IsSupported)
            {
                Assert.Ignore("Roslyn is not supported in this Editor: " + RoslynCompilerHelper.UnsupportedReason);
            }

            // Pre-filter and full Roslyn classification parity
            Assert.That(RoslynCompilerHelper.HasTopLevelValueReturn("var x = 1;", alreadyCleaned: true), Is.False);
            Assert.That(RoslynCompilerHelper.HasTopLevelValueReturn("return;", alreadyCleaned: true), Is.False);
            Assert.That(RoslynCompilerHelper.HasTopLevelValueReturn("Func<int> f = () => { return 1; };", alreadyCleaned: true), Is.False);
            Assert.That(RoslynCompilerHelper.HasTopLevelValueReturn("string s = \"return 1;\";", alreadyCleaned: true), Is.False);
            Assert.That(RoslynCompilerHelper.HasTopLevelValueReturn("return 42;", alreadyCleaned: true), Is.True);

            // Using directive extraction vs using statement
            Assert.That(RoslynCompilerHelper.ExtractUsingDirectives("using System.Text;\nreturn new StringBuilder().Length;", out var usings, out var cleanedBody), Is.True);
            Assert.That(usings, Contains.Item("using System.Text;"));
            Assert.That(cleanedBody, Does.Not.Contain("using System.Text;"));
            Assert.That(RoslynCompilerHelper.ExtractUsingDirectives("using (var ms = new System.IO.MemoryStream()) { return ms.Length; }", out var stmtUsings, out _), Is.False);
            Assert.That(stmtUsings, Is.Empty);

            // Typed delegate caching for both value-returning (Task<object>) and void (Task) snippets
            EvalHandler.ClearCache();
            Assert.That(EvalHandler.TryGetOrCompileSnippet("return 123;", out var del1, out bool isVoid1, out var errs1), Is.True, string.Join("\n", errs1));
            Assert.That(isVoid1, Is.False);
            Assert.That(del1, Is.Not.Null);
            Assert.That(EvalHandler.TryGetOrCompileSnippet("return 123;", out var del1Cached, out bool isVoid1Cached, out _), Is.True);
            Assert.That(del1Cached, Is.SameAs(del1));
            Assert.That(isVoid1Cached, Is.False);

            var taskObj = del1(System.Threading.CancellationToken.None) as System.Threading.Tasks.Task<object>;
            Assert.That(taskObj, Is.Not.Null);
            Assert.That(taskObj.GetAwaiter().GetResult(), Is.EqualTo(123));

            Assert.That(EvalHandler.TryGetOrCompileSnippet("int a = 1 + 1;", out var voidDel, out bool isVoid2, out var errs2), Is.True, string.Join("\n", errs2));
            Assert.That(isVoid2, Is.True);
            var voidTask = voidDel(System.Threading.CancellationToken.None) as System.Threading.Tasks.Task;
            Assert.That(voidTask, Is.Not.Null);
            voidTask.GetAwaiter().GetResult();

            // OperationExecutionEngine fast-path unwrapping for Task<object> and generic Task<T> fallback
            using (var scope = new IsolatedOperation(OperationKinds.Eval))
            {
                string resultPath = Path.Combine(scope.Root, "eval_task_obj.json");
                OperationExecutionEngine.Execute(
                    operationId: scope.Id,
                    operationKind: OperationKinds.Eval,
                    resultFilePath: resultPath,
                    isVoid: false,
                    invoker: del1,
                    canCancel: false);
                var result = JsonUtility.FromJson<UnityOperationResult>(File.ReadAllText(resultPath));
                Assert.That(result.success, Is.True);
                Assert.That(result.payload, Is.EqualTo("123"));
            }

            using (var scope = new IsolatedOperation(OperationKinds.Eval))
            {
                string resultPath = Path.Combine(scope.Root, "eval_task_int.json");
                OperationExecutionEngine.Execute(
                    operationId: scope.Id,
                    operationKind: OperationKinds.Eval,
                    resultFilePath: resultPath,
                    isVoid: false,
                    invoker: _ => System.Threading.Tasks.Task.FromResult(456),
                    canCancel: false);
                var result = JsonUtility.FromJson<UnityOperationResult>(File.ReadAllText(resultPath));
                Assert.That(result.success, Is.True);
                Assert.That(result.payload, Is.EqualTo("456"));
            }
        }

        [Serializable] public class InstallerDocument { public string keep; public InstallerServers mcpServers; }
        [Serializable] public class InstallerServers { public InstallerServer other; }
        [Serializable] public class InstallerServer { public string command; }

        private sealed class ResultNode : ITestResultAdaptor
        {
            public ITestAdaptor Test => null;
            public string Name { get; set; } = "Suite";
            public string FullName { get; set; } = "Suite";
            public string ResultState { get; set; } = "Failed";
            public UnityEditor.TestTools.TestRunner.Api.TestStatus TestStatus { get; set; } = UnityEditor.TestTools.TestRunner.Api.TestStatus.Failed;
            public double Duration => 1;
            public DateTime StartTime => default;
            public DateTime EndTime => default;
            public string Message { get; set; } = "";
            public string StackTrace { get; set; } = "";
            public int AssertCount => 1;
            public int FailCount { get; set; } = 1;
            public int PassCount { get; set; } = 0;
            public int SkipCount { get; set; } = 0;
            public int InconclusiveCount => 0;
            public bool HasChildren => Children.Any();
            public IEnumerable<ITestResultAdaptor> Children { get; set; } = new ITestResultAdaptor[0];
            public string Output => "";
            public TNode ToXml() => new TNode("test-result");
        }

        // Tests execute synchronously and restore native + managed ownership and paths.
        // No real listener or TestRunner operation is admitted or cancelled by this fixture.
        private sealed class IsolatedOperation : IDisposable
        {
            private const BindingFlags Flags = BindingFlags.NonPublic | BindingFlags.Static;
            private readonly Dictionary<FieldInfo, object> paths = new Dictionary<FieldInfo, object>();
            private readonly FieldInfo snapshot = typeof(UnityCommandGate).GetField("s_Snapshot", Flags);
            private readonly object previousSnapshot;
            private readonly string previousOwner = SessionState.GetString("UnityLeanMcp_ActiveOp", "");
            private readonly string previousPending = SessionState.GetString("UnityLeanMcp_PendingResult", "");
            private readonly FieldInfo cachedRun = typeof(RunTestsHandler).GetField("s_CachedRunSnapshot", Flags);
            private readonly object previousRun;
            private readonly Dictionary<FieldInfo, object> managed = new Dictionary<FieldInfo, object>();
            private readonly FieldInfo updateField = typeof(EditorApplication).GetField("update", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
            private readonly object previousUpdate;
            private readonly ICommandHandler previousPollTestsHandler;
            public string Root { get; } = Path.Combine(Path.GetTempPath(), "operation-regression-" + Guid.NewGuid().ToString("N"));
            public string Id { get; } = Guid.NewGuid().ToString("N");
            public IsolatedOperation(string kind)
            {
                Directory.CreateDirectory(Root);
                previousSnapshot = snapshot.GetValue(null);
                previousRun = cachedRun.GetValue(null);
                previousUpdate = updateField.GetValue(null);
                UnityLeanMcpServer.TryGetHandler("POLL_TESTS", out previousPollTestsHandler);
                if (previousRun != null &&
                    cachedRun.FieldType.GetField("State")?.GetValue(previousRun) is UnityTestRunState outerRun &&
                    !string.IsNullOrEmpty(outerRun.runId))
                {
                    UnityLeanMcpServer.RegisterHandler("POLL_TESTS", new OuterRunPollTestsShield(outerRun, previousPollTestsHandler));
                }
                foreach (string name in new[] { "s_PendingResult", "s_LastRetryTicks" })
                {
                    var field = typeof(PendingResultPublisher).GetField(name, Flags);
                    managed.Add(field, field.GetValue(null));
                    field.SetValue(null, name == "s_LastRetryTicks" ? (object)0L : null);
                }
                foreach (string name in new[] { "s_CurrentTestJobGuid", "s_Callbacks" })
                {
                    var field = typeof(RunTestsHandler).GetField(name, Flags);
                    managed.Add(field, field.GetValue(null));
                    field.SetValue(null, null);
                }
                foreach (var field in typeof(UnityLeanMcpPaths).GetFields(Flags).Where(f => f.FieldType == typeof(string) && f.Name != "s_ProjectRoot"))
                {
                    paths.Add(field, field.GetValue(null));
                    field.SetValue(null, Path.Combine(Root, field.Name + ".json"));
                }
                SetPath("s_TempDir", Root);
                var owner = new ActiveOperationSnapshot(kind, Id);
                snapshot.SetValue(null, owner);
                SessionState.SetString("UnityLeanMcp_ActiveOp", JsonUtility.ToJson(owner));
                SessionState.EraseString("UnityLeanMcp_PendingResult");
            }
            public void SetPath(string name, string value) => typeof(UnityLeanMcpPaths).GetField(name, Flags).SetValue(null, value);
            public void Dispose()
            {
                UnityCommandGate.Complete(Id);
                snapshot.SetValue(null, previousSnapshot);
                cachedRun.SetValue(null, previousRun);
                foreach (var pair in managed) pair.Key.SetValue(null, pair.Value);
                updateField.SetValue(null, previousUpdate);
                SessionState.SetString("UnityLeanMcp_ActiveOp", previousOwner);
                SessionState.SetString("UnityLeanMcp_PendingResult", previousPending);
                foreach (var pair in paths) pair.Key.SetValue(null, pair.Value);
                if (previousPollTestsHandler != null)
                {
                    UnityLeanMcpServer.RegisterHandler("POLL_TESTS", previousPollTestsHandler);
                }
                Directory.Delete(Root, true);
            }

            private sealed class OuterRunPollTestsShield : ICommandHandler
            {
                private readonly string _outerRunId;
                private readonly string _escapedOuterStateJson;
                private readonly ICommandHandler _fallback;

                public OuterRunPollTestsShield(UnityTestRunState outerRun, ICommandHandler fallback)
                {
                    _outerRunId = outerRun.runId;
                    _escapedOuterStateJson = ProtocolCodec.EscapeLine(JsonUtility.ToJson(outerRun));
                    _fallback = fallback;
                }

                public CommandExecutionTarget ExecutionTarget => CommandExecutionTarget.WorkerThread;
                public bool IsMutating => false;
                public bool RequiresCompilationSettled => false;

                public void Handle(string payload, StreamWriter writer)
                {
                    string requestedId = payload?.Trim();
                    if (string.IsNullOrEmpty(requestedId) || string.Equals(requestedId, _outerRunId, StringComparison.Ordinal))
                    {
                        writer.WriteLine($"RUNNING {_escapedOuterStateJson}");
                        return;
                    }
                    _fallback?.Handle(payload, writer);
                }
            }
        }
    }
}
