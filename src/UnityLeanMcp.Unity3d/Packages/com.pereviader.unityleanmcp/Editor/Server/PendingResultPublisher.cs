using System;
using System.Diagnostics;
using System.IO;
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

        internal static bool HasAnyPendingResult => s_PendingResult != null;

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
                s_PendingResult = pending;
                s_LastRetryTicks = 0;
                EditorApplication.update -= RetryPendingResult;
                EditorApplication.update += RetryPendingResult;
                RetryPendingResult();
                return true;
            }

            SessionState.EraseString(PendingResultKey);
            s_PendingResult = null;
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
            s_LastRetryTicks = 0;
            EditorApplication.update -= RetryPendingResult;
        }

        internal static void Publish(string kind, string opId, string path, string json)
        {
            lock (UnityCommandGate.SyncLock)
            {
                if (!UnityCommandGate.IsOwnedBy(opId, kind)) return;
                if (s_PendingResult != null && s_PendingResult.OperationId == opId) return;
                var pending = new PendingResult { Kind = kind, OperationId = opId, Path = path, Json = json };
                SessionState.SetString(PendingResultKey, JsonUtility.ToJson(pending));
                s_PendingResult = pending;
                s_LastRetryTicks = 0;
                EditorApplication.update -= RetryPendingResult;
                EditorApplication.update += RetryPendingResult;
            }

            RetryPendingResult();
        }

        internal static bool HasPendingResult(string opId)
        {
            var pending = s_PendingResult;
            return pending != null && pending.OperationId == opId;
        }

        private static void RetryPendingResult()
        {
            var pending = s_PendingResult;
            if (pending == null) return;

            if (!UnityLeanMcpPaths.IsValidOperationId(pending.OperationId))
            {
                WorkerDiagnosticsLogger.Warning(UnityLeanMcpPaths.LogFile,
                    "Discarding invalid pending result for " + pending.Kind + " " + pending.OperationId);
                ClearAndComplete(pending.OperationId);
                return;
            }

            if (pending.Kind == OperationKinds.Test)
            {
                try
                {
                    CoverageCompletionOutcome coverageOutcome = RunTestsHandler.CompleteCoverageForTerminalResult(pending.OperationId);
                    if (coverageOutcome.HasOutcome)
                    {
                        if (coverageOutcome.IsPending)
                            return;
                        IncludeCoverageOutcome(pending, coverageOutcome);
                    }
                }
                catch (Exception ex)
                {
                    WorkerDiagnosticsLogger.Warning(UnityLeanMcpPaths.LogFile,
                        "Coverage completion will retry for " + pending.Kind + " " + pending.OperationId + ": " + ex.Message);
                    return;
                }
            }

            long now = Stopwatch.GetTimestamp();
            if (UnityCommandGate.RetryThrottleMs > 0 && s_LastRetryTicks > 0)
            {
                double elapsedMs = (now - s_LastRetryTicks) * 1000.0 / Stopwatch.Frequency;
                if (elapsedMs < UnityCommandGate.RetryThrottleMs)
                    return;
            }
            s_LastRetryTicks = now;

            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(pending.Path));
                UnityCommandGate.WriteAtomic(pending.Path, pending.Json, pending.OperationId, attempts: 1);
                if (pending.Kind == OperationKinds.Test)
                {
                    UnityCommandGate.TryWriteStaticHistory(UnityLeanMcpPaths.TestResultsFile, pending.Json, pending.OperationId);
                    RunTestsHandler.CleanupTestRun(pending.OperationId);
                }
                else if (pending.Kind == OperationKinds.Refresh || pending.Kind == OperationKinds.Recompile)
                {
                    UnityCommandGate.TryWriteStaticHistory(UnityLeanMcpPaths.RefreshResultFile, pending.Json, pending.OperationId);
                }
                ClearAndComplete(pending.OperationId);
            }
            catch (Exception ex)
            {
                WorkerDiagnosticsLogger.Warning(UnityLeanMcpPaths.LogFile,
                    "Terminal result publication will retry for " + pending.Kind + " " + pending.OperationId + ": " + ex.Message);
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
                    s_LastRetryTicks = 0;
                    EditorApplication.update -= RetryPendingResult;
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
            pending.Json = JsonUtility.ToJson(result, true);
            SessionState.SetString(PendingResultKey, JsonUtility.ToJson(pending));
        }
    }
}
