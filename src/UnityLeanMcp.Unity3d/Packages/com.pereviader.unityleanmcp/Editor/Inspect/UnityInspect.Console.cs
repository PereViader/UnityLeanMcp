#nullable disable
#pragma warning disable CS0618

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using UnityEditor;

namespace UnityLeanMcp
{
    /// <summary>
    /// Severity filter flags for <see cref="Inspect.Console"/>.
    /// Matches the Unity Console's three severity buckets: Log, Warning, and Error.
    /// </summary>
    [Flags]
    public enum ConsoleSeverity
    {
        None = 0,
        Log = 1 << 0,
        Warning = 1 << 1,
        Error = 1 << 2,
        All = Log | Warning | Error
    }

    public static partial class Inspect
    {
        private const int DefaultConsoleMaxItems = 50;
        private const int MaxConsoleMessageLineCharacters = 500;
        private const int MaxConsoleStackTraceLines = 30;
        private const string InternalHarnessLogPrefix = "UnityLeanMcp:";

        // UnityEditor.ConsoleWindow.Mode bit flags
        private const int ConsoleModeErrorMask =
            (1 << 0) |  // Error
            (1 << 1) |  // Assert
            (1 << 4) |  // Fatal
            (1 << 6) |  // AssetImportError
            (1 << 8) |  // ScriptingError
            (1 << 11) | // ScriptCompileError
            (1 << 17) | // ScriptingException
            (1 << 20) | // GraphCompileError
            (1 << 21);  // ScriptingAssertion

        private const int ConsoleModeWarningMask =
            (1 << 7) |  // AssetImportWarning
            (1 << 9) |  // ScriptingWarning
            (1 << 12);  // ScriptCompileWarning

        private static readonly Regex ConsoleTimestampRegex = new Regex(
            @"^\[(\d{2}:\d{2}:\d{2}(?:\.\d{1,3})?)\]\s*",
            RegexOptions.CultureInvariant | RegexOptions.Compiled);

        private static readonly Regex UnityStackFrameRegex = new Regex(
            @"^[A-Za-z_][A-Za-z0-9_.+<>`]*:[A-Za-z_][A-Za-z0-9_.+<>`]*\s*\(",
            RegexOptions.CultureInvariant | RegexOptions.Compiled);

        private static readonly Regex StackFrameLocationRegex = new Regex(
            @"\(at\s+([^():\r\n]+):(\d+)\)\s*$",
            RegexOptions.CultureInvariant | RegexOptions.Compiled);

        private readonly struct RawConsoleKey : IEquatable<RawConsoleKey>
        {
            public readonly ConsoleSeverity Severity;
            public readonly string RawMessage;
            public readonly int BodyOffset;
            public readonly string RawFile;
            public readonly int Line;

            public RawConsoleKey(
                ConsoleSeverity severity,
                string rawMessage,
                int bodyOffset,
                string rawFile,
                int line)
            {
                Severity = severity;
                RawMessage = rawMessage ?? string.Empty;
                BodyOffset = bodyOffset;
                RawFile = rawFile ?? string.Empty;
                Line = line;
            }

            public bool Equals(RawConsoleKey other)
            {
                if (Severity != other.Severity ||
                    Line != other.Line ||
                    (BodyOffset == 0) != (other.BodyOffset == 0) ||
                    !string.Equals(RawFile, other.RawFile, StringComparison.Ordinal))
                {
                    return false;
                }

                if (BodyOffset == 0)
                {
                    return string.Equals(RawMessage, other.RawMessage, StringComparison.Ordinal);
                }

                int bodyLength = RawMessage.Length - BodyOffset;
                int otherBodyLength = other.RawMessage.Length - other.BodyOffset;
                return bodyLength == otherBodyLength &&
                       string.CompareOrdinal(RawMessage, BodyOffset, other.RawMessage, other.BodyOffset, bodyLength) == 0;
            }

            public override bool Equals(object obj) => obj is RawConsoleKey other && Equals(other);

            public override int GetHashCode()
            {
                unchecked
                {
                    int hash = (int)Severity;
                    int bodyHash = BodyOffset == 0
                        ? StringComparer.Ordinal.GetHashCode(RawMessage)
                        : ComputeOrdinalSliceHash(RawMessage, BodyOffset);
                    hash = (hash * 397) ^ bodyHash;
                    hash = (hash * 397) ^ StringComparer.Ordinal.GetHashCode(RawFile);
                    hash = (hash * 397) ^ Line;
                    return hash;
                }
            }

            private static int ComputeOrdinalSliceHash(string value, int startIndex)
            {
                unchecked
                {
                    int hash = (int)2166136261;
                    for (int i = startIndex; i < value.Length; i++)
                    {
                        hash = (hash ^ value[i]) * 16777619;
                    }
                    return hash;
                }
            }
        }

