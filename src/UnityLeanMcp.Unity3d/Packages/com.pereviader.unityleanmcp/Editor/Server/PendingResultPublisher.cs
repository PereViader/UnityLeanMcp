using System;
using System.Diagnostics;
using System.Threading;
using UnityEditor;
using UnityEngine;

namespace UnityLeanMcp
{
    internal static class PendingResultPublisher
    {
        [Serializable]
        private sealed class PendingResult
        {
            public string Kind;
            public string OperationId;
            public string Path;
            public string Json;
        }

        private const string PendingResultKey = "UnityLeanMcp_PendingResult";
        private static volatile PendingResult s_PendingResult;
        private static long s_LastRetryTicks;
        private static volatile bool s_CoveragePending;
        private static bool s_RetryUpdateSubscribed;

        internal static bool HasAnyPendingResult => s_PendingResult != null;

        internal static bool IsRetryReady
        {
            get
            {
                PendingResult pending = s_PendingResult;
                if (pending == null || s_CoveragePending)
                {
                    return false;
                }

                if (pending.Kind == OperationKinds.Test &&
                    (UnityLeanMcpCompilationTracker.IsCompiling || UnityLeanMcpCompilationTracker.CompilationInProgress))
                {
                    return false;
                }

                long lastRetryTicks = Volatile.Read(ref s_LastRetryTicks);
                if (UnityCommandGate.RetryThrottleMs <= 0 || lastRetryTicks <= 0)
                {
                    return true;
                }

                double elapsedMs = (Stopwatch.GetTimestamp() - lastRetryTicks) * 1000.0 / Stopwatch.Frequency;
                return elapsedMs >= UnityCommandGate.RetryThrottleMs;
            }
        }

        internal static bool TryRestore(string activeOperationId)
        {
            string pendingJson = SessionState.GetString(PendingResultKey, null);
            if (string.IsNullOrEmpty(pendingJson))
            {
                return false;
            }

            PendingResult pending = null;
            try { pending = JsonUtility.FromJson<PendingResult>(pendingJson); } catch { }
            if (pending != null &&
                UnityLeanMcpPaths.IsValidOperationId(pending.OperationId) &&
                !string.IsNullOrEmpty(pending.Path) &&
                !string.IsNullOrEmpty(pending.Kind) &&
                pending.OperationId == activeOperationId)
            {
                s_CoveragePending = false;
                Volatile.Write(ref s_LastRetryTicks, 0);
                s_PendingResult = pending;
                RetryPendingResult();
                return true;
            }

            SessionState.EraseString(PendingResultKey);
            s_PendingResult = null;
            s_CoveragePending = false;
            return false;
        }

        internal static void ResetIfMatching(string opId)
        {
            if (s_PendingResult != null && (string.IsNullOrEmpty(opId) || s_PendingResult.OperationId == opId))
            {
                ResetInMemoryAndSession();
            }
        }

        internal static void ResetInMemoryAndSession()
        {
            SessionState.EraseString(PendingResultKey);
            s_PendingResult = null;
            Volatile.Write(ref s_LastRetryTicks, 0);
            s_CoveragePending = false;
            UnsubscribeRetryUpdate();
        }

        internal static void Publish(string kind, string opId, string path, string json)
        {
            if (kind != OperationKinds.Test)
            {
                lock (UnityCommandGate.SyncLock)
                {
                    if (!UnityCommandGate.IsOwnedBy(opId, kind)) return;
                    if (s_PendingResult != null && s_PendingResult.OperationId == opId) return;
                }

                if (!UnityLeanMcpPaths.IsValidOperationId(opId))
                {
                    WorkerDiagnosticsLogger.Warning(UnityLeanMcpPaths.LogFile,
                        "Discarding invalid pending result for " + kind + " " + opId);
                    ClearAndComplete(opId);
                    return;
                }

                // Fast path on synchronous main-thread non-test operations: attempt atomic
                // publication before persisting to SessionState. A domain reload cannot
                // interrupt synchronous managed execution here; if WriteAtomic fails, we
                // immediately persist the exact payload to SessionState before returning
                // to the Editor loop for paced retries.
                try
                {
                    UnityCommandGate.WriteAtomic(path, json, opId, attempts: 1);
                    ClearAndComplete(opId);
                    TryWriteDeferredStaticHistory(kind, opId, json);
                    return;
                }
                catch (Exception ex)
                {
                    lock (UnityCommandGate.SyncLock)
                    {
                        if (!UnityCommandGate.IsOwnedBy(opId, kind)) return;
                        var pending = new PendingResult { Kind = kind, OperationId = opId, Path = path, Json = json };
                        SessionState.SetString(PendingResultKey, JsonUtility.ToJson(pending));
                        s_CoveragePending = false;
                        Volatile.Write(ref s_LastRetryTicks, Stopwatch.GetTimestamp());
                        s_PendingResult = pending;
                        SubscribeRetryUpdate();
                    }

                    WorkerDiagnosticsLogger.Warning(UnityLeanMcpPaths.LogFile,
                        "Terminal result publication will retry for " + kind + " " + opId + ": " + ex.Message);
                    return;
                }
            }

            lock (UnityCommandGate.SyncLock)
            {
                if (!UnityCommandGate.IsOwnedBy(opId, kind)) return;
                if (s_PendingResult != null && s_PendingResult.OperationId == opId) return;
                var pending = new PendingResult { Kind = kind, OperationId = opId, Path = path, Json = json };
                SessionState.SetString(PendingResultKey, JsonUtility.ToJson(pending));
                s_CoveragePending = false;
                Volatile.Write(ref s_LastRetryTicks, 0);
                s_PendingResult = pending;
            }

            RetryPendingResult();
        }

