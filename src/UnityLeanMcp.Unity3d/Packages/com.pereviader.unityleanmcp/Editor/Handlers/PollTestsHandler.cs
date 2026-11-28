using System;
using System.IO;

namespace UnityLeanMcp
{
    internal class PollTestsHandler : ICommandHandler
    {
        public CommandExecutionTarget ExecutionTarget => CommandExecutionTarget.WorkerThread;
        public bool IsMutating => false;
        public bool RequiresCompilationSettled => false;

        public void Handle(string payload, StreamWriter writer)
        {
            string operationId = payload?.Trim();
            if (!string.IsNullOrEmpty(operationId) && !UnityLeanMcpPaths.IsValidOperationId(operationId))
            {
                writer.WriteLine("ERROR: Missing or invalid operation id");
                return;
            }

            string resultFilePath = UnityLeanMcpPaths.GetTestResultsFile(operationId);
            PollHelper.PollOperationResult(
                operationId,
                OperationKinds.Test,
                resultFilePath,
                writer,
                WriteTerminalResult,
                w =>
                {
                    if (RunTestsHandler.TryReadRunningStateJson(operationId, out string json))
                    {
                        w.WriteLine($"RUNNING {ProtocolCodec.EscapeLine(json)}");
                        return true;
                    }
                    return false;
                });
        }

        private static void WriteTerminalResult(WorkerOperationResultSnapshot res, StreamWriter writer)
        {
            string skipStr = res.SkipCount > 0 ? $", {res.SkipCount} skipped" : "";
            if (res.Success)
            {
                writer.WriteLine($"SUCCESS {res.PassCount} passed{skipStr}");
            }
            else if (res.Interrupted)
            {
                writer.WriteLine($"INTERRUPTION {PollHelper.EscapeLine(res.Message)}");
            }
            else if (!string.IsNullOrEmpty(res.Message))
            {
                writer.WriteLine($"FAILURE {PollHelper.EscapeLine(res.Message)}");
            }
            else
            {
                writer.WriteLine($"FAILURE {res.FailCount} failed, {res.PassCount} passed{skipStr}");
            }
        }
    }
}
