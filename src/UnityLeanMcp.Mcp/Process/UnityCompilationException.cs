using System;
using System.Collections.Generic;

namespace UnityLeanMcp.Mcp;

public class UnityCompilationException : Exception
{
    public List<string> ErrorLines { get; }

    public UnityCompilationException(string message, List<string> errorLines) : base(message)
    {
        ErrorLines = errorLines;
    }
}
