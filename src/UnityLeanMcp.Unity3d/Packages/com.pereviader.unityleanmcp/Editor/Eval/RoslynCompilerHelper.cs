using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Threading;

namespace UnityLeanMcp
{
    public readonly struct RoslynSupportStatus : IEquatable<RoslynSupportStatus>
    {
        public bool IsSupported { get; }
        public string UnsupportedReason { get; }

        public RoslynSupportStatus(bool isSupported, string unsupportedReason)
        {
            IsSupported = isSupported;
            UnsupportedReason = unsupportedReason;
        }

        public bool Equals(RoslynSupportStatus other)
        {
            return IsSupported == other.IsSupported
                && string.Equals(UnsupportedReason, other.UnsupportedReason, StringComparison.Ordinal);
        }

        public override bool Equals(object obj)
        {
            return obj is RoslynSupportStatus other && Equals(other);
        }

        public override int GetHashCode()
        {
            unchecked
            {
                int hash = 17;
                hash = (hash * 31) + IsSupported.GetHashCode();
                hash = (hash * 31) + (UnsupportedReason != null ? StringComparer.Ordinal.GetHashCode(UnsupportedReason) : 0);
                return hash;
            }
        }

        public static bool operator ==(RoslynSupportStatus left, RoslynSupportStatus right) => left.Equals(right);
        public static bool operator !=(RoslynSupportStatus left, RoslynSupportStatus right) => !left.Equals(right);
    }

    internal static class RoslynCompilerHelper
    {
        private const string BaseAssemblyName = "__UnityLeanMcpEval";

        private static readonly object s_CompilationCacheLock = new object();
        private static Array s_CachedMetadataReferences;
        private static HashSet<string> s_CachedMetadataReferencePaths;
        private static object s_CachedBaseCompilation;
        private static int s_CachedCompilationEpoch;
        private static long s_CachedInvalidationVersion = -1;
        private static long s_CacheInvalidationVersion;

        [ThreadStatic]
        private static int s_CompileDepth;

        internal static bool IsCompilingOnCurrentThread => s_CompileDepth > 0;

        internal static int CachedMetadataReferenceCount => RoslynReflectionHost.CachedMetadataReferenceCount;
        internal static bool HasCachedBaseCompilation
        {
            get
            {
                lock (s_CompilationCacheLock)
                {
                    return s_CachedBaseCompilation != null;
                }
            }
        }

        internal static Array CachedMetadataReferences
        {
            get
            {
                lock (s_CompilationCacheLock)
                {
                    return s_CachedMetadataReferences;
                }
            }
        }

        internal static void InvalidateCompilationCache()
        {
            Interlocked.Increment(ref s_CacheInvalidationVersion);
            lock (s_CompilationCacheLock)
            {
                s_CachedMetadataReferences = null;
                s_CachedMetadataReferencePaths = null;
                s_CachedBaseCompilation = null;
                s_CachedInvalidationVersion = -1;
            }
        }

        internal static void OnAssemblyLoadedFromDisk(string fullPath)
        {
            if (string.IsNullOrEmpty(fullPath))
            {
                return;
            }

            lock (s_CompilationCacheLock)
            {
                if (s_CachedMetadataReferencePaths != null &&
                    s_CachedMetadataReferencePaths.Contains(fullPath))
                {
                    return;
                }

                Interlocked.Increment(ref s_CacheInvalidationVersion);
                s_CachedMetadataReferences = null;
                s_CachedMetadataReferencePaths = null;
                s_CachedBaseCompilation = null;
                s_CachedInvalidationVersion = -1;
            }
        }

        public static RoslynSupportStatus GetSupportStatus() => RoslynReflectionHost.GetSupportStatus();
        public static bool IsSupported => GetSupportStatus().IsSupported;
        public static string UnsupportedReason => GetSupportStatus().UnsupportedReason ?? "";

        internal static void EnsureInitialized() => RoslynReflectionHost.EnsureInitialized();
        internal static void ResetState() => RoslynReflectionHost.ResetState();
        internal static string[] GetCandidateDirectories(string dataPath) => RoslynReflectionHost.GetCandidateDirectories(dataPath);
        internal static object GetOrCreateMetadataReference(string fullPath, Func<string, object> factory, bool verifyFileExists = true) =>
            RoslynReflectionHost.GetOrCreateMetadataReference(fullPath, factory, verifyFileExists);

        public static bool ExtractUsingDirectives(string sourceCode, out List<string> usings, out string methodBody) =>
            RoslynSyntaxInspector.ExtractUsingDirectives(sourceCode, out usings, out methodBody);

