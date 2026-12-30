using System;
using System.IO;

namespace UnityLeanMcp
{
    internal static class PollHelper
    {
        public static void PollOperationResult(
            string operationId,
            string expectedKind,
            string resultFilePath,
            StreamWriter writer,
            Func<StreamWriter, bool> tryWriteRunningResponse = null)
        {
            bool HasCorrelatedResultFile() =>
                !string.IsNullOrEmpty(operationId) &&
                !string.IsNullOrEmpty(resultFilePath) &&
                File.Exists(resultFilePath);

            // 1. Matching terminal results are authoritative. Clients read the
            // correlated file directly from disk, so workers never parse JSON payloads.
            if (HasCorrelatedResultFile())
            {
                writer.WriteLine("DONE");
                return;
            }

            if (tryWriteRunningResponse != null && tryWriteRunningResponse(writer))
            {
                return;
            }

            // 2. Fallback to command gate for busy vs idle state
            var operation = UnityCommandGate.ReadSnapshot();
            if (operation != null)
            {
                if ((!string.IsNullOrEmpty(operationId) && operation.OperationId != operationId) ||
                    !string.Equals(operation.Kind, expectedKind, StringComparison.OrdinalIgnoreCase))
                {
                    writer.WriteLine($"BUSY {operation.Kind} {operation.OperationId}");
                }
                else
                {
                    writer.WriteLine("RUNNING");
                }
            }
            else
            {
                // Re-check terminal result file before declaring IDLE to avoid boundary race condition
                // where the result file was durable and ownership was cleared right as polling occurred.
                writer.WriteLine(HasCorrelatedResultFile() ? "DONE" : "IDLE");
            }
        }
    }
}
