namespace UnityLeanMcp.Mcp;

public class StructuredCompilerDiagnostic
{
    public string File { get; set; } = "";
    public int Line { get; set; }
    public int Column { get; set; }
    public string Severity { get; set; } = "";
    public string Code { get; set; } = "";
    public string Message { get; set; } = "";
}
