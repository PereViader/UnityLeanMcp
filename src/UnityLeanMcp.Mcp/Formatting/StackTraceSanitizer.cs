using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace UnityLeanMcp.Mcp;

internal static class StackTraceSanitizer
{
    private static readonly Regex s_StackTraceRegex = new(
        @"(?:(?:\)\s+in|\(at|\bin(?=\s+(?:[a-zA-Z]:[\\/]|/|(?:Assets|Packages)[\\/])))\s+)(?<file>(?:[a-zA-Z]:[\\/]|/|[A-Za-z0-9_.\-@\+\s\(\)]+[\\/])[^:\r\n]+?):(?:line\s+)?(?<line>\d+)\)?",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex s_BareAtRegex = new(
        @"^\s*at\s+(?<file>(?:[a-zA-Z]:[\\/]|/|[A-Za-z0-9_.\-@\+\s\(\)]+[\\/])[^:\r\n]+?):(?:line\s+)?(?<line>\d+)\)?$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex s_SyntheticEvalLocationRegex = new(
        @"\b(?:eval|snippet):(?:line\s+)?(?<line>\d+)\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public static (string? filePath, int? lineNumber, string? fileUri) ExtractSourceLocation(string? stackTrace, string? projectRoot)
    {
        if (string.IsNullOrWhiteSpace(stackTrace))
            return (null, null, null);

        using var reader = new StringReader(stackTrace);
        string? line;
        while ((line = reader.ReadLine()) != null)
        {
            line = line.Trim();
            if (line.Contains("<filename unknown>", StringComparison.OrdinalIgnoreCase))
                continue;

            var match = s_StackTraceRegex.Match(line);
            if (!match.Success)
            {
                match = s_BareAtRegex.Match(line);
            }
            if (match.Success)
            {
                string rawFile = match.Groups["file"].Value.Trim();
                if (int.TryParse(match.Groups["line"].Value, out int lineNum))
                {
                    string fileUri = FileUriBuilder.BuildFileUri(rawFile, lineNum, projectRoot);
                    return (rawFile, lineNum, fileUri);
                }
            }
        }

        return (null, null, null);
    }

    public static string SanitizeTestStackTrace(string? stackTrace)
    {
        if (string.IsNullOrWhiteSpace(stackTrace))
            return string.Empty;

        string boundedStackTrace = McpOutputLimits.Truncate(
            stackTrace,
            McpOutputLimits.MaxFailureStackTraceCharacters,
            McpOutputLimits.FailureStackTraceTruncationMarker);
        var lines = boundedStackTrace.Split(new[] { "\r\n", "\r", "\n" }, StringSplitOptions.None);

        int markerIndex = -1;
        for (int i = 0; i < lines.Length; i++)
        {
            string trimmed = lines[i].TrimStart();
            if (IsFrameworkRunnerMarker(trimmed))
            {
                markerIndex = i;
                break;
            }
        }

        if (markerIndex == -1)
        {
            return boundedStackTrace.TrimEnd();
        }

        int testEntryPointIndex = markerIndex - 1;
        while (testEntryPointIndex >= 0 && (string.IsNullOrWhiteSpace(lines[testEntryPointIndex]) || IsInvocationPlumbing(lines[testEntryPointIndex].TrimStart())))
        {
            testEntryPointIndex--;
        }

        if (testEntryPointIndex < 0)
        {
            return boundedStackTrace.TrimEnd();
        }

        var keptLines = new string[testEntryPointIndex + 1];
        Array.Copy(lines, 0, keptLines, 0, testEntryPointIndex + 1);
        return McpOutputLimits.Truncate(
            string.Join(Environment.NewLine, keptLines).TrimEnd(),
            McpOutputLimits.MaxFailureStackTraceCharacters,
            McpOutputLimits.FailureStackTraceTruncationMarker);
    }

    public static string CompactTestStackTrace(string? stackTrace, int maxLines = 3)
    {
        string sanitized = SanitizeTestStackTrace(stackTrace);
        if (string.IsNullOrWhiteSpace(sanitized) || maxLines <= 0)
            return string.Empty;

        var lines = sanitized.Split(new[] { "\r\n", "\r", "\n" }, StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length <= maxLines)
            return sanitized;

        var isProject = new bool[lines.Length];
        int projectCount = 0;
        for (int i = 0; i < lines.Length; i++)
        {
            if (IsProjectLine(lines[i]))
            {
                isProject[i] = true;
                projectCount++;
            }
        }

        if (projectCount == 0)
            return string.Join(Environment.NewLine, lines.Take(maxLines));

        var result = new List<string>(maxLines);
        if (projectCount >= maxLines)
        {
            for (int i = 0; i < lines.Length && result.Count < maxLines; i++)
            {
                if (isProject[i])
                    result.Add(lines[i]);
            }
            return string.Join(Environment.NewLine, result);
        }

        int nonProjectBudget = maxLines - projectCount;
        for (int i = 0; i < lines.Length; i++)
        {
            if (isProject[i])
            {
                result.Add(lines[i]);
            }
            else if (nonProjectBudget > 0)
            {
                result.Add(lines[i]);
                nonProjectBudget--;
            }
        }

        return string.Join(Environment.NewLine, result);
    }

    public static string FormatEvalException(string? message)
    {
        if (string.IsNullOrEmpty(message))
            return message ?? string.Empty;

        bool wasTruncated = message.Length > McpOutputLimits.MaxFormattedOutputCharacters;
        string bounded = BoundInputPrefix(message, McpOutputLimits.MaxFormattedOutputCharacters);
        var lines = bounded.Split(new[] { "\r\n", "\r", "\n" }, StringSplitOptions.None);
        if (!HasStackFrameLine(lines))
        {
            return message;
        }

        var result = new List<string>(lines.Length);
        int segmentStart = 0;
        while (segmentStart < lines.Length)
        {
            int innerEndIndex = FindNextInnerExceptionEnd(lines, segmentStart);
            int segmentEnd = innerEndIndex >= 0 ? innerEndIndex - 1 : lines.Length - 1;

            if (segmentEnd >= segmentStart)
            {
                int trimmedEnd = FindTrimmedEvalEndIndex(lines, segmentStart, segmentEnd);
                for (int i = segmentStart; i <= trimmedEnd; i++)
                {
                    string line = lines[i];
                    result.Add(IsStackFrameLine(line.TrimStart()) ? FormatSyntheticEvalLocation(line) : line);
                }
            }

            if (innerEndIndex >= 0)
            {
                result.Add(lines[innerEndIndex]);
                segmentStart = innerEndIndex + 1;
            }
            else
            {
                break;
            }
        }

        while (result.Count > 0 && string.IsNullOrWhiteSpace(result[^1]))
        {
            result.RemoveAt(result.Count - 1);
        }

        string formatted = string.Join(Environment.NewLine, result);
        var builder = new BoundedTextBuilder(
            McpOutputLimits.MaxFormattedOutputCharacters,
            McpOutputLimits.AggregateOutputTruncationMarker);
        builder.Append(formatted);
        if (wasTruncated && !formatted.EndsWith(McpOutputLimits.AggregateOutputTruncationMarker, StringComparison.Ordinal))
        {
            builder.Append(McpOutputLimits.AggregateOutputTruncationMarker);
        }

        return builder.ToString();
    }

    internal static bool IsFrameworkRunnerMarker(string line) =>
        line.Contains("NUnit.Framework.Internal.") ||
        line.Contains("UnityEditor.TestTools.TestRunner.") ||
        line.Contains("UnityEngine.TestRunner.") ||
        line.Contains("TestMethodCommand");

    internal static bool IsInvocationPlumbing(string line) =>
        line.Contains("System.Reflection.") ||
        line.Contains("System.RuntimeMethodHandle") ||
        line.Contains("(wrapper ");

    internal static bool IsProjectLine(string line)
    {
        string trimmed = line.Trim();
        if (IsFrameworkRunnerMarker(trimmed) || IsInvocationPlumbing(trimmed))
            return false;

        if (trimmed.Contains("NUnit.Framework.") ||
            trimmed.Contains("UnityEngine.Assertions.") ||
            trimmed.Contains("UnityEngine.TestTools."))
            return false;

        if (trimmed.Contains("<filename unknown>") || trimmed.Contains("<...>:0"))
            return false;

        return trimmed.Contains("Assets/") ||
               trimmed.Contains("Assets\\") ||
               trimmed.Contains("Packages/") ||
               trimmed.Contains("Packages\\") ||
               s_StackTraceRegex.IsMatch(trimmed) ||
               trimmed.Contains(".cs:");
    }

    private static string BoundInputPrefix(string value, int maxCharacters) =>
        value.Length > maxCharacters
            ? value[..McpOutputLimits.GetSafePrefixLength(value, maxCharacters)]
            : value;

    private static bool HasStackFrameLine(string[] lines)
    {
        foreach (string line in lines)
        {
            if (line.TrimStart().StartsWith("at ", StringComparison.Ordinal))
                return true;
        }

        return false;
    }

    private static int FindNextInnerExceptionEnd(string[] lines, int startIndex)
    {
        for (int i = startIndex; i < lines.Length; i++)
        {
            if (lines[i].TrimStart().StartsWith("--- End of inner exception stack trace ---", StringComparison.Ordinal))
                return i;
        }

        return -1;
    }

    private static int FindTrimmedEvalEndIndex(string[] lines, int startIndex, int endIndexInclusive)
    {
        int markerIndex = -1;
        for (int i = startIndex; i <= endIndexInclusive; i++)
        {
            string trimmed = lines[i].TrimStart();
            if (IsStackFrameLine(trimmed) && IsEvalHarnessMarker(trimmed))
            {
                markerIndex = i;
                break;
            }
        }

        int endIndex = markerIndex >= 0 ? markerIndex - 1 : endIndexInclusive;
        while (endIndex >= startIndex)
        {
            string trimmed = lines[endIndex].TrimStart();
            bool isPlumbing = IsAsyncLocationBoundary(trimmed) ||
                              (IsStackFrameLine(trimmed) && IsEvalDispatchPlumbing(trimmed));
            if (!isPlumbing)
            {
                break;
            }

            endIndex--;
        }

        return endIndex;
    }

    private static bool IsStackFrameLine(string trimmedLine) =>
        trimmedLine.StartsWith("at ", StringComparison.Ordinal) ||
        trimmedLine.StartsWith("(wrapper ", StringComparison.Ordinal);

    private static bool IsEvalHarnessMarker(string trimmedLine) =>
        trimmedLine.Contains("UnityLeanMcp.EvalHandler", StringComparison.Ordinal) ||
        trimmedLine.Contains("UnityLeanMcp.OperationExecutionEngine", StringComparison.Ordinal);

    private static bool IsEvalDispatchPlumbing(string trimmedLine) =>
        IsInvocationPlumbing(trimmedLine) ||
        trimmedLine.Contains("System.Runtime.ExceptionServices.ExceptionDispatchInfo", StringComparison.Ordinal) ||
        trimmedLine.Contains("System.Runtime.CompilerServices.TaskAwaiter", StringComparison.Ordinal);

    private static bool IsAsyncLocationBoundary(string trimmedLine) =>
        trimmedLine.StartsWith("--- End of stack trace from previous location", StringComparison.Ordinal);

    private static string FormatSyntheticEvalLocation(string line) =>
        s_SyntheticEvalLocationRegex.Replace(line, "snippet line ${line}");
}
