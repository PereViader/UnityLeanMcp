using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using UnityEditor;
using UnityEngine;

namespace UnityLeanMcp
{
    [Serializable]
    public sealed class ScopedDiagnostics
    {
        public string operationId;
        public List<string> messages = new List<string>();
    }

    public static class UnityLeanMcpCompilationTracker
    {
        internal const string AssemblyDiagnosticsKey = "UnityLeanMcp_AssemblyDiagnostics";
        internal const string CompilationEpochKey = "UnityLeanMcp_CompilationEpoch";

        internal static int CurrentCompilationEpoch => SessionState.GetInt(CompilationEpochKey, 0);

        internal static int IncrementCompilationEpoch()
        {
            int epoch = SessionState.GetInt(CompilationEpochKey, 0) + 1;
            SessionState.SetInt(CompilationEpochKey, epoch);
            RoslynCompilerHelper.InvalidateCompilationCache();
            return epoch;
        }

        [Serializable]
        private sealed class AssemblyDiagnosticsEntry
        {
            public string path;
            public List<string> messages;
        }

        [Serializable]
        private sealed class AssemblyDiagnosticsState
        {
            public List<AssemblyDiagnosticsEntry> assemblies = new List<AssemblyDiagnosticsEntry>();
        }

        private static readonly Dictionary<string, List<string>> s_AssemblyDiagnostics = new Dictionary<string, List<string>>();
        private static readonly object s_DiagnosticsLock = new object();
        private static int s_PlayerScriptCompilationIsolationDepth;

        internal static bool IsPlayerScriptCompilationIsolated =>
            Volatile.Read(ref s_PlayerScriptCompilationIsolationDepth) > 0;

        internal static IDisposable BeginPlayerScriptCompilationIsolation()
        {
            Interlocked.Increment(ref s_PlayerScriptCompilationIsolationDepth);
            return new PlayerScriptCompilationIsolationScope();
        }

        private sealed class PlayerScriptCompilationIsolationScope : IDisposable
        {
            private int m_Disposed;

            public void Dispose()
            {
                if (Interlocked.Exchange(ref m_Disposed, 1) == 0)
                {
                    Interlocked.Decrement(ref s_PlayerScriptCompilationIsolationDepth);
                }
            }
        }

        private static readonly System.Text.RegularExpressions.Regex s_IsErrorRegex = new System.Text.RegularExpressions.Regex(
            @"^(?!(?:warning|info)\b)(?:(?:[a-zA-Z]:[\\/])?[^:\r\n]+(?:\(\d+(?:,\s*\d+)?\)|:\d+(?::\d+)?)?:\s*)?error(?::|\s|$)",
            System.Text.RegularExpressions.RegexOptions.Compiled | System.Text.RegularExpressions.RegexOptions.IgnoreCase);

        internal const int MaxScopedDiagnosticsCount = RefreshErrorLogCapture.MaxScopedDiagnosticsCount;

        internal static void CaptureOperationError(string message, string stackTrace, LogType type)
        {
            RefreshErrorLogCapture.RecordError(message, stackTrace, type);
        }

        private enum CompilationLifecyclePhase
        {
            None = 0,
            AwaitingStart = 1,
            InProgress = 2,
            Finished = 3
        }

        private const int CleanRefreshSettledUpdates = 1;
        private const int DirtyRefreshSettledUpdates = 5;

        private static volatile bool s_IsCompiling;
        private static volatile bool s_IsUpdating;
        private static volatile bool s_RefreshPending;
        private static volatile bool s_ScriptCompilationFailed;
        private static int s_CompilationPhase;
        // Conservative latch for changes reported by Unity's project-change
        // notification. It starts set after a domain load because the client
        // cannot safely assume that an earlier process refreshed this domain.
        private static volatile bool s_RefreshRequired = true;
        // Tracks whether EditorApplication.projectChanged actually fired in the
        // current managed domain (as opposed to the initial domain-load latch).
        private static volatile bool s_ProjectChangedSinceDomainLoad;
        private static string s_ObservedOperationId;
        private static string s_ExecutedOperationId;
        private static bool s_ActivityObservedInOperation;
        private static int s_SettledUpdateCount;

