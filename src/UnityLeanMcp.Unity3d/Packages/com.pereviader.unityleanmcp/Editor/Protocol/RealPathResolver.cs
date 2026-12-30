using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace UnityLeanMcp
{
    internal static class RealPathResolver
    {
        private static readonly MethodInfo s_FileResolveLinkTargetMethod =
            typeof(File).GetMethod("ResolveLinkTarget", BindingFlags.Public | BindingFlags.Static);

        private static readonly MethodInfo s_DirectoryResolveLinkTargetMethod =
            typeof(Directory).GetMethod("ResolveLinkTarget", BindingFlags.Public | BindingFlags.Static);

        [DllImport("libc", EntryPoint = "realpath", CharSet = CharSet.Ansi, SetLastError = true)]
        private static extern IntPtr UnixRealPath(string path, IntPtr resolvedPath);

        [DllImport("libc", EntryPoint = "free")]
        private static extern void UnixFree(IntPtr ptr);

        internal static StringComparison PathComparison =>
            RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        internal static StringComparer PathComparer =>
            RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

#nullable enable
        private static readonly AsyncLocal<Func<string, string?>?> s_CustomLinkResolver = new AsyncLocal<Func<string, string?>?>();

        internal static Func<string, string>? CustomRealPathResolver;

        internal static Func<string, string?>? CustomLinkResolver
        {
            get => s_CustomLinkResolver.Value;
            set => s_CustomLinkResolver.Value = value;
        }
#nullable restore

        internal static bool PathsEqual(string left, string right)
        {
            return string.Equals(
                TrimTrailingSeparators(left ?? string.Empty),
                TrimTrailingSeparators(right ?? string.Empty),
                PathComparison);
        }

        internal static string Normalize(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return path ?? string.Empty;
            string full = CustomRealPathResolver != null ? CustomRealPathResolver(path) : ResolveRealPath(path);
            return TrimTrailingSeparators(full);
        }

        internal static string TrimTrailingSeparators(string path)
        {
            if (string.IsNullOrEmpty(path))
            {
                return path;
            }

            string root = Path.GetPathRoot(path);
            if (!string.IsNullOrEmpty(root) && path.Length <= root.Length)
            {
                return path;
            }

            string trimmed = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (!string.IsNullOrEmpty(root) && trimmed.Length < root.Length)
            {
                return root;
            }

            return trimmed;
        }

        internal static bool IsPathRootedCrossPlatform(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return false;
            if (path[0] == '/' || path[0] == '\\') return true;
            if (path.Length >= 2 && IsAsciiLetter(path[0]) && path[1] == ':')
            {
                if (path.Length == 2 || path[2] == '/' || path[2] == '\\')
                    return true;
            }
            return false;
        }

        private static bool IsAsciiLetter(char c) =>
            (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z');

        internal static string NormalizePathRelativeToProject(string path, string projectRoot)
        {
            if (string.IsNullOrEmpty(path)) return "";
            if (TryResolveExistingPath(path, projectRoot, out string canonicalPath))
                path = canonicalPath;
            string p = path.Trim().Replace('\\', '/');
            string normRoot = (projectRoot ?? "").Replace('\\', '/').TrimEnd('/');
            var rootComparison = normRoot.Length >= 2 && char.IsLetter(normRoot[0]) && normRoot[1] == ':'
                ? StringComparison.OrdinalIgnoreCase : PathComparison;
            if (!string.IsNullOrEmpty(normRoot))
            {
                if (p.Equals(normRoot, rootComparison))
                {
                    return "";
                }
                if (p.StartsWith(normRoot + "/", rootComparison))
                {
                    p = p.Substring(normRoot.Length + 1);
                }
            }
            if (p.StartsWith("./", StringComparison.Ordinal))
                p = p.Substring(2);
            if (p.StartsWith("/", StringComparison.Ordinal))
                p = p.TrimStart('/');
            if (p == "." || p == "./")
                return "";
            return p;
        }

        internal static bool TryResolveExistingPath(string rawPath, string projectRoot, out string fullPath)
        {
            fullPath = string.Empty;
            if (string.IsNullOrWhiteSpace(rawPath) || string.IsNullOrWhiteSpace(projectRoot))
                return false;

            string trimmed = rawPath.Trim();
            try
            {
                string normRoot = Path.GetFullPath(projectRoot).Replace('\\', '/').TrimEnd('/');
                if (IsPathRootedCrossPlatform(trimmed))
                {
                    string candidate = Path.GetFullPath(trimmed);
                    if (IsWithinProjectRoot(candidate, normRoot) &&
                        (File.Exists(candidate) || Directory.Exists(candidate)))
                    {
                        fullPath = candidate;
                        return true;
                    }

                    if (trimmed[0] == '/' || trimmed[0] == '\\')
                    {
                        string relTrimmed = trimmed.TrimStart('/', '\\');
                        string projectRelativePath = Path.GetFullPath(Path.Combine(projectRoot, relTrimmed));
                        if (IsWithinProjectRoot(projectRelativePath, normRoot) &&
                            (File.Exists(projectRelativePath) || Directory.Exists(projectRelativePath)))
                        {
                            fullPath = projectRelativePath;
                            return true;
                        }
                    }

                    return false;
                }

                string combined = Path.GetFullPath(Path.Combine(projectRoot, trimmed));
                if (IsWithinProjectRoot(combined, normRoot) &&
                    (File.Exists(combined) || Directory.Exists(combined)))
                {
                    fullPath = combined;
                    return true;
                }

                return false;
            }
            catch
            {
                return false;
            }
        }

        private static bool IsWithinProjectRoot(string fullPath, string normRoot)
        {
            string normFull = fullPath.Replace('\\', '/');
            return normFull.Equals(normRoot, PathComparison) ||
                   normFull.StartsWith(normRoot + "/", PathComparison);
        }

        internal static bool MatchesAnyFilter(string filePath, IReadOnlyList<string> filters)
        {
            for (int i = 0; i < filters.Count; i++)
            {
                string f = filters[i];
                if (string.IsNullOrEmpty(f) || f == "/")
                {
                    return true;
                }

                if (f.EndsWith("/", StringComparison.Ordinal))
                {
                    if (filePath.StartsWith(f, PathComparison))
                        return true;
                }
                else
                {
                    if (filePath.Equals(f, PathComparison))
                        return true;
                }
            }
            return false;
        }

        internal static string ResolveRealPath(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return path ?? string.Empty;
            }

            try
            {
                string current = TrimTrailingSeparators(Path.GetFullPath(path));

                int loopCount = 0;
                const int maxHops = 32;

                while (loopCount++ < maxHops)
                {
                    string finalTarget = ResolveLink(current);
                    if (!string.IsNullOrWhiteSpace(finalTarget))
                    {
                        string targetFull = TrimTrailingSeparators(Path.GetFullPath(finalTarget));
                        if (!string.Equals(targetFull, current, StringComparison.Ordinal))
                        {
                            current = targetFull;
                            continue;
                        }
                    }

                    string resolvedAncestor = ResolveAncestors(current);
                    if (resolvedAncestor != null)
                    {
                        string ancestorFull = TrimTrailingSeparators(Path.GetFullPath(resolvedAncestor));
                        if (!string.Equals(ancestorFull, current, StringComparison.Ordinal))
                        {
                            current = ancestorFull;
                            continue;
                        }
                    }

                    break;
                }

                return CanonicalizeExistingPathCasing(current);
            }
            catch
            {
                return TrimTrailingSeparators(path);
            }
        }

        private static string ResolveAncestors(string path)
        {
            string root = Path.GetPathRoot(path);
            if (string.IsNullOrEmpty(root))
            {
                return null;
            }

            string relative = path.Substring(root.Length);
            string[] parts = relative.Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries);

            string current = root;
            for (int i = 0; i < parts.Length; i++)
            {
                current = Path.Combine(current, parts[i]);
                string target = ResolveLink(current);
                if (!string.IsNullOrWhiteSpace(target))
                {
                    string targetPath = TrimTrailingSeparators(Path.GetFullPath(target));
                    if (!string.Equals(targetPath, current, StringComparison.Ordinal))
                    {
                        if (i + 1 == parts.Length)
                        {
                            return targetPath;
                        }

                        string remainder = string.Join(Path.DirectorySeparatorChar.ToString(), parts, i + 1, parts.Length - (i + 1));
                        return Path.Combine(targetPath, remainder);
                    }
                }
            }

            return null;
        }

        private static string ResolveLink(string path)
        {
            try
            {
                string trimmed = TrimTrailingSeparators(path);
                var customResolver = CustomLinkResolver;
                if (customResolver != null)
                {
                    string customTarget = customResolver(trimmed) ?? customResolver(trimmed.Replace('\\', '/'));
                    if (!string.IsNullOrWhiteSpace(customTarget))
                    {
                        if (File.Exists(customTarget))
                        {
                            return new FileInfo(customTarget).FullName;
                        }

                        if (Directory.Exists(customTarget))
                        {
                            return new DirectoryInfo(customTarget).FullName;
                        }

                        return customTarget;
                    }
                }

                if (File.Exists(trimmed))
                {
                    return ResolveOsLinkTarget(s_FileResolveLinkTargetMethod, trimmed);
                }

                if (Directory.Exists(trimmed))
                {
                    return ResolveOsLinkTarget(s_DirectoryResolveLinkTargetMethod, trimmed);
                }
            }
            catch
            {
            }

            return null;
        }

        private static string ResolveOsLinkTarget(MethodInfo resolveMethod, string path)
        {
            if (resolveMethod != null)
            {
                var info = resolveMethod.Invoke(null, new object[] { path, true }) as FileSystemInfo;
                return info != null && !string.IsNullOrWhiteSpace(info.FullName) ? info.FullName : null;
            }

            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                return ResolveUnixRealPath(path);
            }

            return null;
        }

        private static string ResolveUnixRealPath(string path)
        {
            IntPtr ptr = IntPtr.Zero;
            try
            {
                ptr = UnixRealPath(path, IntPtr.Zero);
                if (ptr == IntPtr.Zero)
                {
                    return null;
                }

                int length = 0;
                while (Marshal.ReadByte(ptr, length) != 0)
                {
                    length++;
                }

                if (length == 0)
                {
                    return null;
                }

                byte[] bytes = new byte[length];
                Marshal.Copy(ptr, bytes, 0, length);
                return Encoding.UTF8.GetString(bytes);
            }
            catch
            {
                return null;
            }
            finally
            {
                if (ptr != IntPtr.Zero)
                {
                    UnixFree(ptr);
                }
            }
        }

        private static string CanonicalizeExistingPathCasing(string path)
        {
            string root = Path.GetPathRoot(path);
            if (string.IsNullOrEmpty(root))
            {
                return path;
            }

            string relative = path.Substring(root.Length);
            if (string.IsNullOrEmpty(relative))
            {
                return path;
            }

            string[] parts = relative.Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries);
            string current = root;

            for (int i = 0; i < parts.Length; i++)
            {
                string segment = parts[i];
                string candidate = Path.Combine(current, segment);
                if (!File.Exists(candidate) && !Directory.Exists(candidate))
                {
                    for (int j = i; j < parts.Length; j++)
                    {
                        current = Path.Combine(current, parts[j]);
                    }

                    return current;
                }

                current = Path.Combine(current, ResolveEntryCasing(current, segment));
            }

            return current;
        }

        private static string ResolveEntryCasing(string parentDir, string segment)
        {
            try
            {
                var entries = RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
                    ? Directory.EnumerateFileSystemEntries(parentDir, segment)
                    : Directory.EnumerateFileSystemEntries(parentDir);

                string caseInsensitiveMatch = null;
                foreach (string entry in entries)
                {
                    string name = Path.GetFileName(entry);
                    if (string.Equals(name, segment, StringComparison.Ordinal))
                    {
                        return segment;
                    }

                    if (caseInsensitiveMatch == null &&
                        string.Equals(name, segment, StringComparison.OrdinalIgnoreCase))
                    {
                        caseInsensitiveMatch = name;
                    }
                }

                return caseInsensitiveMatch ?? segment;
            }
            catch
            {
                return segment;
            }
        }
    }
}
