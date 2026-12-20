using System;
using System.IO;
using System.Text;

namespace UnityLeanMcp
{
    // Every request names its intended project on the same connection that
    // executes the command. A recycled port can never redirect a mutation.
    internal static class ProjectCommandEnvelope
    {
        private const string Prefix = "PROJECT ";

        private sealed class CachedProjectInfo
        {
            public readonly string RawProjectRoot;
            public readonly string NormalizedProjectRoot;
            public readonly string EncodedToken;
            public readonly string EncodedPrefix;
            public volatile string LastVerifiedToken;

            public CachedProjectInfo(string rawProjectRoot, string normalizedProjectRoot, string encodedToken, string encodedPrefix)
            {
                RawProjectRoot = rawProjectRoot;
                NormalizedProjectRoot = normalizedProjectRoot;
                EncodedToken = encodedToken;
                EncodedPrefix = encodedPrefix;
                LastVerifiedToken = encodedToken;
            }
        }

        private static volatile CachedProjectInfo s_CachedEncodeInfo;
        private static volatile CachedProjectInfo s_CachedDecodeInfo;

        internal static void InvalidateCache()
        {
            s_CachedEncodeInfo = null;
            s_CachedDecodeInfo = null;
        }

        private static bool CanUseCache()
        {
            return RealPathResolver.CustomRealPathResolver == null &&
                   RealPathResolver.CustomLinkResolver == null;
        }

        private static CachedProjectInfo CreateCachedInfo(string projectRoot)
        {
            string normalized = RealPathResolver.Normalize(projectRoot);
            string token = Convert.ToBase64String(Encoding.UTF8.GetBytes(normalized));
            string prefix = Prefix + token + " ";
            return new CachedProjectInfo(projectRoot, normalized, token, prefix);
        }

        public static string Encode(string projectRoot, string command)
        {
            if (!CanUseCache())
            {
                return Prefix + Convert.ToBase64String(Encoding.UTF8.GetBytes(RealPathResolver.Normalize(projectRoot))) + " " + command;
            }

            CachedProjectInfo cached = s_CachedEncodeInfo;
            if (cached == null || !string.Equals(cached.RawProjectRoot, projectRoot, StringComparison.Ordinal))
            {
                cached = CreateCachedInfo(projectRoot);
                s_CachedEncodeInfo = cached;
            }

            return cached.EncodedPrefix + command;
        }

        public static bool TryDecode(string line, string projectRoot, out string command)
        {
            command = null;
            if (string.IsNullOrEmpty(line) || !line.StartsWith(Prefix, StringComparison.Ordinal)) return false;
            int separator = line.IndexOf(' ', Prefix.Length);
            if (separator < 0 || separator == line.Length - 1) return false;
            try
            {
                int tokenLength = separator - Prefix.Length;
                if (CanUseCache())
                {
                    CachedProjectInfo cached = s_CachedDecodeInfo;
                    if (cached == null || !string.Equals(cached.RawProjectRoot, projectRoot, StringComparison.Ordinal))
                    {
                        cached = CreateCachedInfo(projectRoot);
                        s_CachedDecodeInfo = cached;
                    }

                    string encodedToken = cached.EncodedToken;
                    if (tokenLength == encodedToken.Length &&
                        string.CompareOrdinal(line, Prefix.Length, encodedToken, 0, tokenLength) == 0)
                    {
                        command = line.Substring(separator + 1);
                        return true;
                    }

                    string lastVerified = cached.LastVerifiedToken;
                    if (lastVerified != null &&
                        tokenLength == lastVerified.Length &&
                        string.CompareOrdinal(line, Prefix.Length, lastVerified, 0, tokenLength) == 0)
                    {
                        command = line.Substring(separator + 1);
                        return true;
                    }

                    string rawToken = line.Substring(Prefix.Length, tokenLength);
                    string expected = Encoding.UTF8.GetString(Convert.FromBase64String(rawToken));
                    if (!string.Equals(RealPathResolver.Normalize(expected), cached.NormalizedProjectRoot, RealPathResolver.PathComparison))
                    {
                        return false;
                    }

                    cached.LastVerifiedToken = rawToken;
                    command = line.Substring(separator + 1);
                    return true;
                }

                string uncachedExpected = Encoding.UTF8.GetString(Convert.FromBase64String(line.Substring(Prefix.Length, tokenLength)));
                if (!string.Equals(RealPathResolver.Normalize(uncachedExpected), RealPathResolver.Normalize(projectRoot), RealPathResolver.PathComparison)) return false;
                command = line.Substring(separator + 1);
                return true;
            }
            catch (Exception ex) when (ex is ArgumentException || ex is FormatException || ex is NotSupportedException || ex is IOException)
            {
                return false;
            }
        }
    }
}
