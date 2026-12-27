using Xunit;

namespace UnityLeanMcp.Mcp.Tests;

[Trait("Category", "Unit")]
public class ProtocolCodecTests
{
    [Fact]
    public void EscapeLine_NullAndEmpty_ReturnsExpected()
    {
        Assert.Null(ProtocolCodec.EscapeLine(null));
        Assert.Equal(string.Empty, ProtocolCodec.EscapeLine(string.Empty));

        Assert.Null(ProtocolCodec.UnescapeLine(null));
        Assert.Equal(string.Empty, ProtocolCodec.UnescapeLine(string.Empty));
    }

    [Theory]
    [InlineData("Hello World")]
    [InlineData("Quotes \"remain\" unescaped in whole-line payloads")]
    [InlineData("\"\"")]
    [InlineData("Line1\nLine2")]
    [InlineData("Line1\r\nLine2")]
    [InlineData("Carriage\rReturn")]
    [InlineData("Tab\tSeparated\tValues")]
    [InlineData(@"C:\Program Files\Unity\Editor\Data")]
    [InlineData(@"C:\Folder\With\Trailing\Backslash\")]
    [InlineData(@"\\NetworkShare\Folder\Subfolder")]
    [InlineData(@"Literal \n is not a newline")]
    [InlineData(@"Literal \r and \t are not control chars")]
    [InlineData("Mixed: literal \\n and actual \n newline together")]
    [InlineData(@"Regex: \d+\s*\w+")]
    [InlineData("SUCCESS {\"status\":\"ok\",\"path\":\"C:\\\\Unity\"}")]
    public void LineCodec_Roundtrip_RestoresOriginalString(string input)
    {
        string escaped = ProtocolCodec.EscapeLine(input);
        string unescaped = ProtocolCodec.UnescapeLine(escaped);

        Assert.Equal(input, unescaped);
    }

    [Fact]
    public void LineCodec_DoesNotEscapeDoubleQuotes()
    {
        const string input = "SUCCESS {\"key\": \"value\"}";
        string escaped = ProtocolCodec.EscapeLine(input);

        // Quotes must remain as literal double-quotes in line-based responses
        Assert.Contains("\"key\"", escaped);
        Assert.DoesNotContain("\\\"", escaped);

        string unescaped = ProtocolCodec.UnescapeLine(escaped);
        Assert.Equal(input, unescaped);
    }

    [Fact]
    public void LineCodec_EscapesBackslashes_PreventingPathCorruption()
    {
        // When a path like C:\new\test or C:\read\table is sent,
        // \n and \r must not be mistakenly treated as control characters.
        const string windowsPath = @"C:\new\read\test\table";
        string escaped = ProtocolCodec.EscapeLine(windowsPath);

        // All backslashes must be escaped
        Assert.Equal(@"C:\\new\\read\\test\\table", escaped);

        string unescaped = ProtocolCodec.UnescapeLine(escaped);
        Assert.Equal(windowsPath, unescaped);
    }

    [Fact]
    public void LineCodec_HandlesLoneAndTrailingBackslashes()
    {
        const string trailingSlash = @"test\";
        string escaped = ProtocolCodec.EscapeLine(trailingSlash);
        Assert.Equal(@"test\\", escaped);

        string unescaped = ProtocolCodec.UnescapeLine(escaped);
        Assert.Equal(trailingSlash, unescaped);

        Assert.Equal(@"test\", ProtocolCodec.UnescapeLine(@"test\"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Hello\nWorld\r\nTab\t\\Slash\"Quote\"")]
    [InlineData(@"C:\new\read\test\")]
    public void SharedEditorProtocolCodec_MatchesHostLineCodec(string? input)
    {
        string? editorEscaped = UnityLeanMcp.ProtocolCodec.EscapeLine(input);
        string? hostEscaped = ProtocolCodec.EscapeLine(input);
        Assert.Equal(hostEscaped, editorEscaped);

        string? editorUnescaped = UnityLeanMcp.ProtocolCodec.UnescapeLine(editorEscaped);
        string? hostUnescaped = ProtocolCodec.UnescapeLine(hostEscaped);
        Assert.Equal(hostUnescaped, editorUnescaped);
        Assert.Equal(input, editorUnescaped);
    }

}
