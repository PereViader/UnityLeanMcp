using System;
using System.IO;

namespace UnityLeanMcp
{
    internal enum OperationCancelResult
    {
        Cancelled,
        Cancelling,
        NotCancelable,
        NotFound
    }

    internal class CancelOperationHandler : ICommandHandler
    {
        public CommandExecutionTarget ExecutionTarget => CommandExecutionTarget.WorkerThread;
        public bool IsMutating => false;
        public bool RequiresCompilationSettled => false;

        public void Handle(string payload, StreamWriter writer)
        {
            string operationId = payload?.Trim();
            CancelActiveOperation(operationId, writer);
        }

        public static void CancelActiveOperation(string operationId, StreamWriter writer)
        {
            operationId = operationId?.Trim();
            if (string.IsNullOrWhiteSpace(operationId))
            {
                writer.WriteLine("NO_OPERATION");
                writer.Flush();
                return;
            }

            if (!UnityLeanMcpPaths.IsValidOperationId(operationId))
            {
                writer.WriteLine("ERROR: Missing or invalid operation id");
                writer.Flush();
                return;
            }

            // Record intent atomically with admission, including requests still
            // queued on the main thread or arriving after this connection.
            if (!UnityCommandGate.TryRequestCancellation(operationId, out var operation))
            {
                writer.WriteLine("RELOADING");
                writer.Flush();
                return;
            }
            if (operation == null)
            {
                if (IsTerminalInterruptedResult(operationId))
                {
                    writer.WriteLine("CANCELLED");
                    writer.Flush();
                    return;
                }

                writer.WriteLine("NO_OPERATION");
                writer.Flush();
                return;
            }

            if (operation.OperationId != operationId)
            {
                writer.WriteLine($"MISMATCH {operation.OperationId}");
                writer.Flush();
                return;
            }

            OperationCancelResult result = CancelRouteHook != null
                ? CancelRouteHook(operation.Kind, operationId)
                : RouteCancellation(operation.Kind, operationId);

            if (result == OperationCancelResult.Cancelled || result == OperationCancelResult.Cancelling)
            {
                var currentOp = UnityCommandGate.ReadSnapshot();
                bool finished = currentOp == null ||
                    !string.Equals(currentOp.OperationId, operationId, StringComparison.Ordinal) ||
                    IsTerminalInterruptedResult(operation.Kind, operationId);
                writer.WriteLine(finished ? "CANCELLED" : "CANCELLING");
                writer.Flush();
                return;
            }

            if (IsTerminalInterruptedResult(operation.Kind, operationId))
            {
                writer.WriteLine("CANCELLED");
                writer.Flush();
                return;
            }

            switch (result)
            {
                case OperationCancelResult.NotFound:
                    writer.WriteLine("NO_OPERATION");
                    break;
                case OperationCancelResult.NotCancelable:
                default:
                    writer.WriteLine("NOT_CANCELABLE");
                    break;
            }
            writer.Flush();
        }

#nullable enable
        internal static Func<string, string, OperationCancelResult>? CancelRouteHook;
#nullable restore

        private static OperationCancelResult RouteCancellation(string kind, string operationId)
        {
            if (string.Equals(kind, OperationKinds.Test, StringComparison.OrdinalIgnoreCase))
                return RunTestsHandler.CancelActiveTestRun(operationId);
            if (string.Equals(kind, OperationKinds.Eval, StringComparison.OrdinalIgnoreCase))
            {
                if (!OperationExecutionEngine.TryCancel(operationId) &&
                    !UnityCommandGate.IsOwnedBy(operationId, OperationKinds.Eval))
                {
                    return OperationCancelResult.NotCancelable;
                }
                return IsTerminalInterruptedResult(OperationKinds.Eval, operationId)
                    ? OperationCancelResult.Cancelled
                    : OperationCancelResult.Cancelling;
            }
            return OperationCancelResult.NotCancelable;
        }

        internal static bool IsTerminalInterruptedResult(string operationId)
        {
            if (!UnityLeanMcpPaths.IsValidOperationId(operationId))
            {
                return false;
            }

            return IsTerminalInterruptedResultFile(UnityLeanMcpPaths.GetTestResultsFile(operationId), operationId)
                || IsTerminalInterruptedResultFile(UnityLeanMcpPaths.GetEvalResultFile(operationId), operationId)
                || IsTerminalInterruptedRefreshResult(UnityLeanMcpPaths.GetRefreshResultFile(operationId), operationId);
        }

        internal static bool IsTerminalInterruptedResult(string kind, string operationId)
        {
            if (!UnityLeanMcpPaths.IsValidOperationId(operationId))
            {
                return false;
            }

            if (string.Equals(kind, OperationKinds.Test, StringComparison.OrdinalIgnoreCase))
            {
                return IsTerminalInterruptedResultFile(UnityLeanMcpPaths.GetTestResultsFile(operationId), operationId);
            }

            if (string.Equals(kind, OperationKinds.Eval, StringComparison.OrdinalIgnoreCase))
            {
                return IsTerminalInterruptedResultFile(UnityLeanMcpPaths.GetEvalResultFile(operationId), operationId);
            }

            if (string.Equals(kind, OperationKinds.Refresh, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(kind, OperationKinds.Recompile, StringComparison.OrdinalIgnoreCase))
            {
                return IsTerminalInterruptedRefreshResult(UnityLeanMcpPaths.GetRefreshResultFile(operationId), operationId);
            }

            return IsTerminalInterruptedResult(operationId);
        }

        private static bool IsTerminalInterruptedResultFile(string path, string operationId)
        {
            return !string.IsNullOrEmpty(path)
                && WorkerThreadSnapshots.TryReadOperationResult(path, out var result)
                && result.OperationId == operationId
                && (result.Interrupted
                    || result.ResultState == OperationStatus.Cancelled
                    || result.ResultState == OperationStatus.Interrupted);
        }

        private static bool IsTerminalInterruptedRefreshResult(string path, string operationId)
        {
            return !string.IsNullOrEmpty(path)
                && WorkerThreadSnapshots.TryReadRefreshResult(path, out var result)
                && result.OperationId == operationId
                && result.Interrupted;
        }
    }
}
