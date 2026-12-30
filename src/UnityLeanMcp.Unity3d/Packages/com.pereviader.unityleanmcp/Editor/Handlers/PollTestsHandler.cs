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
    }
}
