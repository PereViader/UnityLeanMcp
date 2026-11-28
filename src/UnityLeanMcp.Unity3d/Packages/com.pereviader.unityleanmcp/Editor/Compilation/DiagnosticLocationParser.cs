using System.Text.RegularExpressions;

namespace UnityLeanMcp
{
    internal static class DiagnosticLocationParser
    {
        private static readonly Regex s_LeadingLocationRegex = new Regex(
            @"^(?<file>(?:[a-zA-Z]:[\\/]|/|(?:Assets|Packages|[A-Za-z0-9_.\-@\+\(\)]+)[\\/])[^:\r\n'""]*?)(?:\((?<line>\d+)(?:,\s*(?<col>\d+))?\)|:(?<line>\d+)(?::(?<col>\d+))?)?:\s*(?<rest>.*)$",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        internal static bool TryExtractLeadingLocation(
            string message,
            out string file,
            out int line,
            out int column,
            out string rest)
        {
            var match = s_LeadingLocationRegex.Match(message ?? string.Empty);
            if (!match.Success)
            {
                file = string.Empty;
                line = 0;
                column = 0;
                rest = message ?? string.Empty;
                return false;
            }

            file = match.Groups["file"].Value;
            line = match.Groups["line"].Success && int.TryParse(match.Groups["line"].Value, out int parsedLine)
                ? parsedLine
                : 0;
            column = match.Groups["col"].Success && int.TryParse(match.Groups["col"].Value, out int parsedCol)
                ? parsedCol
                : 0;
            rest = match.Groups["rest"].Value;
            return true;
        }
    }
}