        public static bool IsCompiling
        {
            get => s_IsCompiling;
            internal set => s_IsCompiling = value;
        }
        public static bool IsUpdating
        {
            get => s_IsUpdating;
            internal set => s_IsUpdating = value;
        }
        public static bool ScriptCompilationFailed
        {
            get => s_ScriptCompilationFailed;
            internal set => s_ScriptCompilationFailed = value;
        }
        public static bool RefreshRequired
        {
            get => s_RefreshRequired;
            internal set => s_RefreshRequired = value;
        }

        public static bool RefreshPending
        {
            get => s_RefreshPending;
            set => s_RefreshPending = value;
        }

        public static bool AwaitingCompilationStart
        {
            get => Volatile.Read(ref s_CompilationPhase) == (int)CompilationLifecyclePhase.AwaitingStart;
            set => SetCompilationPhase(CompilationLifecyclePhase.AwaitingStart, value);
        }

        public static bool CompilationInProgress
        {
            get => Volatile.Read(ref s_CompilationPhase) == (int)CompilationLifecyclePhase.InProgress;
            set => SetCompilationPhase(CompilationLifecyclePhase.InProgress, value);
        }

        public static bool CompilationFinished
        {
            get => Volatile.Read(ref s_CompilationPhase) == (int)CompilationLifecyclePhase.Finished;
            set => SetCompilationPhase(CompilationLifecyclePhase.Finished, value);
        }

        private static void SetCompilationPhase(CompilationLifecyclePhase phase, bool enabled)
        {
            if (enabled)
            {
                Interlocked.Exchange(ref s_CompilationPhase, (int)phase);
            }
            else
            {
                Interlocked.CompareExchange(ref s_CompilationPhase, (int)CompilationLifecyclePhase.None, (int)phase);
            }
        }

        private static volatile bool s_Initialized;
        private static readonly object s_InitLock = new object();

        public static void EnsureInitialized()
        {
            if (s_Initialized) return;
            lock (s_InitLock)
            {
                if (s_Initialized) return;
                InitializeMainThread();
                s_Initialized = true;
            }
        }

        internal static void BeginOperationExecution(string operationId)
        {
            s_ObservedOperationId = operationId;
            s_ExecutedOperationId = operationId;
            s_ActivityObservedInOperation = false;
            s_SettledUpdateCount = 0;
            s_RefreshPending = true;
            AwaitingCompilationStart = true;
        }

        internal static void EndOperationExecutionFailed()
        {
            s_ExecutedOperationId = null;
            s_ActivityObservedInOperation = false;
            AwaitingCompilationStart = false;
        }

        private static void InitializeMainThread()
        {
            Interlocked.Exchange(ref s_PlayerScriptCompilationIsolationDepth, 0);
            s_RefreshRequired = true;
            s_ProjectChangedSinceDomainLoad = false;
            s_ObservedOperationId = null;
            s_ExecutedOperationId = null;
            s_ActivityObservedInOperation = false;
            s_SettledUpdateCount = 0;
            UnityLeanMcpPaths.EnsureInitialized();
            RefreshErrorLogCapture.InitializeMainThread();
            RestoreAssemblyDiagnostics();
            UpdateCompilationState();
            var operation = UnityCommandGate.ReadSnapshot();
            bool resumingCompilation = operation != null &&
                (operation.Kind == OperationKinds.Refresh || operation.Kind == OperationKinds.Recompile);
            if (!resumingCompilation)
            {
                string activeOpJson = SessionState.GetString(UnityCommandGate.SessionKey, null);
                if (!string.IsNullOrEmpty(activeOpJson))
                {
                    try
                    {
                        var activeOp = JsonUtility.FromJson<ActiveOperationSnapshot>(activeOpJson);
                        resumingCompilation = activeOp != null &&
                            (activeOp.Kind == OperationKinds.Refresh || activeOp.Kind == OperationKinds.Recompile);
                    }
                    catch { }
                }
            }
            if (!resumingCompilation)
            {
                WriteActiveErrorsToFile();
            }
            EditorApplication.update -= UpdateCompilationState;
            EditorApplication.update += UpdateCompilationState;
            EditorApplication.projectChanged -= OnProjectChanged;
            EditorApplication.projectChanged += OnProjectChanged;
            EditorApplication.quitting -= DeleteDiagnosticsFile;
            EditorApplication.quitting += DeleteDiagnosticsFile;
            UnityEditor.Compilation.CompilationPipeline.compilationStarted -= OnCompilationStarted;
            UnityEditor.Compilation.CompilationPipeline.compilationStarted += OnCompilationStarted;
            UnityEditor.Compilation.CompilationPipeline.compilationFinished -= OnCompilationFinished;
            UnityEditor.Compilation.CompilationPipeline.compilationFinished += OnCompilationFinished;
            UnityEditor.Compilation.CompilationPipeline.assemblyCompilationFinished -= OnAssemblyCompilationFinished;
            UnityEditor.Compilation.CompilationPipeline.assemblyCompilationFinished += OnAssemblyCompilationFinished;
        }

