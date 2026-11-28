using System.Diagnostics.CodeAnalysis;
using System.Text;

namespace UnityLeanMcp.Mcp;

/// <summary>
/// Centralized protocol codec for escaping and unescaping lines
/// across the UnityLeanMcp socket and file protocol.
/// </summary>
public static class ProtocolCodec
{
    /// <summary>
    /// Escapes a full line payload by escaping backslashes, carriage returns, newlines, and tabs.
    /// Does not escape quotes, preserving them as literal characters.
    /// </summary>
    [return: NotNullIfNotNull(nameof(text))]
    public static string? EscapeLine(string? text)
    {
        if (string.IsNullOrEmpty(text)) return text;
        var sb = new StringBuilder(text.Length + 16);
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            switch (c)
            {
                case '\\': sb.Append(@"\\"); break;
                case '\r': sb.Append(@"\r"); break;
                case '\n': sb.Append(@"\n"); break;
                case '\t': sb.Append(@"\t"); break;
                default: sb.Append(c); break;
            }
        }
        return sb.ToString();
    }

    /// <summary>
    /// Unescapes a full line payload by unescaping \\, \r, \n, \t.
    /// Does not unescape quotes.
    /// </summary>
    [return: NotNullIfNotNull(nameof(text))]
    public static string? UnescapeLine(string? text)
    {
        if (string.IsNullOrEmpty(text)) return text;
        var sb = new StringBuilder(text.Length);
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c == '\\' && i + 1 < text.Length)
            {
                char next = text[i + 1];
                switch (next)
                {
                    case '\\': sb.Append('\\'); i++; break;
                    case 'r': sb.Append('\r'); i++; break;
                    case 'n': sb.Append('\n'); i++; break;
                    case 't': sb.Append('\t'); i++; break;
                    default:
                        sb.Append('\\');
                        break;
                }
            }
            else
            {
                sb.Append(c);
            }
        }
        return sb.ToString();
    }

    /// <summary>
    /// Strips protocol status prefixes (ERROR, FAILURE, SUCCESS, INTERRUPTION followed by ':' or ' ')
    /// from response strings.
    /// </summary>
    public static string StripStatusPrefix(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        string trimmed = text.Trim();
        string[] prefixes = { "ERROR", "FAILURE", "SUCCESS", "INTERRUPTION" };
        foreach (var prefix in prefixes)
        {
            if (trimmed.Equals(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return string.Empty;
            }

            if (trimmed.StartsWith(prefix + ":", StringComparison.OrdinalIgnoreCase))
            {
                return trimmed[(prefix.Length + 1)..].Trim();
            }

            if (trimmed.StartsWith(prefix + " ", StringComparison.OrdinalIgnoreCase))
            {
                return trimmed[(prefix.Length + 1)..].Trim();
            }
        }

        return trimmed;
    }

    /// <summary>
    /// Attempts to parse an immediate terminal result (INTERRUPTION, ERROR, FAILURE) from a socket response.
    /// </summary>
    public static TResult? TryCreateImmediateTerminalResult<TResult>(string? response, string operationId) where TResult : class, IOperationResult, new()
    {
        if (string.IsNullOrWhiteSpace(response))
        {
            return null;
        }

        string trimmed = response.Trim();
        if (trimmed.StartsWith("INTERRUPTION", StringComparison.OrdinalIgnoreCase))
        {
            string stripped = StripStatusPrefix(trimmed);
            string message = string.IsNullOrWhiteSpace(stripped) ? "Operation interrupted." : stripped;
            return new TResult
            {
                OperationId = operationId,
                Success = false,
                Interrupted = true,
                Message = UnescapeLine(message)
            };
        }

        if (trimmed.StartsWith("ERROR", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("FAILURE", StringComparison.OrdinalIgnoreCase))
        {
            return new TResult
            {
                OperationId = operationId,
                Success = false,
                Message = UnescapeLine(StripStatusPrefix(trimmed))
            };
        }

        return null;
    }

    public static (bool isBusy, bool isCompilation, string? kind, string? opId) ParseBusyResponse(string? response)
    {
        if (string.IsNullOrWhiteSpace(response))
        {
            return (false, false, null, null);
        }

        string trimmed = response.Trim();
        if (trimmed.Equals("COMPILING", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("UPDATING", StringComparison.OrdinalIgnoreCase))
        {
            return (true, true, "compile", null);
        }

        if (trimmed.StartsWith("BUSY", StringComparison.OrdinalIgnoreCase))
        {
            var parts = trimmed.Split(new[] { ' ', ':', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length <= 1)
            {
                return (true, false, "unknown", null);
            }

            string second = parts[1].ToLowerInvariant();
            if (second == "compile" || second == "refresh" || second == "recompile" || second == "reloading" || second == "updating")
            {
                return (true, true, second, parts.Length > 2 ? parts[2] : null);
            }

            return (true, false, parts[1], parts.Length > 2 ? parts[2] : null);
        }

        return (false, false, null, null);
    }
}