        private readonly struct CollapsedConsoleKey : IEquatable<CollapsedConsoleKey>
        {
            public readonly ConsoleSeverity Severity;
            public readonly string Message;
            public readonly string StackTrace;
            public readonly string File;
            public readonly int Line;

            public CollapsedConsoleKey(
                ConsoleSeverity severity,
                string message,
                string stackTrace,
                string file,
                int line)
            {
                Severity = severity;
                Message = message ?? string.Empty;
                StackTrace = stackTrace ?? string.Empty;
                File = file ?? string.Empty;
                Line = line;
            }

            public bool Equals(CollapsedConsoleKey other)
            {
                return Severity == other.Severity &&
                       Line == other.Line &&
                       string.Equals(Message, other.Message, StringComparison.Ordinal) &&
                       string.Equals(StackTrace, other.StackTrace, StringComparison.Ordinal) &&
                       string.Equals(File, other.File, StringComparison.Ordinal);
            }

            public override bool Equals(object obj) => obj is CollapsedConsoleKey other && Equals(other);

            public override int GetHashCode()
            {
                unchecked
                {
                    int hash = (int)Severity;
                    hash = (hash * 397) ^ StringComparer.Ordinal.GetHashCode(Message);
                    hash = (hash * 397) ^ StringComparer.Ordinal.GetHashCode(StackTrace);
                    hash = (hash * 397) ^ StringComparer.Ordinal.GetHashCode(File);
                    hash = (hash * 397) ^ Line;
                    return hash;
                }
            }
        }

        private sealed class CollapsedConsoleEntry
        {
            public readonly ConsoleSeverity Severity;
            public readonly string Message;
            public readonly string StackTrace;
            public readonly string File;
            public readonly int Line;
            public string Timestamp;
            public int Count;

            public CollapsedConsoleEntry(
                ConsoleSeverity severity,
                string message,
                string stackTrace,
                string file,
                int line,
                string timestamp,
                int count)
            {
                Severity = severity;
                Message = message;
                StackTrace = stackTrace;
                File = file;
                Line = line;
                Timestamp = timestamp;
                Count = count;
            }
        }

        private sealed class ConsoleCollectionState
        {
            public readonly LinkedList<CollapsedConsoleEntry> CollapsedList = new LinkedList<CollapsedConsoleEntry>();
            public readonly Dictionary<CollapsedConsoleKey, LinkedListNode<CollapsedConsoleEntry>> NodeByKey =
                new Dictionary<CollapsedConsoleKey, LinkedListNode<CollapsedConsoleEntry>>();
            // Maps (severity, timestamp-stripped raw message, raw file, raw line) to the
            // collapsed node, or null when a previously seen raw entry was excluded by filter.
            public readonly Dictionary<RawConsoleKey, LinkedListNode<CollapsedConsoleEntry>> NodeByRawKey =
                new Dictionary<RawConsoleKey, LinkedListNode<CollapsedConsoleEntry>>();
            public int TotalEntryCount;
            public int TotalErrors;
            public int TotalWarnings;
            public int TotalLogs;
            public int SkippedInternalErrors;
            public int SkippedInternalWarnings;
            public int SkippedInternalLogs;
            public bool HasCountsByType;
            public int UnfilteredErrors;
            public int UnfilteredWarnings;
            public int UnfilteredLogs;
            public string FilteringText;
        }