        public static bool HasTopLevelValueReturn(string sourceCode, bool alreadyCleaned = false) =>
            RoslynSyntaxInspector.HasTopLevelValueReturn(sourceCode, alreadyCleaned);

        public static bool CompileAndEmit(string sourceCode, out byte[] assemblyBytes, out List<string> errors)
        {
            assemblyBytes = null;
            errors = new List<string>();

            if (!IsSupported)
            {
                errors.Add(UnsupportedReason);
                return false;
            }

            s_CompileDepth++;
            try
            {
                object syntaxTree = RoslynSyntaxInspector.ParseSyntaxTree(sourceCode);
                if (syntaxTree == null)
                {
                    errors.Add("Failed to parse syntax tree.");
                    return false;
                }

                var syntaxTreeArray = Array.CreateInstance(RoslynReflectionHost.SyntaxTreeBaseType, 1);
                syntaxTreeArray.SetValue(syntaxTree, 0);

                object baseCompilation = GetOrCreateBaseCompilation();
                var compilation = RoslynReflectionHost.AddSyntaxTreesMethod.Invoke(
                    baseCompilation,
                    new object[] { syntaxTreeArray });

                using (var ms = new MemoryStream())
                {
                    MethodInfo emitMethod = RoslynReflectionHost.EmitMethod;
                    object[] emitTemplate = RoslynReflectionHost.EmitDefaultArgsTemplate
                        ?? RoslynReflectionHost.BuildDefaultArgumentTemplate(emitMethod);
                    object emitResult = emitMethod.Invoke(
                        compilation,
                        RoslynReflectionHost.CreateInvocationArguments(emitTemplate, ms));

                    PropertyInfo successProp = RoslynReflectionHost.EmitResultSuccessProperty
                        ?? emitResult.GetType().GetProperty("Success");
                    if (!(bool)successProp.GetValue(emitResult))
                    {
                        PropertyInfo diagsProp = RoslynReflectionHost.EmitResultDiagnosticsProperty
                            ?? emitResult.GetType().GetProperty("Diagnostics");
                        var diags = (System.Collections.IEnumerable)diagsProp.GetValue(emitResult);
                        foreach (var d in diags)
                        {
                            if (d != null)
                            {
                                errors.Add(d.ToString());
                            }
                        }
                        return false;
                    }

                    ms.Seek(0, SeekOrigin.Begin);
                    assemblyBytes = ms.ToArray();
                    return true;
                }
            }
            catch (Exception ex)
            {
                errors.Add("Roslyn compilation error: " + ex.Message);
                return false;
            }
            finally
            {
                s_CompileDepth--;
            }
        }

        private static object GetOrCreateBaseCompilation()
        {
            HashSet<string> builtPaths = null;
            return GetOrCreateBaseCompilation(
                () => BuildMetadataReferenceArray(out builtPaths),
                CreateBaseCompilation,
                () => builtPaths);
        }

        internal static object GetOrCreateBaseCompilation(
            Func<Array> buildReferences,
            Func<Array, object> createBaseCompilation,
            Func<HashSet<string>> getReferencePaths = null)
        {
            int currentEpoch = UnityLeanMcpCompilationTracker.CurrentCompilationEpoch;
            long currentVersion = Interlocked.Read(ref s_CacheInvalidationVersion);

            lock (s_CompilationCacheLock)
            {
                if (s_CachedBaseCompilation != null &&
                    s_CachedMetadataReferences != null &&
                    s_CachedCompilationEpoch == currentEpoch &&
                    s_CachedInvalidationVersion == currentVersion)
                {
                    return s_CachedBaseCompilation;
                }
            }

            Array references = buildReferences();
            object baseCompilation = createBaseCompilation(references);
            HashSet<string> referencePaths = getReferencePaths != null ? getReferencePaths() : null;

            if (references != null && baseCompilation != null)
            {
                lock (s_CompilationCacheLock)
                {
                    if (Interlocked.Read(ref s_CacheInvalidationVersion) == currentVersion &&
                        UnityLeanMcpCompilationTracker.CurrentCompilationEpoch == currentEpoch)
                    {
                        s_CachedMetadataReferences = references;
                        s_CachedMetadataReferencePaths = referencePaths;
                        s_CachedBaseCompilation = baseCompilation;
                        s_CachedCompilationEpoch = currentEpoch;
                        s_CachedInvalidationVersion = currentVersion;
                    }
                }
            }

            return baseCompilation;
        }

