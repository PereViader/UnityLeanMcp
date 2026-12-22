#nullable disable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using UnityEditor;
using UnityEditor.Compilation;
using UnityEngine;
using UnityPackageInfo = UnityEditor.PackageManager.PackageInfo;

namespace UnityLeanMcp
{
    /// <summary>
    /// Computes deterministic SHA-256 fingerprints over Unity compilation inputs,
    /// assembly graph metadata, compiler options, and immutable package caches.
    /// </summary>
    internal static class CompilationInputIdentityCalculator
    {
        private const int ParallelHashThreshold = 4;
        private const string HexDigits = "0123456789ABCDEF";

        private struct CachedFileDigest
        {
            public long Length;
            public long LastWriteUtcTicks;
            public string Digest;
        }

        private readonly struct ImmutablePathRoots
        {
            private readonly string _packageCacheRoot;
            private readonly string _packageCachePrefix;
            private readonly string _editorContentsRoot;
            private readonly string _editorContentsPrefix;

            public ImmutablePathRoots(string projectRoot)
            {
                _packageCacheRoot = NormalizeDirectory(Path.Combine(projectRoot, "Library", "PackageCache"));
                _packageCachePrefix = _packageCacheRoot != null ? _packageCacheRoot + "/" : null;

                string editorContentsRoot = null;
                string editorContents = EditorApplication.applicationContentsPath;
                if (!string.IsNullOrWhiteSpace(editorContents))
                {
                    try
                    {
                        editorContentsRoot = NormalizeDirectory(Path.GetFullPath(editorContents));
                    }
                    catch { }
                }

                _editorContentsRoot = editorContentsRoot;
                _editorContentsPrefix = editorContentsRoot != null ? editorContentsRoot + "/" : null;
            }

            public bool Contains(string fullPath)
            {
                if (string.IsNullOrWhiteSpace(fullPath))
                    return false;
                string normCandidate = NormalizeDirectory(fullPath);
                return IsUnderNormalized(normCandidate, _packageCacheRoot, _packageCachePrefix) ||
                       IsUnderNormalized(normCandidate, _editorContentsRoot, _editorContentsPrefix);
            }

            private static string NormalizeDirectory(string path)
            {
                if (string.IsNullOrWhiteSpace(path))
                    return null;
                return path.Replace('\\', '/').TrimEnd('/');
            }

            private static bool IsUnderNormalized(string normCandidate, string normDir, string normDirPrefix)
            {
                if (normDir == null)
                    return false;
                return normCandidate.Equals(normDir, RealPathResolver.PathComparison) ||
                       normCandidate.StartsWith(normDirPrefix, RealPathResolver.PathComparison);
            }
        }

        private static readonly ConcurrentDictionary<string, CachedFileDigest> s_ImmutablePackageFileDigestCache =
            new ConcurrentDictionary<string, CachedFileDigest>(RealPathResolver.PathComparer);

        internal static string ComputeCompilationInputIdentity() =>
            ComputeCompilationInputIdentity(out _);

        internal static string ComputeCompilationInputIdentity(out string diskFilesIdentity)
        {
            var projects = UnityRuntimeCompat.GetCompiledProjects() ?? Array.Empty<CompiledProjectSnapshot>();
            string[] userPrecompiled = CompilationPipeline.GetPrecompiledAssemblyPaths(CompilationPipeline.PrecompiledAssemblySources.UserAssembly) ?? new string[0];
            return ComputeCompilationInputIdentity(projects, userPrecompiled, out diskFilesIdentity);
        }