        /// <summary>
        /// Reads and formats entries currently in the Unity Console without mutating Console state.
        /// Identical entries are always collapsed with occurrence counts prefixed at the start of the line.
        /// </summary>
        public static string Console(
            ConsoleSeverity severity = ConsoleSeverity.All,
            string filter = null,
            int maxItems = DefaultConsoleMaxItems,
            bool includeStackTrace = false)
        {
            if (severity == ConsoleSeverity.None)
            {
                return "(No Console entries matched: severity is ConsoleSeverity.None)";
            }

            LogEntriesApi api = ResolveLogEntriesApi();
            if (api == null || !api.IsValid)
            {
                return "(Unity Console inspection unavailable: could not resolve UnityEditor.LogEntries API)";
            }

            maxItems = Math.Max(1, maxItems);
            if (!TryCollectConsoleEntries(api, severity, filter, out ConsoleCollectionState state, out string errorResult))
            {
                return errorResult;
            }

            string uiFilterNote = BuildConsoleUiFilterNote(
                state.HasCountsByType,
                state.UnfilteredErrors,
                state.UnfilteredWarnings,
                state.UnfilteredLogs,
                state.TotalErrors + state.SkippedInternalErrors,
                state.TotalWarnings + state.SkippedInternalWarnings,
                state.TotalLogs + state.SkippedInternalLogs,
                state.FilteringText);

            if (state.TotalEntryCount == 0 || state.CollapsedList.Count == 0)
            {
                return FormatEmptyConsoleResult(state, uiFilterNote);
            }

            return FormatConsoleEntriesResult(state, uiFilterNote, maxItems, includeStackTrace);
        }

        private static bool TryCollectConsoleEntries(
            LogEntriesApi api,
            ConsoleSeverity severity,
            string filter,
            out ConsoleCollectionState state,
            out string errorResult)
        {
            state = new ConsoleCollectionState();
            errorResult = null;
            Regex filterRegex = BuildConsoleFilterRegex(filter);
            bool started = false;

            try
            {
                api.StartGettingEntries();
                started = true;

                int rawCount = api.GetCount();
                if (rawCount > 0)
                {
                    object entryInstance = Activator.CreateInstance(api.LogEntryType);
                    for (int i = 0; i < rawCount; i++)
                    {
                        if (!api.GetEntryInternal(i, entryInstance))
                        {
                            continue;
                        }

                        ConsoleSeverity entrySeverity = MapModeToSeverity(api.ReadMode(entryInstance));
                        int count = ReadEntryCount(api, i);
                        string rawMessage = api.ReadMessage(entryInstance);

                        if (IsInternalHarnessLog(rawMessage, out Match timestampMatch))
                        {
                            IncrementSeverityCount(entrySeverity, count, ref state.SkippedInternalErrors, ref state.SkippedInternalWarnings, ref state.SkippedInternalLogs);
                            continue;
                        }

                        state.TotalEntryCount += count;
                        IncrementSeverityCount(entrySeverity, count, ref state.TotalErrors, ref state.TotalWarnings, ref state.TotalLogs);

                        if ((entrySeverity & severity) == 0)
                        {
                            continue;
                        }

                        TryAddFilteredConsoleEntry(api, entryInstance, entrySeverity, count, rawMessage, timestampMatch, filter, filterRegex, state);
                    }
                }

                state.HasCountsByType = TryReadCountsByType(api, out state.UnfilteredErrors, out state.UnfilteredWarnings, out state.UnfilteredLogs);
                state.FilteringText = TryReadFilteringText(api);
                return true;
            }
            catch (Exception ex)
            {
                Exception root = ex is TargetInvocationException tie && tie.InnerException != null
                    ? tie.InnerException
                    : ex;
                errorResult = $"(Unity Console inspection failed: {root.GetType().Name}: {root.Message})";
                return false;
            }
            finally
            {
                if (started)
                {
                    try { api.EndGettingEntries(); } catch { }
                }
            }
        }

        private static void IncrementSeverityCount(
            ConsoleSeverity severity,
            int count,
            ref int errors,
            ref int warnings,
            ref int logs)
        {
            switch (severity)
            {
                case ConsoleSeverity.Error:
                    errors += count;
                    break;
                case ConsoleSeverity.Warning:
                    warnings += count;
                    break;
                default:
                    logs += count;
                    break;
            }
        }