        private static object CreateBaseCompilation(Array metadataReferenceArray)
        {
            Array emptySyntaxTrees = Array.CreateInstance(RoslynReflectionHost.SyntaxTreeBaseType, 0);
            return RoslynReflectionHost.CreateCompilationMethod.Invoke(
                null,
                new object[] { BaseAssemblyName, emptySyntaxTrees, metadataReferenceArray, RoslynReflectionHost.CompilationOptions });
        }

        internal static List<string> NormalizeAndDeduplicateReferencePaths(
            IEnumerable<string> rawPaths,
            string runtimeDir,
            string projectRoot,
            out HashSet<string> addedPaths)
        {
            var result = new List<string>();
            addedPaths = new HashSet<string>(RealPathResolver.PathComparer);
            var addedAssemblyNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (string path in rawPaths)
            {
                if (string.IsNullOrEmpty(path)) continue;

                string fullPath;
                try
                {
                    fullPath = Path.IsPathRooted(path)
                        ? Path.GetFullPath(path)
                        : Path.GetFullPath(Path.Combine(projectRoot ?? "", path));
                }
                catch
                {
                    continue;
                }

                if (!string.IsNullOrEmpty(runtimeDir))
                {
                    string fileName = Path.GetFileName(fullPath);
                    if (!string.IsNullOrEmpty(fileName))
                    {
                        string runtimeCandidate = Path.Combine(runtimeDir, fileName);
                        if (File.Exists(runtimeCandidate))
                        {
                            fullPath = runtimeCandidate;
                        }
                    }
                }

                if (!File.Exists(fullPath)) continue;

                string simpleName = Path.GetFileNameWithoutExtension(fullPath);
                if (string.IsNullOrEmpty(simpleName) || !addedAssemblyNames.Add(simpleName)) continue;
                if (!addedPaths.Add(fullPath)) continue;

                result.Add(fullPath);
            }

            return result;
        }

        private static Array BuildMetadataReferenceArray(out HashSet<string> addedPaths)
        {
            var candidatePaths = new List<string>();

            foreach (var asm in UnityRuntimeCompat.GetLoadedAssemblies())
            {
                if (asm == null || asm.IsDynamic) continue;
                try
                {
                    string location = UnityRuntimeCompat.GetLoadedAssemblyPath(asm);
                    if (!string.IsNullOrEmpty(location))
                    {
                        candidatePaths.Add(location);
                    }
                }
                catch { }
            }

            try
            {
                var projects = UnityRuntimeCompat.GetCompiledProjects();
                if (projects != null)
                {
                    foreach (var project in projects)
                    {
                        if (project == null) continue;
                        if (!string.IsNullOrEmpty(project.OutputPath))
                        {
                            candidatePaths.Add(project.OutputPath);
                        }
                        if (project.ReferencePaths != null)
                        {
                            foreach (var r in project.ReferencePaths)
                            {
                                if (!string.IsNullOrEmpty(r))
                                {
                                    candidatePaths.Add(r);
                                }
                            }
                        }
                    }
                }
            }
            catch { }

            try
            {
                var pluginPaths = UnityEditor.Compilation.CompilationPipeline.GetPrecompiledAssemblyPaths(
                    UnityEditor.Compilation.CompilationPipeline.PrecompiledAssemblySources.UserAssembly);
                if (pluginPaths != null)
                {
                    foreach (var p in pluginPaths)
                    {
                        if (!string.IsNullOrEmpty(p))
                        {
                            candidatePaths.Add(p);
                        }
                    }
                }
            }
            catch { }

            string runtimeDir = UnityRuntimeCompat.IsCoreClrRuntime
                ? System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory()
                : null;

            List<string> deduplicatedPaths = NormalizeAndDeduplicateReferencePaths(
                candidatePaths,
                runtimeDir,
                UnityLeanMcpPaths.ProjectRoot,
                out addedPaths);

            var refList = new List<object>(deduplicatedPaths.Count);
            foreach (string fullPath in deduplicatedPaths)
            {
                try
                {
                    object mref = GetOrCreateMetadataReference(
                        fullPath,
                        p => RoslynReflectionHost.InvokeCreateFromFile(
                            RoslynReflectionHost.CreateFromFileMethod,
                            RoslynReflectionHost.CreateFromFileDefaultArgsTemplate,
                            p),
                        verifyFileExists: false);
                    if (mref != null)
                    {
                        refList.Add(mref);
                    }
                }
                catch { }
            }

            var refArray = Array.CreateInstance(RoslynReflectionHost.MetadataReferenceType, refList.Count);
            for (int i = 0; i < refList.Count; i++)
            {
                refArray.SetValue(refList[i], i);
            }
            return refArray;
        }
    }
}
