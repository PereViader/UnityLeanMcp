using System;
using UnityEditor;
using UnityEngine;

namespace UnityLeanMcp
{
    internal static class DomainReloadRecovery
    {
        internal static void InitializeMainThread()
        {
            lock (UnityCommandGate.SyncLock)
            {
                UnityCommandGate.AcceptCancellationRequests();
                string json = SessionState.GetString(UnityCommandGate.SessionKey, null);
                if (string.IsNullOrEmpty(json))
                {
                    PendingResultPublisher.ResetInMemoryAndSession();
                    UnityCommandGate.SetSnapshot(null);
                    return;
                }

                ActiveOperationSnapshot op = null;
                try { op = JsonUtility.FromJson<ActiveOperationSnapshot>(json); } catch { }

                if (op == null || string.IsNullOrEmpty(op.Kind) || !UnityLeanMcpPaths.IsValidOperationId(op.OperationId))
                {
                    SessionState.EraseString(UnityCommandGate.SessionKey);
                    PendingResultPublisher.ResetInMemoryAndSession();
                    UnityCommandGate.SetSnapshot(null);
                    return;
                }

                UnityCommandGate.SetSnapshot(op);
                if (PendingResultPublisher.TryRestore(op.OperationId))
                {
                    return;
                }

                if (op.Status == OperationStatus.Interrupted)
                {
                    UnityCommandGate.WriteInterruptedResult(op.Kind, op.OperationId, "Operation interrupted by domain reload.");
                    return;
                }

                if ((op.Kind == OperationKinds.Refresh || op.Kind == OperationKinds.Recompile) &&
                    op.Status == OperationStatus.Requested)
                {
                    UnityCommandGate.WriteInterruptedResult(op.Kind, op.OperationId, "Compilation request interrupted before execution by domain reload.");
                    return;
                }

                if (string.Equals(op.Kind, OperationKinds.Eval, StringComparison.OrdinalIgnoreCase))
                {
                    UnityCommandGate.WriteInterruptedResult(op.Kind, op.OperationId, "Operation interrupted by domain reload.");
                    return;
                }

                if (string.Equals(op.Kind, OperationKinds.Test, StringComparison.OrdinalIgnoreCase))
                {
                    EditorApplication.update -= RecoverTestRun;
                    EditorApplication.update += RecoverTestRun;
                    return;
                }

                if (!(string.Equals(op.Kind, OperationKinds.Refresh, StringComparison.OrdinalIgnoreCase) ||
                      string.Equals(op.Kind, OperationKinds.Recompile, StringComparison.OrdinalIgnoreCase)))
                {
                    SessionState.EraseString(UnityCommandGate.SessionKey);
                    PendingResultPublisher.ResetInMemoryAndSession();
                    UnityCommandGate.SetSnapshot(null);
                }
            }
        }

        internal static void Unsubscribe()
        {
            EditorApplication.update -= RecoverTestRun;
        }

        private static void RecoverTestRun()
        {
            var operation = UnityCommandGate.ReadSnapshot();
            if (operation == null || operation.Kind != OperationKinds.Test || PendingResultPublisher.HasPendingResult(operation.OperationId))
            {
                EditorApplication.update -= RecoverTestRun;
                return;
            }

            if (!RunTestsHandler.TryGetTestRunnerActiveState(out bool isActive)) return;
            if (isActive)
            {
                return;
            }

            EditorApplication.update -= RecoverTestRun;
            string coveragePhase = CoverageLifecycleManager.GetCoverageAttemptPhase(operation.OperationId);
            if (CoverageAttemptPhase.IsPreparationPhase(coveragePhase))
            {
                RunTestsHandler.ScheduleCoveragePreparation(operation.OperationId);
                return;
            }

            if (operation.Status == OperationStatus.Cancelling || RunTestsHandler.IsCancellationRequested(operation.OperationId))
            {
                RunTestsHandler.WriteCancelledResult(operation.OperationId);
            }
            else
            {
                UnityCommandGate.WriteInterruptedResult(OperationKinds.Test, operation.OperationId, "Test run was interrupted by an unexpected domain reload.");
            }
        }
    }
}
