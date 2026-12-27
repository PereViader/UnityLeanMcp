namespace UnityLeanMcp
{
    /// <summary>
    /// Shared <c>Temp/</c> IPC file names and correlated result file name helpers
    /// used by both the MCP host and the Unity Editor package.
    /// </summary>
    internal static class IpcFileNames
    {
        public const string TempDirectory = "Temp";
        public const string CompilationErrors = "unity_compilation_errors.txt";
        public const string Port = "unity_lean_mcp_port.txt";
        public const string TestRunning = "unity_test_running.txt";

        public const string RefreshResult = "unity_refresh_result.json";
        public const string TestResults = "unity_test_results.json";
        public const string EvalResult = "unity_eval_result.json";

        public const string RefreshResultPrefix = "unity_refresh_";
        public const string TestResultPrefix = "unity_test_";
        public const string EvalResultPrefix = "unity_eval_";
        public const string ResultExtension = ".json";

        public const string TestResultSearchPattern = TestResultPrefix + "*" + ResultExtension;

#nullable enable
        public static string GetRefreshResultFileName(string? operationId)
        {
            return string.IsNullOrEmpty(operationId)
                ? RefreshResult
                : RefreshResultPrefix + operationId + ResultExtension;
        }

        public static string GetTestResultFileName(string? operationId)
        {
            return string.IsNullOrEmpty(operationId)
                ? TestResults
                : TestResultPrefix + operationId + ResultExtension;
        }

        public static string GetEvalResultFileName(string? operationId)
        {
            return string.IsNullOrEmpty(operationId)
                ? EvalResult
                : EvalResultPrefix + operationId + ResultExtension;
        }
#nullable restore
    }
}