        private static void MarkActivityIfOperationActive()
        {
            if (s_ExecutedOperationId != null || s_ObservedOperationId != null)
            {
                s_ActivityObservedInOperation = true;
                return;
            }

            var snap = UnityCommandGate.ReadSnapshot();
            if (snap != null && (snap.Kind == OperationKinds.Refresh || snap.Kind == OperationKinds.Recompile))
            {
                s_ActivityObservedInOperation = true;
            }
        }

        private static void OnCompilationStarted(object obj)
        {
            if (IsPlayerScriptCompilationIsolated)
            {
                return;
            }
            s_IsCompiling = true;
            MarkActivityIfOperationActive();
            CompilationInProgress = true;
            IncrementCompilationEpoch();
            CoverageLifecycleManager.ObserveCompilationStarted();
        }

        private static void OnCompilationFinished(object obj)
        {
            if (IsPlayerScriptCompilationIsolated)
            {
                return;
            }
            s_IsCompiling = false;
            MarkActivityIfOperationActive();
            CompilationFinished = true;
            s_ScriptCompilationFailed = EditorUtility.scriptCompilationFailed;
            IncrementCompilationEpoch();
            CoverageLifecycleManager.ObserveCompilationFinished();
            WriteActiveErrorsToFile();
        }

        private static void OnProjectChanged()
        {
            // This event is also raised for external edits that Unity has not
            // necessarily imported yet. Keep the latch set until the
            // correlated refresh operation reaches a durable terminal result.
            s_RefreshRequired = true;
            s_ProjectChangedSinceDomainLoad = true;
            MarkActivityIfOperationActive();
        }

        private static void OnAssemblyCompilationFinished(string assemblyPath, UnityEditor.Compilation.CompilerMessage[] messages)
        {
            if (IsPlayerScriptCompilationIsolated)
            {
                return;
            }
            MarkActivityIfOperationActive();
            string key = assemblyPath ?? "";
            bool changed;
            lock (s_DiagnosticsLock)
            {
                if (messages == null || messages.Length == 0)
                {
                    changed = s_AssemblyDiagnostics.Remove(key);
                }
                else
                {
                    var list = new List<string>();
                    foreach (var msg in messages)
                    {
                        if (msg.type == UnityEditor.Compilation.CompilerMessageType.Error || msg.type == UnityEditor.Compilation.CompilerMessageType.Warning)
                        {
                            bool isError = msg.type == UnityEditor.Compilation.CompilerMessageType.Error;
                            string formatted = FormatCompilerDiagnostic(msg.message, msg.file, msg.line, msg.column, isError);
                            if (!string.IsNullOrEmpty(formatted))
                            {
                                list.Add(formatted);
                            }
                        }
                    }

                    if (list.Count > 0)
                    {
                        if (s_AssemblyDiagnostics.TryGetValue(key, out var existing) && DiagnosticsEqual(existing, list))
                        {
                            changed = false;
                        }
                        else
                        {
                            s_AssemblyDiagnostics[key] = list;
                            changed = true;
                        }
                    }
                    else
                    {
                        changed = s_AssemblyDiagnostics.Remove(key);
                    }
                }

                if (changed)
                {
                    // Persist the per-assembly replacement, including removal of old
                    // diagnostics, before Unity can reload the managed domain.
                    PersistAssemblyDiagnosticsUnderLock();
                }
            }

            if (!changed)
            {
                return;
            }

            // Persist at the authoritative compiler callback. A domain reload
            // can begin before compilationFinished or the next Editor update.
            WriteCapturedDiagnosticsSnapshot();
        }

