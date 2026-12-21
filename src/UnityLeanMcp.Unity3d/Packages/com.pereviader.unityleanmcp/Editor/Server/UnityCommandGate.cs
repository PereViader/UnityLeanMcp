using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using UnityEditor;
using UnityEngine;

namespace UnityLeanMcp
{
    public enum BeginGateResult
    {
        Started,
        AlreadyStarted,
        Busy,
        Invalid,
        Cancelled
    }

    [Serializable]
    public sealed class ActiveOperationSnapshot
    {
        public string Kind;
        public string OperationId;
        public string Status;
        public long StartTime;

        public ActiveOperationSnapshot() { }

        public ActiveOperationSnapshot(string kind, string operationId, string status = null, long startTime = 0)
        {
            Kind = kind;
            OperationId = operationId;
            Status = status;
            StartTime = startTime;
        }
    }

    public static class UnityCommandGate
    {
        internal static int RetryThrottleMs = 100;
        internal const string SessionKey = "UnityLeanMcp_ActiveOp";
        private static readonly object s_Lock = new object();
        // Keep cancelled IDs until domain unload so delayed dispatches and same-ID
        // retries cannot start after the caller has received NO_OPERATION.
        private static readonly HashSet<string> s_CancellationRequests = new HashSet<string>(StringComparer.Ordinal);
        private static bool s_AcceptingCancellationRequests = true;
        private static volatile ActiveOperationSnapshot s_Snapshot;

        internal static object SyncLock => s_Lock;
        internal static void AcceptCancellationRequests() => s_AcceptingCancellationRequests = true;
        internal static void SetSnapshot(ActiveOperationSnapshot snapshot)
        {
            s_Snapshot = snapshot;
            EditorWakeUpScheduler.NotifyActivityChanged();
        }

        public static void InitializeMainThread() => DomainReloadRecovery.InitializeMainThread();

        // Called lock-free from background worker threads
        public static ActiveOperationSnapshot ReadSnapshot() => s_Snapshot;

        // Worker-safe: shares the admission lock but never calls Unity APIs.
        internal static bool TryRequestCancellation(string opId, out ActiveOperationSnapshot operation)
        {
            lock (s_Lock)
            {
                operation = s_Snapshot;
                if (!s_AcceptingCancellationRequests || !UnityLeanMcpPaths.IsValidOperationId(opId))
                    return false;
                s_CancellationRequests.Add(opId);
                return true;
            }
        }

        internal static bool IsCancellationRequested(string opId)
        {
            lock (s_Lock) return opId != null && s_CancellationRequests.Contains(opId);
        }

        // Main-thread reload boundary: retain intent for backing work that survives.
        internal static void PersistCancellationRequest()
        {
            lock (s_Lock)
            {
                if (s_Snapshot != null && s_CancellationRequests.Contains(s_Snapshot.OperationId) &&
                    (s_Snapshot.Kind == OperationKinds.Test || s_Snapshot.Kind == OperationKinds.Eval))
                    Update(s_Snapshot.OperationId, OperationStatus.Cancelling);
            }
        }

        internal static void SuspendCancellationForReload()
        {
            lock (s_Lock)
            {
                // Every acknowledged request is included in the native state;
                // later workers must retry against the next domain instead.
                s_AcceptingCancellationRequests = false;
                PersistCancellationRequest();
            }
        }

        // Called on main thread to begin operation
        public static BeginGateResult TryBegin(string kind, string opId, string status, out string busyReason)
        {
            if (!UnityLeanMcpPaths.IsValidOperationId(opId) || string.IsNullOrWhiteSpace(kind))
            {
                busyReason = "invalid";
                return BeginGateResult.Invalid;
            }

            lock (s_Lock)
            {
                if (s_Snapshot != null)
                {
                    if (s_Snapshot.OperationId == opId && string.Equals(s_Snapshot.Kind, kind, StringComparison.OrdinalIgnoreCase))
                    {
                        busyReason = null;
                        return BeginGateResult.AlreadyStarted;
                    }

                    busyReason = $"{s_Snapshot.Kind} {s_Snapshot.OperationId}";
                    return BeginGateResult.Busy;
                }

                if (s_CancellationRequests.Contains(opId))
                {
                    busyReason = null;
                    return BeginGateResult.Cancelled;
                }

                if (!RunTestsHandler.TryGetTestRunnerActiveState(out bool testRunActive) || testRunActive)
                {
                    busyReason = "test";
                    return BeginGateResult.Busy;
                }

                if (EditorApplication.isCompiling)
                {
                    busyReason = "compile";
                    return BeginGateResult.Busy;
                }

                var op = new ActiveOperationSnapshot
                {
                    Kind = kind,
                    OperationId = opId,
                    Status = status,
                    StartTime = DateTime.UtcNow.Ticks
                };

                // Safe publication ordering: Persist to native SessionState first, then publish volatile snapshot
                SessionState.SetString(SessionKey, JsonUtility.ToJson(op));
                s_Snapshot = op;
                busyReason = null;
            }

            EditorWakeUpScheduler.NotifyActivityChanged();
            return BeginGateResult.Started;
        }