        private static void TryAddFilteredConsoleEntry(
            LogEntriesApi api,
            object entryInstance,
            ConsoleSeverity entrySeverity,
            int count,
            string rawMessage,
            Match timestampMatch,
            string filter,
            Regex filterRegex,
            ConsoleCollectionState state)
        {
            string rawFile = api.ReadFile(entryInstance);
            int line = api.ReadLine(entryInstance);

            int bodyOffset = timestampMatch != null ? timestampMatch.Length : 0;
            var rawKey = new RawConsoleKey(entrySeverity, rawMessage, bodyOffset, rawFile, line);
            if (state.NodeByRawKey.TryGetValue(rawKey, out LinkedListNode<CollapsedConsoleEntry> cachedNode))
            {
                if (cachedNode != null)
                {
                    string cachedTimestamp = timestampMatch != null ? timestampMatch.Groups[1].Value : null;
                    CollapseIntoExistingNode(state, cachedNode, count, cachedTimestamp);
                }
                return;
            }

            string timestamp = timestampMatch != null ? timestampMatch.Groups[1].Value : null;
            string rawBody = bodyOffset > 0
                ? rawMessage.Substring(bodyOffset)
                : (rawMessage ?? string.Empty);

            SplitMessageAndStackTrace(rawBody, out string primaryMessage, out string stackTrace);

            string normalizedFile = NormalizeConsoleFilePath(rawFile);
            if (string.IsNullOrEmpty(normalizedFile) && !string.IsNullOrEmpty(stackTrace))
            {
                TryExtractLocationFromStackTrace(stackTrace, out normalizedFile, out line);
            }

            if (!string.IsNullOrEmpty(filter) &&
                !MatchesWildcardOrSubstring(primaryMessage, filter, filterRegex) &&
                !MatchesWildcardOrSubstring(stackTrace, filter, filterRegex) &&
                !MatchesWildcardOrSubstring(normalizedFile, filter, filterRegex))
            {
                state.NodeByRawKey[rawKey] = null;
                return;
            }

            var key = new CollapsedConsoleKey(entrySeverity, primaryMessage, stackTrace, normalizedFile, line);
            if (state.NodeByKey.TryGetValue(key, out LinkedListNode<CollapsedConsoleEntry> existingNode))
            {
                CollapseIntoExistingNode(state, existingNode, count, timestamp);
                state.NodeByRawKey[rawKey] = existingNode;
                return;
            }

            var node = state.CollapsedList.AddLast(new CollapsedConsoleEntry(
                entrySeverity,
                primaryMessage,
                stackTrace,
                normalizedFile,
                line,
                timestamp,
                count));
            state.NodeByKey[key] = node;
            state.NodeByRawKey[rawKey] = node;
        }

        private static void CollapseIntoExistingNode(
            ConsoleCollectionState state,
            LinkedListNode<CollapsedConsoleEntry> existingNode,
            int count,
            string timestamp)
        {
            CollapsedConsoleEntry existing = existingNode.Value;
            existing.Count += count;
            if (!string.IsNullOrEmpty(timestamp))
            {
                existing.Timestamp = timestamp;
            }

            if (existingNode != state.CollapsedList.Last)
            {
                state.CollapsedList.Remove(existingNode);
                state.CollapsedList.AddLast(existingNode);
            }
        }

        private static string FormatEmptyConsoleResult(ConsoleCollectionState state, string uiFilterNote)
        {
            if (state.TotalEntryCount == 0)
            {
                return string.IsNullOrEmpty(uiFilterNote)
                    ? "(No entries in Unity Console)"
                    : string.Format(CultureInfo.InvariantCulture, "(No visible entries in Unity Console; {0})", uiFilterNote);
            }

            if (string.IsNullOrEmpty(uiFilterNote))
            {
                return string.Format(
                    CultureInfo.InvariantCulture,
                    "(No Console entries matched; {0} total in Console: {1} error, {2} warning, {3} log)",
                    state.TotalEntryCount,
                    state.TotalErrors,
                    state.TotalWarnings,
                    state.TotalLogs);
            }

            return string.Format(
                CultureInfo.InvariantCulture,
                "(No Console entries matched; {0} total in Console: {1} error, {2} warning, {3} log; {4})",
                state.TotalEntryCount,
                state.TotalErrors,
                state.TotalWarnings,
                state.TotalLogs,
                uiFilterNote);
        }