        private static bool DiagnosticsEqual(List<string> a, List<string> b)
        {
            if (ReferenceEquals(a, b)) return true;
            if (a == null || b == null || a.Count != b.Count) return false;
            for (int i = 0; i < a.Count; i++)
            {
                if (!string.Equals(a[i], b[i], StringComparison.Ordinal))
                {
                    return false;
                }
            }
            return true;
        }

        private static void PersistAssemblyDiagnosticsUnderLock()
        {
            var state = new AssemblyDiagnosticsState();
            foreach (var entry in s_AssemblyDiagnostics)
                state.assemblies.Add(new AssemblyDiagnosticsEntry { path = entry.Key, messages = entry.Value });
            SessionState.SetString(AssemblyDiagnosticsKey, JsonUtility.ToJson(state));
        }

        internal static void PruneAssemblyErrorDiagnostics()
        {
            lock (s_DiagnosticsLock)
            {
                if (PruneAssemblyErrorDiagnosticsUnderLock())
                {
                    PersistAssemblyDiagnosticsUnderLock();
                }
            }
        }

        private static bool PruneAssemblyErrorDiagnosticsUnderLock()
        {
            if (s_AssemblyDiagnostics.Count == 0) return false;

            List<string> keysToRemove = null;
            foreach (var entry in s_AssemblyDiagnostics)
            {
                if (entry.Value == null || entry.Value.Count == 0 || entry.Value.Any(d => s_IsErrorRegex.IsMatch(d)))
                {
                    if (keysToRemove == null) keysToRemove = new List<string>();
                    keysToRemove.Add(entry.Key);
                }
            }

            if (keysToRemove == null) return false;

            foreach (string key in keysToRemove)
            {
                s_AssemblyDiagnostics.Remove(key);
            }

            return true;
        }

        internal static void RestoreAssemblyDiagnostics()
        {
            string json = SessionState.GetString(AssemblyDiagnosticsKey, "");
            var state = string.IsNullOrEmpty(json) ? null : JsonUtility.FromJson<AssemblyDiagnosticsState>(json);
            lock (s_DiagnosticsLock)
            {
                s_AssemblyDiagnostics.Clear();
                if (state?.assemblies == null) return;
                foreach (var entry in state.assemblies)
                {
                    if (entry != null && entry.path != null && entry.messages != null && entry.messages.Count > 0)
                        s_AssemblyDiagnostics[entry.path] = entry.messages;
                }

                if (!EditorApplication.isCompiling && !EditorUtility.scriptCompilationFailed && PruneAssemblyErrorDiagnosticsUnderLock())
                {
                    PersistAssemblyDiagnosticsUnderLock();
                }
            }
        }

        private static List<string> GetCapturedDiagnosticsSnapshot()
        {
            var diagnostics = new List<string>();
            lock (s_DiagnosticsLock)
            {
                var active = UnityCommandGate.ReadSnapshot();
                var refreshErrors = RefreshErrorLogCapture.GetCapturedErrors(active?.OperationId);
                if (refreshErrors != null && refreshErrors.Count > 0)
                {
                    diagnostics.AddRange(refreshErrors);
                }
                foreach (var list in s_AssemblyDiagnostics.Values)
                {
                    if (list != null && list.Count > 0)
                    {
                        diagnostics.AddRange(list);
                    }
                }
            }
            return diagnostics;
        }

        private static void WriteCapturedDiagnosticsSnapshot()
        {
            var diagnostics = GetCapturedDiagnosticsSnapshot();
            if (diagnostics.Count > 0)
            {
                WriteDiagnosticsFileAtomically(UnityLeanMcpPaths.DiagnosticsFile, diagnostics);
            }
            else if (!EditorUtility.scriptCompilationFailed)
            {
                DeleteDiagnosticsFile();
            }
        }

