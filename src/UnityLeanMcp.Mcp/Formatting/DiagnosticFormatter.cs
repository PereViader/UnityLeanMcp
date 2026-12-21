using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace UnityLeanMcp.Mcp;

public class DiagnosticFormatter : IDiagnosticFormatter
{
    public const int DefaultMaxWarnings = 10;
    public static IDiagnosticFormatter Default { get; } = new DiagnosticFormatter();

    private static readonly Regex s_CompilerDiagnosticRegex = new(
        @"^(?<file>.+?)(?:\((?<line>\d+)(?:,\s*(?<col>\d+))?\)|:(?<line>\d+)(?::(?<col>\d+))?)?:\s*(?<severity>error|warning):?\s*(?:(?<code>[A-Z0-9]+):\s*)?(?<msg>.+)$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex s_StandaloneDiagnosticRegex = new(
        @"^(?<severity>error|warning)(?::|\s+(?<code>[A-Z0-9]+):|\s+)(?<msg>.+)$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public (string? filePath, int? lineNumber, string? fileUri) ExtractSourceLocation(string? stackTrace, string? projectRoot) =>
        StackTraceSanitizer.ExtractSourceLocation(stackTrace, projectRoot);

    public string SanitizeTestStackTrace(string? stackTrace) =>
        StackTraceSanitizer.SanitizeTestStackTrace(stackTrace);

    public string CompactTestStackTrace(string? stackTrace, int maxLines = 3) =>
        StackTraceSanitizer.CompactTestStackTrace(stackTrace, maxLines);

    public string FormatEvalException(string? message) =>
        StackTraceSanitizer.FormatEvalException(message);

    public List<StructuredCompilerDiagnostic> ParseCompilerDiagnostics(string? diagnosticText)
    {
        var diagnostics = new List<StructuredCompilerDiagnostic>();
        if (string.IsNullOrWhiteSpace(diagnosticText))
            return diagnostics;

        using var reader = new StringReader(diagnosticText);
        string? line;
        while ((line = reader.ReadLine()) != null)
        {
            string trimmed = line.Trim();
            if (string.IsNullOrEmpty(trimmed))
                continue;

            var entries = SplitPipeSeparatedDiagnostics(trimmed);

            foreach (var entry in entries)
            {
                string item = entry.Trim();
                var match = s_CompilerDiagnosticRegex.Match(item);
                if (match.Success)
                {
                    int diagLine = match.Groups["line"].Success && int.TryParse(match.Groups["line"].Value, out int pl) ? pl : 0;
                    int column = match.Groups["col"].Success && int.TryParse(match.Groups["col"].Value, out int pc) ? pc : 0;
                    string code = match.Groups["code"].Success ? match.Groups["code"].Value : "";

                    string rawDiagMsg = match.Groups["msg"].Value.Trim();
                    if (rawDiagMsg.StartsWith(':'))
                        rawDiagMsg = rawDiagMsg.TrimStart(':', ' ');

                    diagnostics.Add(new StructuredCompilerDiagnostic
                    {
                        File = match.Groups["file"].Value,
                        Line = diagLine,
                        Column = column,
                        Severity = match.Groups["severity"].Value.ToLowerInvariant(),
                        Code = code,
                        Message = rawDiagMsg
                    });
                }
                else
                {
                    var standaloneMatch = s_StandaloneDiagnosticRegex.Match(item);
                    if (standaloneMatch.Success)
                    {
                        string code = standaloneMatch.Groups["code"].Success ? standaloneMatch.Groups["code"].Value : "";
                        string rawDiagMsg = standaloneMatch.Groups["msg"].Value.Trim();
                        if (rawDiagMsg.StartsWith(':'))
                            rawDiagMsg = rawDiagMsg.TrimStart(':', ' ');

                        diagnostics.Add(new StructuredCompilerDiagnostic
                        {
                            File = "",
                            Line = 0,
                            Column = 0,
                            Severity = standaloneMatch.Groups["severity"].Value.ToLowerInvariant(),
                            Code = code,
                            Message = rawDiagMsg
                        });
                    }
                }
            }
        }

        return diagnostics;
    }

    private static List<string> SplitPipeSeparatedDiagnostics(string line)
    {
        if (!line.Contains(" | ", StringComparison.Ordinal))
        {
            return new List<string> { line };
        }

        string[] segments = line.Split(new[] { " | " }, StringSplitOptions.None);
        var entries = new List<string>(segments.Length) { segments[0] };
        for (int i = 1; i < segments.Length; i++)
        {
            if (s_CompilerDiagnosticRegex.IsMatch(segments[i].Trim()))
            {
                entries.Add(segments[i]);
            }
            else
            {
                entries[^1] = entries[^1] + " | " + segments[i];
            }
        }

        return entries;
    }

    public string FormatDiagnostic(StructuredCompilerDiagnostic diagnostic, string? projectRoot, bool isEval = false)
    {
        string location;
        if (isEval && (string.IsNullOrWhiteSpace(diagnostic.File) || FileUriBuilder.IsEvalSynthetic(diagnostic.File)))
        {
            if (diagnostic.Line > 0 && diagnostic.Column > 0)
            {
                location = $"snippet line {diagnostic.Line}, col {diagnostic.Column}";
            }
            else if (diagnostic.Line > 0)
            {
                location = $"snippet line {diagnostic.Line}";
            }
            else
            {
                location = "snippet";
            }
        }
        else if (!string.IsNullOrWhiteSpace(diagnostic.File) && diagnostic.Line > 0)
        {
            location = FileUriBuilder.BuildFileUri(diagnostic.File, diagnostic.Line, projectRoot);
        }
        else if (!string.IsNullOrWhiteSpace(diagnostic.File))
        {
            location = FileUriBuilder.BuildFileUri(diagnostic.File, null, projectRoot);
        }
        else
        {
            location = "Unknown";
        }

        string codePart = !string.IsNullOrWhiteSpace(diagnostic.Code) ? $" {diagnostic.Code}" : "";
        string severity = !string.IsNullOrWhiteSpace(diagnostic.Severity) ? diagnostic.Severity : "diagnostic";
        return $"• {location}: {severity}{codePart}: {diagnostic.Message}";
    }

    public string FormatCompilerDiagnostics(
        string? diagnosticText,
        string? projectRoot,
        string? successTrailer = null,
        string? failureTrailer = null,
        bool isSuccess = false,
        int maxWarnings = DefaultMaxWarnings,
        bool isEval = false)
    {
        // Limit the parser's input as well as the final response. Unity can return a
        // pathological amount of raw text or a very large number of diagnostics, and
        // parsing the complete value would otherwise allocate an unbounded list of
        // structured diagnostics before the response limit is applied.
        string boundedDiagnosticText = McpOutputLimits.Truncate(
            diagnosticText,
            McpOutputLimits.MaxFormattedOutputCharacters,
            McpOutputLimits.AggregateOutputTruncationMarker);
        var diagnostics = ParseCompilerDiagnostics(boundedDiagnosticText);
        return FormatCompilerDiagnostics(
            diagnostics,
            diagnosticText,
            projectRoot,
            successTrailer,
            failureTrailer,
            isSuccess,
            maxWarnings,
            isEval);
    }

    public string FormatCompilerDiagnostics(
        IReadOnlyList<StructuredCompilerDiagnostic> diagnostics,
        string? rawDiagnosticText,
        string? projectRoot,
        string? successTrailer = null,
        string? failureTrailer = null,
        bool isSuccess = false,
        int maxWarnings = DefaultMaxWarnings,
        bool isEval = false)
    {
        if (diagnostics.Count == 0)
        {
            if (isSuccess)
            {
                if (string.IsNullOrWhiteSpace(rawDiagnosticText) ||
                    rawDiagnosticText.AsSpan().Trim().SequenceEqual("AssetDatabase refresh completed successfully."))
                {
                    return BoundOutput(builder => builder.Append(successTrailer));
                }

                return BoundOutput(
                    builder => builder.AppendTrimmedBounded(
                        rawDiagnosticText,
                        McpOutputLimits.MaxFormattedOutputCharacters,
                        McpOutputLimits.AggregateOutputTruncationMarker),
                    successTrailer,
                    appendTrailer: !string.IsNullOrWhiteSpace(successTrailer));
            }

            if (string.IsNullOrWhiteSpace(rawDiagnosticText))
            {
                return BoundOutput(builder => builder.Append(failureTrailer));
            }

            bool appendFailureTrailer = failureTrailer != null && !rawDiagnosticText.Contains(failureTrailer);
            return BoundOutput(
                builder => builder.AppendTrimmedBounded(
                    rawDiagnosticText,
                    McpOutputLimits.MaxFormattedOutputCharacters,
                    McpOutputLimits.AggregateOutputTruncationMarker),
                appendFailureTrailer ? failureTrailer : null,
                appendTrailer: appendFailureTrailer);
        }

        var errors = new List<StructuredCompilerDiagnostic>();
        var warnings = new List<StructuredCompilerDiagnostic>();

        foreach (var diag in diagnostics)
        {
            if (string.Equals(diag.Severity, "error", StringComparison.OrdinalIgnoreCase))
            {
                errors.Add(diag);
            }
            else
            {
                warnings.Add(diag);
            }
        }

        bool hasProjectErrors = errors.Any(e => !FileUriBuilder.IsPackageCache(e.File));
        if (hasProjectErrors)
        {
            warnings.RemoveAll(w => FileUriBuilder.IsPackageCache(w.File));
        }

        bool failed = errors.Count > 0 || !isSuccess;
        string? trailer = null;
        if (failed)
        {
            if (!string.IsNullOrWhiteSpace(failureTrailer))
            {
                trailer = failureTrailer;
            }
        }
        else
        {
            if (!string.IsNullOrWhiteSpace(successTrailer))
            {
                string computedTrailer = successTrailer;
                if (warnings.Count > 0)
                {
                    string warningPart = warnings.Count == 1 ? "1 warning" : $"{warnings.Count} warnings";
                    if (computedTrailer.EndsWith('.'))
                    {
                        computedTrailer = computedTrailer[..^1] + $" ({warningPart}).";
                    }
                    else
                    {
                        computedTrailer = $"{computedTrailer} ({warningPart})";
                    }
                }

                trailer = computedTrailer;
            }
        }

        return BoundOutput(
            builder =>
            {
                bool showHeaders = warnings.Count > 0 && errors.Count > 0;

                if (errors.Count > 0)
                {
                    if (showHeaders)
                    {
                        builder.AppendLine("Errors:");
                    }

                    foreach (var error in errors)
                    {
                        if (builder.IsTruncated)
                        {
                            break;
                        }

                        builder.AppendLine(FormatDiagnostic(error, projectRoot, isEval));
                    }
                }

                if (warnings.Count > 0 && !builder.IsTruncated)
                {
                    if (errors.Count > 0)
                    {
                        builder.AppendLine();
                    }

                    if (showHeaders)
                    {
                        builder.AppendLine("Warnings:");
                    }

                    int warningsToReport = Math.Min(warnings.Count, maxWarnings);
                    for (int i = 0; i < warningsToReport; i++)
                    {
                        if (builder.IsTruncated)
                        {
                            break;
                        }

                        builder.AppendLine(FormatDiagnostic(warnings[i], projectRoot, isEval));
                    }

                    if (warnings.Count > maxWarnings && !builder.IsTruncated)
                    {
                        int omitted = warnings.Count - maxWarnings;
                        builder.AppendLine($"... and {omitted} more warning(s) omitted to preserve context window.");
                    }
                }
            },
            trailer,
            appendTrailer: !string.IsNullOrWhiteSpace(trailer));
    }

    private static string BoundOutput(
        Action<BoundedTextBuilder> appendBody,
        string? trailer = null,
        bool appendTrailer = false)
    {
        string suffix = appendTrailer ? Environment.NewLine + (trailer ?? string.Empty) : string.Empty;
        int bodyLimit = (int)Math.Max(
            0,
            (long)McpOutputLimits.MaxFormattedOutputCharacters - suffix.Length);
        int bodyByteLimit = Math.Max(
            0,
            McpOutputLimits.MaxFormattedOutputBytes - Encoding.UTF8.GetByteCount(suffix));

        var body = new BoundedTextBuilder(
            bodyLimit,
            bodyByteLimit,
            McpOutputLimits.AggregateOutputTruncationMarker);
        appendBody(body);

        string text = appendTrailer ? body.ToString() + suffix : body.ToString();
        return text.TrimEnd();
    }
}
