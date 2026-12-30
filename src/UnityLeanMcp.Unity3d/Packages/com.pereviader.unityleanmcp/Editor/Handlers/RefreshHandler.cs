using System;
using UnityEditor;

namespace UnityLeanMcp
{
    internal sealed class RefreshHandler : CompilationCommandHandlerBase
    {
        internal const string SkipPlayModeFlag = "SKIP_PLAYMODE";

        protected override string OperationKind => OperationKinds.Refresh;
        protected override string StatusWord => "REFRESHING";
        protected override void ExecuteCompilation() => AssetDatabase.Refresh();

        public override bool ShouldSkipInPlayMode(string payload) =>
            TryParseRefreshPayload(payload, out _, out bool skipPlayMode) && skipPlayMode;

        protected override bool TryParsePayload(string payload, out string operationId) =>
            TryParseRefreshPayload(payload, out operationId, out _);

        private static bool TryParseRefreshPayload(string payload, out string operationId, out bool skipPlayMode)
        {
            operationId = null;
            skipPlayMode = false;

            if (string.IsNullOrWhiteSpace(payload))
            {
                return false;
            }

            string[] parts = payload.Trim().Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 1)
            {
                if (!UnityLeanMcpPaths.IsValidOperationId(parts[0]))
                {
                    return false;
                }

                operationId = parts[0];
                return true;
            }

            if (parts.Length == 2 &&
                string.Equals(parts[1], SkipPlayModeFlag, StringComparison.OrdinalIgnoreCase) &&
                UnityLeanMcpPaths.IsValidOperationId(parts[0]))
            {
                operationId = parts[0];
                skipPlayMode = true;
                return true;
            }

            return false;
        }
    }
}