        internal static string NormalizeFilePath(string file)
        {
            if (string.IsNullOrEmpty(file)) return "";
            string normalized = file.Replace('\\', '/');
            try
            {
                string projectRoot = UnityLeanMcpPaths.ProjectRoot;
                if (!string.IsNullOrEmpty(projectRoot))
                {
                    projectRoot = projectRoot.Replace('\\', '/').TrimEnd('/');
                    if (normalized.StartsWith(projectRoot + "/", RealPathResolver.PathComparison))
                    {
                        normalized = normalized.Substring(projectRoot.Length + 1);
                    }
                }
            }
            catch { }

            while (normalized.StartsWith("./", StringComparison.Ordinal))
            {
                normalized = normalized.Substring(2);
            }

            return normalized;
        }

        internal static string FormatCompilerDiagnostic(string rawMessage, string file, int line, int column, bool isError)
        {
            string msg = (rawMessage ?? "").Trim();
            if (string.IsNullOrEmpty(msg)) return null;

            int newlineIdx = msg.IndexOfAny(new[] { '\r', '\n' });
            if (newlineIdx >= 0)
            {
                msg = msg.Substring(0, newlineIdx).Trim();
            }

            if (DiagnosticLocationParser.TryExtractLeadingLocation(msg, out string parsedFile, out int parsedLine, out int parsedColumn, out string rest))
            {
                file = parsedFile;
                line = parsedLine;
                column = parsedColumn;
                msg = rest;
            }

            string typeStr = isError ? "error" : "warning";
            if (msg.StartsWith("error:", StringComparison.OrdinalIgnoreCase))
            {
                msg = msg.Substring(6).TrimStart();
            }
            else if (msg.StartsWith("error ", StringComparison.OrdinalIgnoreCase))
            {
                msg = msg.Substring(6).TrimStart();
            }
            else if (msg.StartsWith("warning:", StringComparison.OrdinalIgnoreCase))
            {
                msg = msg.Substring(8).TrimStart();
            }
            else if (msg.StartsWith("warning ", StringComparison.OrdinalIgnoreCase))
            {
                msg = msg.Substring(8).TrimStart();
            }

            string normalizedFile = NormalizeFilePath(file);

            if (!string.IsNullOrEmpty(normalizedFile) && line > 0 && column > 0)
            {
                return $"{normalizedFile}({line},{column}): {typeStr} {msg}";
            }

            if (!string.IsNullOrEmpty(normalizedFile) && line > 0)
            {
                return $"{normalizedFile}({line}): {typeStr} {msg}";
            }

            if (!string.IsNullOrEmpty(normalizedFile))
            {
                return $"{normalizedFile}: {typeStr} {msg}";
            }

            return $"{typeStr}: {msg}";
        }

        internal static string FormatOperationDiagnostic(string rawMessage, string stackTrace, bool isError)
        {
            return RefreshErrorLogCapture.FormatDiagnostic(rawMessage, stackTrace, isError);
        }

        public static void UpdateCompilationState()
        {
            if (IsPlayerScriptCompilationIsolated)
            {
                return;
            }
            bool isCompiling = EditorApplication.isCompiling;
            bool isUpdating = EditorApplication.isUpdating;
            bool scriptCompilationFailed = EditorUtility.scriptCompilationFailed;
            s_IsCompiling = isCompiling;
            s_IsUpdating = isUpdating;
            s_ScriptCompilationFailed = scriptCompilationFailed;

            if (isCompiling)
            {
                CompilationInProgress = true;
            }
            else if (CompilationInProgress)
            {
                CompilationFinished = true;
                WriteActiveErrorsToFile();
            }

            ObserveOperationUntilSettled(isCompiling, isUpdating, scriptCompilationFailed);
        }