        private static string FormatConsoleEntriesResult(
            ConsoleCollectionState state,
            string uiFilterNote,
            int maxItems,
            bool includeStackTrace)
        {
            int startIndex = Math.Max(0, state.CollapsedList.Count - maxItems);
            int shownCount = state.CollapsedList.Count - startIndex;
            bool truncated = startIndex > 0;

            var sb = new StringBuilder();
            sb.AppendFormat(
                CultureInfo.InvariantCulture,
                "Console entries ({0} shown, {1} unique matched of {2} total; {3} error, {4} warning, {5} log)",
                shownCount,
                state.CollapsedList.Count,
                state.TotalEntryCount,
                state.TotalErrors,
                state.TotalWarnings,
                state.TotalLogs);
            if (!string.IsNullOrEmpty(uiFilterNote))
            {
                sb.Append(" [");
                sb.Append(uiFilterNote);
                sb.Append(']');
            }
            sb.AppendLine(":");

            if (truncated)
            {
                sb.AppendLine(ItemTruncationMarker);
            }

            int currentIndex = 0;
            foreach (CollapsedConsoleEntry entry in state.CollapsedList)
            {
                if (currentIndex >= startIndex)
                {
                    AppendFormattedConsoleEntry(sb, entry, includeStackTrace);
                }
                currentIndex++;
            }

            return LimitOutput(sb.ToString().TrimEnd());
        }

        private static int ReadEntryCount(LogEntriesApi api, int row)
        {
            if (api.GetEntryCount == null)
            {
                return 1;
            }

            try
            {
                int nativeCount = api.GetEntryCount(row);
                if (nativeCount >= 1)
                {
                    return nativeCount;
                }
            }
            catch
            {
            }

            return 1;
        }

        private static bool TryReadCountsByType(
            LogEntriesApi api,
            out int errorCount,
            out int warningCount,
            out int logCount)
        {
            errorCount = 0;
            warningCount = 0;
            logCount = 0;
            if (api.GetCountsByType == null)
            {
                return false;
            }

            try
            {
                api.GetCountsByType(ref errorCount, ref warningCount, ref logCount);
                return true;
            }
            catch
            {
                errorCount = 0;
                warningCount = 0;
                logCount = 0;
                return false;
            }
        }

        private static string TryReadFilteringText(LogEntriesApi api)
        {
            if (api.GetFilteringText == null)
            {
                return null;
            }

            try
            {
                return api.GetFilteringText();
            }
            catch
            {
                return null;
            }
        }

        private static string BuildConsoleUiFilterNote(
            bool hasCountsByType,
            int unfilteredErrors,
            int unfilteredWarnings,
            int unfilteredLogs,
            int visibleErrors,
            int visibleWarnings,
            int visibleLogs,
            string filteringText)
        {
            string sanitizedFilter = SanitizeConsoleUiFilterText(filteringText);

            if (hasCountsByType)
            {
                int hiddenErrors = Math.Max(0, unfilteredErrors - visibleErrors);
                int hiddenWarnings = Math.Max(0, unfilteredWarnings - visibleWarnings);
                int hiddenLogs = Math.Max(0, unfilteredLogs - visibleLogs);
                int hiddenTotal = hiddenErrors + hiddenWarnings + hiddenLogs;
                if (hiddenTotal <= 0)
                {
                    return null;
                }

                if (!string.IsNullOrEmpty(sanitizedFilter))
                {
                    return string.Format(
                        CultureInfo.InvariantCulture,
                        "Console UI filters hiding {0}: {1} error, {2} warning, {3} log; search: \"{4}\"",
                        hiddenTotal,
                        hiddenErrors,
                        hiddenWarnings,
                        hiddenLogs,
                        sanitizedFilter);
                }

                return string.Format(
                    CultureInfo.InvariantCulture,
                    "Console UI filters hiding {0}: {1} error, {2} warning, {3} log",
                    hiddenTotal,
                    hiddenErrors,
                    hiddenWarnings,
                    hiddenLogs);
            }

            if (!string.IsNullOrEmpty(sanitizedFilter))
            {
                return string.Format(
                    CultureInfo.InvariantCulture,
                    "Console UI search filter active: \"{0}\"",
                    sanitizedFilter);
            }

            return null;
        }

        private static string SanitizeConsoleUiFilterText(string filteringText)
        {
            if (string.IsNullOrEmpty(filteringText))
            {
                return string.Empty;
            }

            string singleLine = filteringText.Replace("\r", " ").Replace("\n", " ");
            const int maxFilterLength = 40;
            if (singleLine.Length > maxFilterLength)
            {
                int prefixLength = maxFilterLength;
                if (prefixLength > 0 && char.IsHighSurrogate(singleLine[prefixLength - 1]))
                {
                    prefixLength--;
                }
                singleLine = singleLine.Substring(0, prefixLength) + "...";
            }

            return singleLine;
        }

        private static ConsoleSeverity MapModeToSeverity(int mode)
        {
            if ((mode & ConsoleModeErrorMask) != 0)
            {
                return ConsoleSeverity.Error;
            }

            if ((mode & ConsoleModeWarningMask) != 0)
            {
                return ConsoleSeverity.Warning;
            }

            return ConsoleSeverity.Log;
        }