        internal static string ComputeCompilationInputIdentity(
            CompiledProjectSnapshot[] projects,
            string[] userPrecompiled,
            out string diskFilesIdentity)
        {
            string projectRoot = Path.GetFullPath(UnityLeanMcpPaths.ProjectRoot);
            var immutableRoots = new ImmutablePathRoots(projectRoot);
            projects = projects ?? Array.Empty<CompiledProjectSnapshot>();
            userPrecompiled = userPrecompiled ?? new string[0];

            var manifest = new StringBuilder();
            var diskManifest = new StringBuilder();
            var diskPaths = CollectCompilationInputFiles(projectRoot, immutableRoots, projects, userPrecompiled);
            var contentPaths = new SortedSet<string>(diskPaths, RealPathResolver.PathComparer);

            AppendIdentity(manifest, "unity", Application.unityVersion);
            AppendIdentity(manifest, "optimization", CompilationPipeline.codeOptimization.ToString());

            foreach (var project in projects.OrderBy(p => p?.Name, StringComparer.Ordinal))
            {
                if (project == null) continue;
                AppendIdentity(manifest, "assembly", project.Name);
                if (project.CompilerOptions != null)
                {
                    AppendIdentity(manifest, "flags", project.FlagsString);
                }
                else
                {
                    AppendIdentity(manifest, "is-editor-only", project.IsEditorOnly);
                    if (!string.IsNullOrWhiteSpace(project.ProjectFilePath))
                    {
                        string projectFile = ResolveCompilerPath(project.ProjectFilePath, projectRoot);
                        AppendIdentity(manifest, "project-file", projectFile);
                        if (File.Exists(projectFile))
                        {
                            contentPaths.Add(projectFile);
                        }
                    }
                }

                AppendIdentity(manifest, "defines", string.Join("\u001f", (project.Defines ?? Array.Empty<string>()).OrderBy(d => d, StringComparer.Ordinal)));

                foreach (string source in (project.SourceFiles ?? Array.Empty<string>()).OrderBy(p => p, RealPathResolver.PathComparer))
                {
                    string path = ResolveCompilerPath(source, projectRoot);
                    AppendIdentity(manifest, "source", path);
                    contentPaths.Add(path);
                }

                foreach (string reference in (project.ReferencedProjectNames ?? Array.Empty<string>()).OrderBy(r => r, StringComparer.Ordinal))
                {
                    AppendIdentity(manifest, "assembly-reference", reference);
                }

                foreach (string reference in (project.ReferencePaths ?? Array.Empty<string>()).OrderBy(p => p, RealPathResolver.PathComparer))
                {
                    AppendIdentity(manifest, "compiled-reference", NormalizeCompilerPath(reference));
                }

                if (project.CompilerOptions != null)
                {
                    var compilerOptions = project.CompilerOptions;
                    AppendIdentity(manifest, "compiler-allow-unsafe", compilerOptions.AllowUnsafeCode);
                    AppendIdentity(manifest, "compiler-api-compatibility", compilerOptions.ApiCompatibilityLevel);
                    AppendIdentity(manifest, "compiler-optimization", compilerOptions.CodeOptimization);
                    AppendIdentity(manifest, "compiler-language-version", compilerOptions.LanguageVersion);
                    AppendIdentity(manifest, "compiler-arguments", string.Join("\u001f", compilerOptions.AdditionalCompilerArguments ?? new string[0]));
                    AddCompilerOptionFiles(manifest, contentPaths, "compiler-response", compilerOptions.ResponseFiles, projectRoot);
                    AddCompilerOptionFiles(manifest, contentPaths, "compiler-analyzer-config", new[] { compilerOptions.AnalyzerConfigPath }, projectRoot);
                    AddCompilerOptionFiles(manifest, contentPaths, "compiler-analyzer-additional", compilerOptions.RoslynAdditionalFilePaths, projectRoot);
                    AddCompilerOptionFiles(manifest, contentPaths, "compiler-analyzer-dll", compilerOptions.RoslynAnalyzerDllPaths, projectRoot);
                    AddCompilerOptionFiles(manifest, contentPaths, "compiler-analyzer-rules", new[] { compilerOptions.RoslynAnalyzerRulesetPath }, projectRoot);
                }
            }

            foreach (string path in userPrecompiled.Select(p => ResolveCompilerPath(p, projectRoot)).OrderBy(p => p, RealPathResolver.PathComparer))
            {
                AppendIdentity(manifest, "user-binary", path);
                contentPaths.Add(path);
            }

            string[] orderedPaths = new string[contentPaths.Count];
            contentPaths.CopyTo(orderedPaths);
            string[] digests = ComputeFileDigests(orderedPaths, immutableRoots);

            for (int i = 0; i < orderedPaths.Length; i++)
            {
                string path = orderedPaths[i];
                string digest = digests[i];
                AppendIdentity(manifest, "input-path", path);
                AppendIdentity(manifest, "input-content", digest);
                if (diskPaths.Contains(path))
                {
                    AppendIdentity(diskManifest, "input-path", path);
                    AppendIdentity(diskManifest, "input-content", digest);
                }
            }

            using (var sha = SHA256.Create())
            {
                diskFilesIdentity = ComputeHexDigest(sha, diskManifest.ToString());
                return ComputeHexDigest(sha, manifest.ToString());
            }
        }