        /// <summary>
        /// Completes refresh/recompile ownership only after Unity has reported a
        /// settled Editor state across consecutive idle update ticks. This observer
        /// resumes after a domain reload from the active operation restored by
        /// <see cref="UnityCommandGate"/> from <see cref="SessionState"/>.
        /// </summary>
        internal static void ObserveOperationUntilSettled()
        {
            ObserveOperationUntilSettled(
                EditorApplication.isCompiling,
                EditorApplication.isUpdating,
                EditorUtility.scriptCompilationFailed);
        }

        private static void ObserveOperationUntilSettled(
            bool isCompiling,
            bool isUpdating,
            bool scriptCompilationFailed)
        {
            RefreshErrorLogCapture.FlushPendingPersistence();
            var snap = UnityCommandGate.ReadSnapshot();
            if (snap == null || (snap.Kind != OperationKinds.Refresh && snap.Kind != OperationKinds.Recompile))
            {
                if (!s_RefreshPending && !isCompiling && !s_IsCompiling && AwaitingCompilationStart)
                {
                    AwaitingCompilationStart = false;
                }
                s_ObservedOperationId = null;
                s_ExecutedOperationId = null;
                s_ActivityObservedInOperation = false;
                s_SettledUpdateCount = 0;
                return;
            }

            if (snap.Status == OperationStatus.Interrupted)
            {
                if (!UnityCommandGate.HasPendingResult(snap.OperationId))
                {
                    WriteInterruptedRefreshResult(snap.OperationId, "Unity editor restarted before the operation completed.");
                }
                return;
            }

            if (snap.Status == OperationStatus.Requested)
            {
                return;
            }

            if (UnityCommandGate.HasPendingResult(snap.OperationId)) return;

            if (s_ObservedOperationId != snap.OperationId)
            {
                s_ObservedOperationId = snap.OperationId;
                s_SettledUpdateCount = 0;
            }

            if (s_RefreshPending || CompilationInProgress || isCompiling || isUpdating)
            {
                s_SettledUpdateCount = 0;
                if (CompilationInProgress || isCompiling || isUpdating)
                {
                    s_ActivityObservedInOperation = true;
                }
                if (snap.Status != OperationStatus.WaitingForUnity)
                {
                    UnityCommandGate.Update(snap.OperationId, OperationStatus.WaitingForUnity);
                }
                return;
            }

            bool isCleanExecutedRefresh = snap.Kind == OperationKinds.Refresh &&
                s_ExecutedOperationId == snap.OperationId &&
                !s_ActivityObservedInOperation &&
                !CompilationFinished;
            bool isPostReloadSettled = snap.Status == OperationStatus.Reloading &&
                !s_ProjectChangedSinceDomainLoad &&
                !s_ActivityObservedInOperation &&
                !CompilationFinished;
            bool isCleanUnobservedRefresh = snap.Kind == OperationKinds.Refresh &&
                s_ExecutedOperationId != snap.OperationId &&
                !s_RefreshRequired &&
                !s_ActivityObservedInOperation &&
                !CompilationFinished;
            bool isCleanRefresh = isCleanExecutedRefresh ||
                isPostReloadSettled ||
                isCleanUnobservedRefresh;
            int requiredSettledCount = isCleanRefresh ? CleanRefreshSettledUpdates : DirtyRefreshSettledUpdates;
            if (++s_SettledUpdateCount < requiredSettledCount)
            {
                return;
            }

            if (!scriptCompilationFailed)
            {
                PruneAssemblyErrorDiagnostics();
            }

            var diagnostics = WriteActiveErrorsToFile(persistScopedDiagnostics: false);
            bool hasErrors = scriptCompilationFailed || diagnostics.Any(d => s_IsErrorRegex.IsMatch(d));

            var result = new UnityRefreshResult
            {
                operationId = snap.OperationId,
                success = !hasErrors,
                interrupted = false,
                message = diagnostics.Count > 0 ? string.Join("\n", diagnostics) : (hasErrors ? "Compilation failed" : "")
            };
            string json = JsonUtility.ToJson(result, true);
            UnityCommandGate.PublishResult(UnityCommandGate.ReadSnapshot()?.Kind, snap.OperationId,
                UnityLeanMcpPaths.GetRefreshResultFile(snap.OperationId), json);
            RefreshErrorLogCapture.StopActiveCapture();
            RefreshErrorLogCapture.Clear();
            Interlocked.Exchange(ref s_CompilationPhase, (int)CompilationLifecyclePhase.None);
            s_RefreshRequired = false;
            s_ProjectChangedSinceDomainLoad = false;
            s_ObservedOperationId = null;
            s_ExecutedOperationId = null;
            s_ActivityObservedInOperation = false;
            s_SettledUpdateCount = 0;
        }

