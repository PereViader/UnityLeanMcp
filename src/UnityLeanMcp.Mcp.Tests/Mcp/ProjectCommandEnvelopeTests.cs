using System;
using System.IO;
using System.Text;
using Xunit;

namespace UnityLeanMcp.Mcp.Tests;

[Trait("Category", "Unit")]
public class ProjectCommandEnvelopeTests
{
    [Fact]
    public void EncodeAndTryDecode_RoundTrip_Succeeds()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "UnityLeanMcp_EnvelopeTest_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            ProjectCommandEnvelope.InvalidateCache();

            string encoded = ProjectCommandEnvelope.Encode(tempDir, "PING");
            Assert.StartsWith("PROJECT ", encoded, StringComparison.Ordinal);

            bool ok = ProjectCommandEnvelope.TryDecode(encoded, tempDir, out string command);
            Assert.True(ok);
            Assert.Equal("PING", command);

            // Second call hits fast path (LastVerifiedToken)
            bool okCached = ProjectCommandEnvelope.TryDecode(encoded, tempDir, out string cachedCommand);
            Assert.True(okCached);
            Assert.Equal("PING", cachedCommand);
        }
        finally
        {
            ProjectCommandEnvelope.InvalidateCache();
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public void TryDecode_RejectsMismatchedProjectRootAndMalformedLines()
    {
        string tempDir1 = Path.Combine(Path.GetTempPath(), "UnityLeanMcp_EnvelopeA_" + Guid.NewGuid().ToString("N"));
        string tempDir2 = Path.Combine(Path.GetTempPath(), "UnityLeanMcp_EnvelopeB_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir1);
        Directory.CreateDirectory(tempDir2);
        try
        {
            ProjectCommandEnvelope.InvalidateCache();

            string encoded = ProjectCommandEnvelope.Encode(tempDir1, "PING");

            Assert.False(ProjectCommandEnvelope.TryDecode(encoded, tempDir2, out _));
            Assert.False(ProjectCommandEnvelope.TryDecode(null!, tempDir1, out _));
            Assert.False(ProjectCommandEnvelope.TryDecode(string.Empty, tempDir1, out _));
            Assert.False(ProjectCommandEnvelope.TryDecode("PING", tempDir1, out _));
            Assert.False(ProjectCommandEnvelope.TryDecode("PROJECT notbase64! PING", tempDir1, out _));
            Assert.False(ProjectCommandEnvelope.TryDecode("PROJECT " + Convert.ToBase64String(Encoding.UTF8.GetBytes(tempDir1)), tempDir1, out _));
        }
        finally
        {
            ProjectCommandEnvelope.InvalidateCache();
            if (Directory.Exists(tempDir1)) Directory.Delete(tempDir1, true);
            if (Directory.Exists(tempDir2)) Directory.Delete(tempDir2, true);
        }
    }

    [Fact]
    public void TryDecode_AcceptsAlternateRawTokenForSameNormalizedRoot()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "UnityLeanMcp_EnvelopeAlt_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            ProjectCommandEnvelope.InvalidateCache();

            // Prime cache with clean path
            string encodedClean = ProjectCommandEnvelope.Encode(tempDir, "PING");
            Assert.True(ProjectCommandEnvelope.TryDecode(encodedClean, tempDir, out _));

            // Build envelope with trailing separator so raw base64 token differs
            string withTrailing = tempDir + Path.DirectorySeparatorChar;
            string altLine = "PROJECT " + Convert.ToBase64String(Encoding.UTF8.GetBytes(withTrailing)) + " EVAL 1+1";

            Assert.True(ProjectCommandEnvelope.TryDecode(altLine, tempDir, out string command));
            Assert.Equal("EVAL 1+1", command);

            // Subsequent call with the alternate token should also succeed via updated LastVerifiedToken
            Assert.True(ProjectCommandEnvelope.TryDecode(altLine, tempDir, out string command2));
            Assert.Equal("EVAL 1+1", command2);
        }
        finally
        {
            ProjectCommandEnvelope.InvalidateCache();
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public void EncodeAndTryDecode_BypassCache_WhenCustomResolverActive()
    {
        int calls = 0;
        var previous = RealPathResolver.CustomRealPathResolver;
        try
        {
            ProjectCommandEnvelope.InvalidateCache();
            RealPathResolver.CustomRealPathResolver = p =>
            {
                string normalized = p.Replace('\\', '/');
                if (normalized == "/fake/project")
                {
                    calls++;
                }
                return normalized;
            };

            string encoded1 = ProjectCommandEnvelope.Encode("/fake/project", "PING");
            string encoded2 = ProjectCommandEnvelope.Encode("/fake/project", "PING");
            Assert.Equal(encoded1, encoded2);
            Assert.Equal(2, calls);

            Assert.True(ProjectCommandEnvelope.TryDecode(encoded1, "/fake/project", out string cmd));
            Assert.Equal("PING", cmd);
            Assert.Equal(4, calls); // expected + projectRoot both resolved
        }
        finally
        {
            RealPathResolver.CustomRealPathResolver = previous;
            ProjectCommandEnvelope.InvalidateCache();
        }
    }
}