        private static bool IsInternalHarnessLog(string rawMessage, out Match timestampMatch)
        {
            timestampMatch = null;
            if (string.IsNullOrEmpty(rawMessage))
            {
                return false;
            }

            if (rawMessage.StartsWith(InternalHarnessLogPrefix, StringComparison.Ordinal))
            {
                return true;
            }

            if (rawMessage[0] == '[')
            {
                Match tsMatch = ConsoleTimestampRegex.Match(rawMessage);
                if (tsMatch.Success)
                {
                    timestampMatch = tsMatch;
                    if (rawMessage.Length >= tsMatch.Length + InternalHarnessLogPrefix.Length &&
                        string.CompareOrdinal(
                            rawMessage,
                            tsMatch.Length,
                            InternalHarnessLogPrefix,
                            0,
                            InternalHarnessLogPrefix.Length) == 0)
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        private static void SplitMessageAndStackTrace(
            string rawBody,
            out string primaryMessage,
            out string stackTrace)
        {
            primaryMessage = string.Empty;
            stackTrace = string.Empty;

            if (string.IsNullOrEmpty(rawBody))
            {
                return;
            }

            string normalized = rawBody.IndexOf('\r') >= 0
                ? rawBody.Replace("\r\n", "\n").Replace('\r', '\n')
                : rawBody;

            string[] lines = normalized.Split('\n');
            int stackStart = -1;
            for (int i = 1; i < lines.Length; i++)
            {
                if (LooksLikeStackTraceLine(lines[i]))
                {
                    stackStart = i;
                    break;
                }
            }

            if (stackStart < 0)
            {
                primaryMessage = normalized.TrimEnd();
                stackTrace = string.Empty;
                return;
            }

            var messageBuilder = new StringBuilder();
            for (int i = 0; i < stackStart; i++)
            {
                if (i > 0)
                {
                    messageBuilder.Append('\n');
                }
                messageBuilder.Append(lines[i]);
            }
            primaryMessage = messageBuilder.ToString().TrimEnd();

            var stackBuilder = new StringBuilder();
            for (int i = stackStart; i < lines.Length; i++)
            {
                if (i > stackStart)
                {
                    stackBuilder.Append('\n');
                }
                stackBuilder.Append(lines[i]);
            }
            stackTrace = stackBuilder.ToString().Trim();
        }

        internal static Regex BuildConsoleFilterRegex(string pattern)
        {
            return BuildWildcardRegex(pattern, RegexOptions.Singleline);
        }

        internal static bool LooksLikeStackTraceLine(string line)
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                return false;
            }

            string trimmed = line.Trim();
            if (trimmed.StartsWith("UnityEngine.Debug:", StringComparison.Ordinal) ||
                trimmed.StartsWith("UnityEngine.DebugLogHandler:", StringComparison.Ordinal) ||
                trimmed.StartsWith("UnityEngine.Logger:", StringComparison.Ordinal) ||
                trimmed.StartsWith("UnityEngine.Assertions.", StringComparison.Ordinal) ||
                (trimmed.StartsWith("at ", StringComparison.Ordinal) && trimmed.IndexOf('(') >= 0))
            {
                return true;
            }

            if (trimmed.EndsWith(")", StringComparison.Ordinal) &&
                trimmed.IndexOf(" (at ", StringComparison.Ordinal) > 0)
            {
                return true;
            }

            return UnityStackFrameRegex.IsMatch(trimmed);
        }

        private static string NormalizeConsoleFilePath(string filePath)
        {
            if (string.IsNullOrWhiteSpace(filePath))
            {
                return string.Empty;
            }

            string normalized = filePath.Trim().Replace('\\', '/');
            int assetsIndex = normalized.IndexOf("/Assets/", StringComparison.OrdinalIgnoreCase);
            if (assetsIndex >= 0)
            {
                return normalized.Substring(assetsIndex + 1);
            }

            int packagesIndex = normalized.IndexOf("/Packages/", StringComparison.OrdinalIgnoreCase);
            if (packagesIndex >= 0)
            {
                return normalized.Substring(packagesIndex + 1);
            }

            return normalized;
        }

        private static void TryExtractLocationFromStackTrace(string stackTrace, out string file, out int line)
        {
            file = string.Empty;
            line = 0;

            if (string.IsNullOrEmpty(stackTrace))
            {
                return;
            }

            string[] frames = stackTrace.Split('\n');
            for (int i = 0; i < frames.Length; i++)
            {
                string trimmed = frames[i].Trim();
                if (IsNoisyDebugStackFrame(trimmed))
                {
                    continue;
                }

                Match match = StackFrameLocationRegex.Match(trimmed);
                if (match.Success)
                {
                    string candidateFile = NormalizeConsoleFilePath(match.Groups[1].Value);
                    if (!string.IsNullOrEmpty(candidateFile) &&
                        !candidateFile.StartsWith("<", StringComparison.Ordinal) &&
                        int.TryParse(match.Groups[2].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedLine) &&
                        parsedLine > 0)
                    {
                        file = candidateFile;
                        line = parsedLine;
                        return;
                    }
                }
            }
        }

        private static bool IsNoisyDebugStackFrame(string trimmedFrame)
        {
            return trimmedFrame.StartsWith("UnityEngine.Debug:Log", StringComparison.Ordinal) ||
                   trimmedFrame.StartsWith("UnityEngine.Debug:Assert", StringComparison.Ordinal) ||
                   trimmedFrame.StartsWith("UnityEngine.Logger:Log", StringComparison.Ordinal) ||
                   trimmedFrame.StartsWith("UnityEngine.DebugLogHandler:", StringComparison.Ordinal) ||
                   trimmedFrame.StartsWith("UnityEngine.Assertions.Assert:", StringComparison.Ordinal);
        }

        private static void AppendFormattedConsoleEntry(
            StringBuilder sb,
            CollapsedConsoleEntry entry,
            bool includeStackTrace)
        {
            if (entry.Count > 1)
            {
                sb.Append("(x");
                sb.Append(entry.Count.ToString(CultureInfo.InvariantCulture));
                sb.Append(") ");
            }

            if (!string.IsNullOrEmpty(entry.Timestamp))
            {
                sb.Append('[');
                sb.Append(entry.Timestamp);
                sb.Append("] ");
            }

            sb.Append('[');
            sb.Append(entry.Severity.ToString());
            sb.Append("] ");

            string compactMessage = FormatConsoleMessageLine(entry.Message);
            sb.Append(compactMessage);

            if (!string.IsNullOrEmpty(entry.File) &&
                compactMessage.IndexOf(entry.File, StringComparison.OrdinalIgnoreCase) < 0)
            {
                sb.Append(" (");
                sb.Append(entry.File);
                if (entry.Line > 0)
                {
                    sb.Append(':');
                    sb.Append(entry.Line.ToString(CultureInfo.InvariantCulture));
                }
                sb.Append(')');
            }

            sb.AppendLine();

            if (includeStackTrace && !string.IsNullOrEmpty(entry.StackTrace))
            {
                AppendFormattedStackTrace(sb, entry.StackTrace);
            }
        }

        private static string FormatConsoleMessageLine(string message)
        {
            if (string.IsNullOrEmpty(message))
            {
                return "(empty)";
            }

            string singleLine = message.Replace("\r", string.Empty).Replace("\n", "\\n");
            if (singleLine.Length > MaxConsoleMessageLineCharacters)
            {
                int prefixLength = MaxConsoleMessageLineCharacters;
                if (prefixLength > 0 && char.IsHighSurrogate(singleLine[prefixLength - 1]))
                {
                    prefixLength--;
                }
                singleLine = singleLine.Substring(0, prefixLength) + "...";
            }

            return singleLine;
        }

        private static void AppendFormattedStackTrace(StringBuilder sb, string stackTrace)
        {
            string[] lines = stackTrace.Split('\n');
            int start = 0;
            while (start < lines.Length && IsNoisyDebugStackFrame(lines[start].Trim()))
            {
                start++;
            }

            if (start >= lines.Length)
            {
                start = 0;
            }

            int emitted = 0;
            for (int i = start; i < lines.Length; i++)
            {
                string trimmed = lines[i].Trim();
                if (trimmed.Length == 0)
                {
                    continue;
                }

                if (emitted >= MaxConsoleStackTraceLines)
                {
                    sb.AppendLine("  ... (truncated: stack trace line limit reached)");
                    break;
                }

                sb.Append("  ");
                sb.AppendLine(trimmed);
                emitted++;
            }
        }
    }
}