        internal static void WriteInterruptedRefreshResult(string operationId, string message)
        {
            var result = new UnityRefreshResult
            {
                operationId = operationId,
                success = false,
                interrupted = true,
                message = message
            };
            string json = JsonUtility.ToJson(result, true);
            UnityCommandGate.PublishResult(UnityCommandGate.ReadSnapshot()?.Kind, operationId,
                UnityLeanMcpPaths.GetRefreshResultFile(operationId), json);
        }

        internal static void ClearCapturedDiagnostics()
        {
            lock (s_DiagnosticsLock)
            {
                var active = UnityCommandGate.ReadSnapshot();
                RefreshErrorLogCapture.Clear(active?.OperationId);
            }
        }

        public static void DeleteDiagnosticsFile()
        {
            try
            {
                string diagnosticsPath = UnityLeanMcpPaths.DiagnosticsFile;
                if(File.Exists(diagnosticsPath))
                {
                    File.Delete(diagnosticsPath);
                }
            }
            catch(Exception e)
            {
                Debug.LogError($"UnityLeanMcp: Failed to delete compilation diagnostics file: {e}");
            }
        }

        public static List<string> WriteActiveErrorsToFile()
        {
            return WriteActiveErrorsToFile(persistScopedDiagnostics: true);
        }

        private static List<string> WriteActiveErrorsToFile(bool persistScopedDiagnostics)
        {
            var diagnostics = GetCapturedDiagnosticsSnapshot();
            try
            {
                if (persistScopedDiagnostics)
                {
                    RefreshErrorLogCapture.Persist();
                }
                string errorsPath = UnityLeanMcpPaths.DiagnosticsFile;

                if (diagnostics.Count > 0)
                {
                    WriteDiagnosticsFileAtomically(errorsPath, diagnostics);
                }
                else if (EditorUtility.scriptCompilationFailed)
                {
                    diagnostics.Add("UnityLeanMcp(1,1): error UC0001: Unity editor reports scriptCompilationFailed is true, but no compiler diagnostics were captured.");
                    WriteDiagnosticsFileAtomically(errorsPath, diagnostics);
                }
                else
                {
                    DeleteDiagnosticsFile();
                }
            }
            catch (Exception e)
            {
                Debug.LogError($"UnityLeanMcp: Failed to write active compilation errors: {e}");
                WriteFallbackDiagnosticsIfCompilationFailed($"Unity editor reports scriptCompilationFailed is true, but UnityLeanMcp failed to capture compiler diagnostics: {e.Message}");
            }
            return diagnostics;
        }

        private static void WriteDiagnosticsFileAtomically(string errorsPath, IEnumerable<string> lines)
        {
            try
            {
                string content = string.Join(Environment.NewLine, lines);
                UnityCommandGate.WriteAtomic(errorsPath, content, Guid.NewGuid().ToString("N"));
            }
            catch (Exception e)
            {
                Debug.LogError($"UnityLeanMcp: Failed to write diagnostics file atomically to {errorsPath}: {e}");
            }
        }

        private static void WriteFallbackDiagnosticsIfCompilationFailed(string message)
        {
            try
            {
                if(!EditorUtility.scriptCompilationFailed)
                {
                    DeleteDiagnosticsFile();
                    return;
                }

                string diagnosticsPath = UnityLeanMcpPaths.DiagnosticsFile;
                string diagnostic = $"UnityLeanMcp(1,1): error UC0001: {message}";
                WriteDiagnosticsFileAtomically(diagnosticsPath, new[] { diagnostic });
            }
            catch(Exception e)
            {
                Debug.LogError($"UnityLeanMcp: Failed to write fallback compilation diagnostics: {e}");
            }
        }
    }
}