        internal static string ComputeCompilationInputFilesIdentity()
        {
            var projects = UnityRuntimeCompat.GetCompiledProjects() ?? Array.Empty<CompiledProjectSnapshot>();
            string[] userPrecompiled = CompilationPipeline.GetPrecompiledAssemblyPaths(CompilationPipeline.PrecompiledAssemblySources.UserAssembly) ?? new string[0];
            return ComputeCompilationInputFilesIdentity(projects, userPrecompiled);
        }

        internal static string ComputeCompilationInputFilesIdentity(
            CompiledProjectSnapshot[] projects,
            string[] userPrecompiled)
        {
            string projectRoot = Path.GetFullPath(UnityLeanMcpPaths.ProjectRoot);
            var immutableRoots = new ImmutablePathRoots(projectRoot);
            projects = projects ?? Array.Empty<CompiledProjectSnapshot>();
            userPrecompiled = userPrecompiled ?? new string[0];
            var diskPaths = CollectCompilationInputFiles(projectRoot, immutableRoots, projects, userPrecompiled);

            string[] orderedPaths = new string[diskPaths.Count];
            diskPaths.CopyTo(orderedPaths);
            string[] digests = ComputeFileDigests(orderedPaths, immutableRoots);

            var manifest = new StringBuilder();
            for (int i = 0; i < orderedPaths.Length; i++)
            {
                AppendIdentity(manifest, "input-path", orderedPaths[i]);
                AppendIdentity(manifest, "input-content", digests[i]);
            }

            using (var sha = SHA256.Create())
            {
                return ComputeHexDigest(sha, manifest.ToString());
            }
        }

        private static string[] ComputeFileDigests(string[] orderedPaths, ImmutablePathRoots immutableRoots)
        {
            int count = orderedPaths.Length;
            var digests = new string[count];
            if (count == 0)
                return digests;

            if (count < ParallelHashThreshold)
            {
                using (var sha = SHA256.Create())
                {
                    for (int i = 0; i < count; i++)
                        digests[i] = GetFileContentDigest(orderedPaths[i], immutableRoots, sha);
                }
                return digests;
            }

            try
            {
                Parallel.For(
                    0,
                    count,
                    () => SHA256.Create(),
                    (i, _, sha) =>
                    {
                        digests[i] = GetFileContentDigest(orderedPaths[i], immutableRoots, sha);
                        return sha;
                    },
                    sha => sha.Dispose());
            }
            catch (AggregateException ex)
            {
                var flattened = ex.Flatten();
                if (flattened.InnerExceptions.Count == 1)
                    ExceptionDispatchInfo.Capture(flattened.InnerExceptions[0]).Throw();
                throw flattened;
            }

            return digests;
        }

        private static string GetFileContentDigest(string path, ImmutablePathRoots immutableRoots, SHA256 sha)
        {
            if (immutableRoots.Contains(path))
            {
                var info = new FileInfo(path);
                if (!info.Exists)
                    return "missing";

                long length = info.Length;
                long writeTicks = info.LastWriteTimeUtc.Ticks;
                if (s_ImmutablePackageFileDigestCache.TryGetValue(path, out var cached) &&
                    cached.Length == length &&
                    cached.LastWriteUtcTicks == writeTicks)
                {
                    return cached.Digest;
                }

                using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 16384, FileOptions.SequentialScan))
                {
                    string digest = FormatHexUpper(sha.ComputeHash(stream));
                    s_ImmutablePackageFileDigestCache[path] = new CachedFileDigest
                    {
                        Length = length,
                        LastWriteUtcTicks = writeTicks,
                        Digest = digest
                    };
                    return digest;
                }
            }

