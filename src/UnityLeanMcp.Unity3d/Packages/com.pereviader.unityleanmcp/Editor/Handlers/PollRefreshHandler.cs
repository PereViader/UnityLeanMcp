using System;
using System.IO;

namespace UnityLeanMcp
{
    internal class PollRefreshHandler : ICommandHandler
    {
        public CommandExecutionTarget ExecutionTarget => CommandExecutionTarget.WorkerThread;
        public bool IsMutating => false;
        public bool RequiresCompilationSettled => false;

        public void Handle(string payload, StreamWriter writer)
        {
            string response = GetRefreshPollResponse(payload);
            writer.WriteLine(response);
        }

        private string GetRefreshPollResponse(string payload)
        {
            string operationId = payload?.Trim();
            if (!string.IsNullOrEmpty(operationId) && !UnityLeanMcpPaths.IsValidOperationId(operationId))
            {
                return "ERROR Invalid refresh operation id.";
            }

            bool isCorrelated = !string.IsNullOrEmpty(operationId);
            string resultPath = isCorrelated ? UnityLeanMcpPaths.GetRefreshResultFile(operationId) : null;

            if (isCorrelated && File.Exists(resultPath))
            {
                return "DONE";
            }

            var operation = UnityCommandGate.ReadSnapshot();
            if (operation != null)
            {
                if (isCorrelated)
                {
                    if (operation.OperationId == operationId && IsRefreshOrRecompile(operation.Kind))
                    {
                        return "COMPILING";
                    }

                    return $"BUSY {operation.Kind} {operation.OperationId}";
                }

                if (IsRefreshOrRecompile(operation.Kind))
                {
                    return "COMPILING";
                }

                return $"BUSY {operation.Kind} {operation.OperationId}";
            }

            if (isCorrelated)
            {
                return File.Exists(resultPath) ? "DONE" : "IDLE";
            }

            if (UnityLeanMcpCompilationTracker.RefreshPending ||
                UnityLeanMcpCompilationTracker.CompilationInProgress ||
                UnityLeanMcpCompilationTracker.IsCompiling)
            {
                return "COMPILING";
            }

            if (UnityLeanMcpCompilationTracker.IsUpdating)
            {
                return "UPDATING";
            }

            if (UnityLeanMcpCompilationTracker.ScriptCompilationFailed)
            {
                return "COMPILATION_ERROR";
            }

            if (EditorWakeUpScheduler.IsTestRunnerCleanupDraining)
            {
                return "BUSY test";
            }

            if (UnityLeanMcpServer.IsPlayModeActive)
            {
                return "PLAYMODE";
            }

            if (UnityLeanMcpServer.IsPlayModeChanging)
            {
                return "BUSY playmode";
            }

            return "READY";
        }

        private static bool IsRefreshOrRecompile(string kind)
        {
            return string.Equals(kind, OperationKinds.Refresh, StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(kind, OperationKinds.Recompile, StringComparison.OrdinalIgnoreCase);
        }
    }
}