        internal static bool HasPendingResult(string opId)
        {
            var pending = s_PendingResult;
            return pending != null && pending.OperationId == opId;
        }

        private static void SubscribeRetryUpdate()
        {
            if (s_RetryUpdateSubscribed)
            {
                return;
            }

            EditorApplication.update -= RetryPendingResult;
            EditorApplication.update += RetryPendingResult;
            s_RetryUpdateSubscribed = true;
        }

        private static void UnsubscribeRetryUpdate()
        {
            if (!s_RetryUpdateSubscribed)
            {
                return;
            }

            EditorApplication.update -= RetryPendingResult;
            s_RetryUpdateSubscribed = false;
        }

        private static void RetryPendingResult()
        {
            var pending = s_PendingResult;
            if (pending == null)
            {
                UnsubscribeRetryUpdate();
                return;
            }

            if (!UnityLeanMcpPaths.IsValidOperationId(pending.OperationId))
            {
                WorkerDiagnosticsLogger.Warning(UnityLeanMcpPaths.LogFile,
                    "Discarding invalid pending result for " + pending.Kind + " " + pending.OperationId);
                ClearAndComplete(pending.OperationId);
                return;
            }

            if (pending.Kind == OperationKinds.Test)
            {
                bool wasCoveragePending = s_CoveragePending;
                try
                {
                    CoverageCompletionOutcome coverageOutcome = RunTestsHandler.CompleteCoverageForTerminalResult(pending.OperationId);
                    if (coverageOutcome.HasOutcome && coverageOutcome.IsPending)
                    {
                        s_CoveragePending = true;
                        Volatile.Write(ref s_LastRetryTicks, Stopwatch.GetTimestamp());
                        SubscribeRetryUpdate();
                        return;
                    }

                    s_CoveragePending = false;
                    if (wasCoveragePending)
                    {
                        Volatile.Write(ref s_LastRetryTicks, 0);
                    }

                    if (coverageOutcome.HasOutcome)
                    {
                        IncludeCoverageOutcome(pending, coverageOutcome);
                    }
                }
                catch (Exception ex)
                {
                    s_CoveragePending = true;
                    Volatile.Write(ref s_LastRetryTicks, Stopwatch.GetTimestamp());
                    SubscribeRetryUpdate();
                    WorkerDiagnosticsLogger.Warning(UnityLeanMcpPaths.LogFile,
                        "Coverage completion will retry for " + pending.Kind + " " + pending.OperationId + ": " + ex.Message);
                    return;
                }
            }

            long now = Stopwatch.GetTimestamp();
            long lastRetryTicks = Volatile.Read(ref s_LastRetryTicks);
            if (UnityCommandGate.RetryThrottleMs > 0 && lastRetryTicks > 0)
            {
                double elapsedMs = (now - lastRetryTicks) * 1000.0 / Stopwatch.Frequency;
                if (elapsedMs < UnityCommandGate.RetryThrottleMs)
                {
                    SubscribeRetryUpdate();
                    return;
                }
            }
            Volatile.Write(ref s_LastRetryTicks, now);

            try
            {
                UnityCommandGate.WriteAtomic(pending.Path, pending.Json, pending.OperationId, attempts: 1);
                if (pending.Kind == OperationKinds.Test)
                {
                    RunTestsHandler.CleanupTestRun(pending.OperationId);
                }
                ClearAndComplete(pending.OperationId);
                TryWriteDeferredStaticHistory(pending.Kind, pending.OperationId, pending.Json);
            }
            catch (Exception ex)
            {
                SubscribeRetryUpdate();
                WorkerDiagnosticsLogger.Warning(UnityLeanMcpPaths.LogFile,
                    "Terminal result publication will retry for " + pending.Kind + " " + pending.OperationId + ": " + ex.Message);
            }
        }

        private static void TryWriteDeferredStaticHistory(string kind, string operationId, string json)
        {
            if (kind == OperationKinds.Test)
            {
                UnityCommandGate.TryWriteStaticHistory(UnityLeanMcpPaths.TestResultsFile, json, operationId);
            }
            else if (kind == OperationKinds.Refresh || kind == OperationKinds.Recompile)
            {
                UnityCommandGate.TryWriteStaticHistory(UnityLeanMcpPaths.RefreshResultFile, json, operationId);
            }
        }

        private static void ClearAndComplete(string operationId)
        {
            lock (UnityCommandGate.SyncLock)
            {
                if (s_PendingResult != null && s_PendingResult.OperationId == operationId)
                {
                    SessionState.EraseString(PendingResultKey);
                    s_PendingResult = null;
                    Volatile.Write(ref s_LastRetryTicks, 0);
                    s_CoveragePending = false;
                    UnsubscribeRetryUpdate();
                }

                if (!string.IsNullOrEmpty(operationId))
                {
                    UnityCommandGate.Complete(operationId);
                }
            }
        }

        private static void IncludeCoverageOutcome(PendingResult pending, CoverageCompletionOutcome outcome)
        {
            string status = outcome.ToProtocolStatus();
            if (string.IsNullOrEmpty(status)) return;
            string message = outcome.Message ?? "";
            UnityTestRunResult result;
            try { result = JsonUtility.FromJson<UnityTestRunResult>(pending.Json); }
            catch { return; }
            if (result == null || (result.coverageStatus == status && result.coverageMessage == message))
                return;
            result.coverageStatus = status;
            result.coverageMessage = message;
            pending.Json = JsonUtility.ToJson(result, false);
            SessionState.SetString(PendingResultKey, JsonUtility.ToJson(pending));
        }
    }
}