            try
            {
                using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 16384, FileOptions.SequentialScan))
                {
                    return FormatHexUpper(sha.ComputeHash(stream));
                }
            }
            catch (FileNotFoundException)
            {
                return "missing";
            }
            catch (DirectoryNotFoundException)
            {
                return "missing";
            }
            catch (UnauthorizedAccessException) when (Directory.Exists(path))
            {
                return "missing";
            }
        }

        private static string ComputeHexDigest(SHA256 sha, string text) =>
            FormatHexUpper(sha.ComputeHash(Encoding.UTF8.GetBytes(text)));

        private static string FormatHexUpper(byte[] hash)
        {
            var chars = new char[hash.Length * 2];
            for (int i = 0; i < hash.Length; i++)
            {
                byte b = hash[i];
                chars[i * 2] = HexDigits[b >> 4];
                chars[i * 2 + 1] = HexDigits[b & 0x0F];
            }
            return new string(chars);
        }

        private static SortedSet<string> CollectCompilationInputFiles(
            string projectRoot,
            ImmutablePathRoots immutableRoots,
            CompiledProjectSnapshot[] projects,
            string[] userPrecompiled)
        {
            var paths = new SortedSet<string>(RealPathResolver.PathComparer);
            var inputDirectories = new SortedSet<string>(RealPathResolver.PathComparer)
            {
                Path.Combine(projectRoot, "Assets"),
                Path.Combine(projectRoot, "Packages")
            };

            foreach (UnityPackageInfo package in UnityPackageInfo.GetAllRegisteredPackages() ?? new UnityPackageInfo[0])
            {
                if (package == null || string.IsNullOrWhiteSpace(package.resolvedPath)) continue;
                string resolved = Path.GetFullPath(package.resolvedPath);
                if (immutableRoots.Contains(resolved))
                    continue;
                inputDirectories.Add(resolved);
                AddExistingInput(paths, Path.Combine(resolved, "package.json"));
            }

            foreach (string root in inputDirectories)
            {
                CollectDirectoryInputFiles(root, paths);
            }

            AddExistingInput(paths, Path.Combine(projectRoot, "ProjectSettings", "ProjectSettings.asset"));
            AddExistingInput(paths, Path.Combine(projectRoot, "ProjectSettings", "EditorSettings.asset"));
            AddExistingInput(paths, Path.Combine(projectRoot, "ProjectSettings", "PackageManagerSettings.asset"));
            AddExistingInput(paths, Path.Combine(projectRoot, "Packages", "manifest.json"));
            AddExistingInput(paths, Path.Combine(projectRoot, "Packages", "packages-lock.json"));

            foreach (var project in projects)
            {
                if (project == null) continue;
                foreach (string source in project.SourceFiles ?? Array.Empty<string>())
                    paths.Add(ResolveCompilerPath(source, projectRoot));
                if (project.CompilerOptions != null)
                {
                    var options = project.CompilerOptions;
                    AddPaths(paths, options.ResponseFiles, projectRoot);
                    AddPaths(paths, new[] { options.AnalyzerConfigPath }, projectRoot);
                    AddPaths(paths, options.RoslynAdditionalFilePaths, projectRoot);
                    AddPaths(paths, options.RoslynAnalyzerDllPaths, projectRoot);
                    AddPaths(paths, new[] { options.RoslynAnalyzerRulesetPath }, projectRoot);
                }
            }

            foreach (string path in userPrecompiled)
            {
                string resolved = ResolveCompilerPath(path, projectRoot);
                paths.Add(resolved);
                if (File.Exists(resolved + ".meta")) paths.Add(resolved + ".meta");
            }
            return paths;
        }

        private static void CollectDirectoryInputFiles(string root, SortedSet<string> paths)
        {
            if (!Directory.Exists(root)) return;
            var pending = new Stack<string>();
            pending.Push(root);
            while (pending.Count > 0)
            {
                string directory = pending.Pop();
                foreach (string file in Directory.EnumerateFiles(directory))
                {
                    if (IsCompilationInputFile(file))
                        paths.Add(Path.GetFullPath(file));
                }

                foreach (string child in Directory.EnumerateDirectories(directory))
                {
                    string childName = Path.GetFileName(child);
                    if (string.IsNullOrEmpty(childName) || childName.StartsWith(".", StringComparison.Ordinal) ||
                        childName.EndsWith("~", StringComparison.Ordinal))
                        continue;
                    if ((File.GetAttributes(child) & FileAttributes.ReparsePoint) != 0)
                        continue;
                    pending.Push(child);
                }
            }
        }

        private static bool IsCompilationInputFile(string file)
        {
            string extension = Path.GetExtension(file);
            string fileName = Path.GetFileName(file);
            return extension.Equals(".cs", StringComparison.OrdinalIgnoreCase) ||
                extension.Equals(".asmdef", StringComparison.OrdinalIgnoreCase) ||
                extension.Equals(".asmref", StringComparison.OrdinalIgnoreCase) ||
                extension.Equals(".rsp", StringComparison.OrdinalIgnoreCase) ||
                extension.Equals(".additionalfile", StringComparison.OrdinalIgnoreCase) ||
                extension.Equals(".ruleset", StringComparison.OrdinalIgnoreCase) ||
                fileName.Equals(".editorconfig", StringComparison.OrdinalIgnoreCase) ||
                fileName.EndsWith(".globalconfig", StringComparison.OrdinalIgnoreCase) ||
                extension.Equals(".dll", StringComparison.OrdinalIgnoreCase) ||
                fileName.EndsWith(".asmdef.meta", StringComparison.OrdinalIgnoreCase) ||
                fileName.EndsWith(".asmref.meta", StringComparison.OrdinalIgnoreCase) ||
                fileName.EndsWith(".dll.meta", StringComparison.OrdinalIgnoreCase);
        }

        private static void AddPaths(SortedSet<string> paths, string[] values, string projectRoot)
        {
            foreach (string value in values ?? new string[0])
                if (!string.IsNullOrWhiteSpace(value)) paths.Add(ResolveCompilerPath(value, projectRoot));
        }

        private static void AddCompilerOptionFiles(StringBuilder manifest, SortedSet<string> contentPaths, string name, string[] paths, string projectRoot)
        {
            foreach (string path in paths ?? new string[0])
            {
                if (string.IsNullOrWhiteSpace(path)) continue;
                string resolved = ResolveCompilerPath(path, projectRoot);
                AppendIdentity(manifest, name, resolved);
                contentPaths.Add(resolved);
            }
        }

        private static string ResolveCompilerPath(string path, string projectRoot)
        {
            string normalized = NormalizeCompilerPath(path);
            // A Windows compiler path may be returned by a host running on
            // another OS in unit tests. Keep its identity without pretending it
            // is a local path.
            if (Path.DirectorySeparatorChar != '\\' && normalized.Length >= 3 && char.IsLetter(normalized[0]) && normalized[1] == ':' && normalized[2] == '/')
                return normalized;
            if (Path.IsPathRooted(normalized)) return Path.GetFullPath(normalized);
            return Path.GetFullPath(Path.Combine(projectRoot, normalized));
        }

        private static string NormalizeCompilerPath(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return "";
            return path.Replace('\\', '/');
        }

        private static void AddExistingInput(SortedSet<string> paths, string path)
        {
            if (File.Exists(path)) paths.Add(Path.GetFullPath(path));
        }

        private static void AppendIdentity(StringBuilder manifest, string name, object value)
        {
            manifest.Append(name ?? "").Append('\0').Append(value?.ToString() ?? "").Append('\n');
        }
    }
}
