using System;

namespace UnityLeanMcp.Mcp;

internal static class McpOutputLimits
{
    public const int MaxFormattedOutputCharacters = 64 * 1024;
    // Public MCP text responses use the same 64 KiB ceiling in UTF-8 bytes as in
    // UTF-16 characters, keeping multibyte output from expanding the AI payload.
    public const int MaxFormattedOutputBytes = 64 * 1024;
    public const int MaxLogEntryCharacters = 4 * 1024;
    public const int MaxLogOutputCharacters = 32 * 1024;
    public const int MaxFailureIdentifierCharacters = 512;
    public const int MaxFailureMessageCharacters = 4 * 1024;
    public const int MaxFailureStackTraceCharacters = 12 * 1024;
    public const int MaxFailureOutputCharacters = 2 * 1024;
    public const int MaxFailureSummaryMessageCharacters = 200;
    public const int MaxFailureSummaryCharacters = 16 * 1024;
    public const int MaxFailureSummaryBytes = 16 * 1024;

    public const string LogEntryTruncationMarker = "... (truncated: log entry exceeded 4,096 characters)";
    public const string LogOutputTruncationMarker = "... (truncated: log output exceeded 32,768 characters)";
    public const string FailureIdentifierTruncationMarker = "... (truncated: failure identifier exceeded 512 characters)";
    public const string FailureMessageTruncationMarker = "... (truncated: failure message exceeded 4,096 characters)";
    public const string FailureStackTraceTruncationMarker = "... (truncated: test stack trace exceeded 12,288 characters)";
    public const string FailureOutputTruncationMarker = "... (truncated: test output exceeded 2,048 characters)";
    public const string DetailedFailureOutputTruncationMarker = "... (truncated: detailed failure output reserved space for compact summaries)";
    public const string FailureSummaryOutputTruncationMarker = "... (truncated: compact failure summaries exceeded 16,384 characters)";
    public const string AggregateOutputTruncationMarker = "... (truncated: MCP output exceeded 65,536 characters)";

    public static string Truncate(string? value, int maxCharacters, string marker)
    {
        if (string.IsNullOrEmpty(value) || value.Length <= maxCharacters)
        {
            return value ?? string.Empty;
        }

        if (maxCharacters <= 0)
        {
            return string.Empty;
        }

        if (marker.Length >= maxCharacters)
        {
            return marker.Substring(0, GetSafePrefixLength(marker, maxCharacters));
        }

        return value.Substring(0, GetSafePrefixLength(value, maxCharacters - marker.Length)) + marker;
    }

    internal static int GetSafePrefixLength(string value, int maxCharacters)
    {
        int prefixLength = Math.Min(Math.Max(0, maxCharacters), value.Length);
        if (prefixLength > 0 && char.IsHighSurrogate(value[prefixLength - 1]))
        {
            prefixLength--;
        }

        return prefixLength;
    }
}