        public static bool Update(string opId, string status)
        {
            lock (s_Lock)
            {
                if (s_Snapshot != null && s_Snapshot.OperationId == opId)
                {
                    var updated = new ActiveOperationSnapshot(s_Snapshot.Kind, s_Snapshot.OperationId, status, s_Snapshot.StartTime);
                    SessionState.SetString(SessionKey, JsonUtility.ToJson(updated));
                    s_Snapshot = updated;
                    return true;
                }
                return false;
            }
        }

        // Called on the main thread only after terminal publication or proven non-admission.
        public static void Complete(string opId)
        {
            lock (s_Lock)
            {
                if (s_Snapshot != null && (string.IsNullOrEmpty(opId) || s_Snapshot.OperationId == opId))
                {
                    PendingResultPublisher.ResetIfMatching(opId);
                    if (string.Equals(s_Snapshot.Kind, OperationKinds.Test, StringComparison.OrdinalIgnoreCase))
                    {
                        DomainReloadRecovery.Unsubscribe();
                    }
                    // Safe publication ordering: Erase native SessionState first, then clear volatile snapshot
                    SessionState.EraseString(SessionKey);
                    s_Snapshot = null;
                }
            }
            EditorWakeUpScheduler.NotifyActivityChanged();
        }

        public static void ForceReset()
        {
            lock (s_Lock)
            {
                s_CancellationRequests.Clear();
                s_AcceptingCancellationRequests = true;
                PendingResultPublisher.ResetInMemoryAndSession();
                DomainReloadRecovery.Unsubscribe();
                RunTestsHandler.StopActiveRunMonitoring(null);
                RunTestsHandler.StopTestRunnerCleanupDrain();
                CoverageLifecycleManager.ClearCoverageAttempt();
                CoverageLifecycleManager.ClearCapturedCoverage();
                SessionState.EraseString(SessionKey);
                s_Snapshot = null;
            }
            EditorWakeUpScheduler.NotifyActivityChanged();
        }

        public static bool IsOwnedBy(string opId, string kind)
        {
            var snap = s_Snapshot;
            if (snap == null) return false;
            if (snap.OperationId != opId) return false;
            return kind == null || string.Equals(snap.Kind, kind, StringComparison.OrdinalIgnoreCase);
        }

        internal static void PublishResult(string kind, string opId, string path, string json) =>
            PendingResultPublisher.Publish(kind, opId, path, json);

        internal static bool HasPendingResult(string opId) =>
            PendingResultPublisher.HasPendingResult(opId);

#nullable enable
        internal static Action<string, string, string>? WriteAtomicHook;
#nullable restore

        internal static void WriteAtomic(string path, string content, string operationId, int attempts = 5)
        {
            if (WriteAtomicHook != null)
            {
                WriteAtomicHook(path, content, operationId);
                return;
            }

            AtomicFileWriter.Write(path, content, operationId, attempts);
        }

        /// <summary>
        /// Attempts to update a shared history snapshot without allowing
        /// contention on that non-authoritative file to affect the durable
        /// operation result.
        /// </summary>
        internal static bool TryWriteStaticHistory(string path, string content, string operationId)
        {
            if (UnityLeanMcpStaticHistoryWriter.TryWrite(path, content, out var failure))
            {
                return true;
            }

            UnityEngine.Debug.LogWarning($"UnityLeanMcp: Failed to update static history for operation '{operationId}': {failure.Message}");
            return false;
        }

        internal static void WriteInterruptedResult(string kind, string opId, string message)
        {
            Update(opId, OperationStatus.Interrupted);
            string path = UnityLeanMcpPaths.GetResultFilePath(kind, opId);
            var result = new UnityOperationResult
            {
                operationId = opId,
                runId = opId,
                success = false,
                interrupted = true,
                resultState = OperationStatus.Interrupted,
                message = message
            };
            string json = JsonUtility.ToJson(result, false);
            PublishResult(kind, opId, path, json);
        }
    }
}
