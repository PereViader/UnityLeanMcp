using System;
using System.IO;
using UnityEngine;

namespace UnityLeanMcp
{
    internal abstract class CompilationCommandHandlerBase : ICommandHandler
    {
        public CommandExecutionTarget ExecutionTarget => CommandExecutionTarget.EditModeOnly;
        public bool IsMutating => true;
        public bool RequiresCompilationSettled => false;
        string ICommandHandler.OperationKind => OperationKind;
        public virtual bool ShouldSkipInPlayMode(string payload) => false;

        internal string Kind => OperationKind;
        protected abstract string OperationKind { get; }
        protected abstract string StatusWord { get; }
        protected abstract void ExecuteCompilation();

        protected virtual bool TryParsePayload(string payload, out string operationId)
        {
            operationId = payload?.Trim();
            return UnityLeanMcpPaths.IsValidOperationId(operationId);
        }

        public void Handle(string payload, StreamWriter writer)
        {
            if (!TryParsePayload(payload, out string operationId))
            {
                writer.WriteLine("ERROR: Missing or invalid operation id");
                return;
            }

            if (File.Exists(UnityLeanMcpPaths.GetRefreshResultFile(operationId)))
            {
                writer.WriteLine(StatusWord);
                return;
            }

            var begin = UnityCommandGate.TryBegin(OperationKind, operationId, OperationStatus.Requested, out var busyReason);
            if (begin == BeginGateResult.Cancelled)
            {
                writer.WriteLine("INTERRUPTION Operation was cancelled before admission.");
                return;
            }
            if (begin == BeginGateResult.Invalid)
            {
                writer.WriteLine("ERROR: Missing or invalid operation id");
                return;
            }

            if (begin == BeginGateResult.Busy)
            {
                writer.WriteLine($"BUSY {busyReason}");
                return;
            }

            // A disconnected caller must not prevent already admitted work.
            try
            {
                writer.WriteLine(StatusWord);
                writer.Flush();
            }
            catch (IOException) { }
            catch (ObjectDisposedException) { }

            if (begin == BeginGateResult.AlreadyStarted)
            {
                return;
            }

            try
            {
                UnityLeanMcpCompilationTracker.ClearCapturedDiagnostics();
                RefreshErrorLogCapture.StartCapture(operationId);
                UnityLeanMcpCompilationTracker.BeginOperationExecution(operationId);
                UnityCommandGate.Update(operationId, OperationKind == OperationKinds.Refresh ? OperationStatus.Refreshing : OperationStatus.Recompiling);
                ExecuteCompilation();
            }
            catch (Exception ex)
            {
                RefreshErrorLogCapture.StopActiveCapture();
                UnityLeanMcpCompilationTracker.EndOperationExecutionFailed();
                var result = new UnityRefreshResult { operationId = operationId, success = false, message = ex.ToString() };
                UnityCommandGate.PublishResult(OperationKind, operationId,
                    UnityLeanMcpPaths.GetRefreshResultFile(operationId), JsonUtility.ToJson(result, true));
            }
            finally
            {
                UnityLeanMcpCompilationTracker.RefreshPending = false;
                UnityLeanMcpCompilationTracker.ObserveOperationUntilSettled();
            }
        }
    }
}
