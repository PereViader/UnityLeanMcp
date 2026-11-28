using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;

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
        internal static int CachedMetadataReferenceCount => RoslynReflectionHost.CachedMetadataReferenceCount;

        public static RoslynSupportStatus GetSupportStatus() => RoslynReflectionHost.GetSupportStatus();
        public static bool IsSupported => GetSupportStatus().IsSupported;
        public static string UnsupportedReason => GetSupportStatus().UnsupportedReason ?? "";

        internal static void EnsureInitialized() => RoslynReflectionHost.EnsureInitialized();
        internal static void ResetState() => RoslynReflectionHost.ResetState();
        internal static string[] GetCandidateDirectories(string dataPath) => RoslynReflectionHost.GetCandidateDirectories(dataPath);
        internal static object GetOrCreateMetadataReference(string fullPath, Func<string, object> factory) =>
            RoslynReflectionHost.GetOrCreateMetadataReference(fullPath, factory);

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

            try
            {
                object syntaxTree = RoslynSyntaxInspector.ParseSyntaxTree(sourceCode);
                if (syntaxTree == null)
                {
                    errors.Add("Failed to parse syntax tree.");
                    return false;
                }

                var syntaxTreeArray = Array.CreateInstance(
                    RoslynReflectionHost.CodeAnalysisAssembly.GetType("Microsoft.CodeAnalysis.SyntaxTree"), 1);
                syntaxTreeArray.SetValue(syntaxTree, 0);

                Array metadataReferenceArray = BuildMetadataReferenceArray();
                string assemblyName = "__UnityLeanMcpEval_" + Guid.NewGuid().ToString("N");
                var compilation = RoslynReflectionHost.CreateCompilationMethod.Invoke(
                    null,
                    new object[] { assemblyName, syntaxTreeArray, metadataReferenceArray, RoslynReflectionHost.CompilationOptions });

                using (var ms = new MemoryStream())
                {
                    MethodInfo emitMethod = RoslynReflectionHost.EmitMethod;
                    object emitResult;
                    if (emitMethod.GetParameters().Length == 1)
                    {
                        emitResult = emitMethod.Invoke(compilation, new object[] { ms });
                    }
                    else
                    {
                        var emitPars = emitMethod.GetParameters();
                        var emitArgs = new object[emitPars.Length];
                        emitArgs[0] = ms;
                        for (int i = 1; i < emitPars.Length; i++)
                        {
                            emitArgs[i] = emitPars[i].DefaultValue != DBNull.Value ? emitPars[i].DefaultValue : null;
                        }
                        emitResult = emitMethod.Invoke(compilation, emitArgs);
                    }

                    var successProp = emitResult.GetType().GetProperty("Success");
                    if (!(bool)successProp.GetValue(emitResult))
                    {
                        var diagsProp = emitResult.GetType().GetProperty("Diagnostics");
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
        }

        private static Array BuildMetadataReferenceArray()
        {
            var refList = new List<object>();
            var addedPaths = new HashSet<string>(RealPathResolver.PathComparer);

            void AddPath(string path)
            {
                if (string.IsNullOrEmpty(path)) return;
                string fullPath = Path.IsPathRooted(path) ? path : Path.GetFullPath(path);
                if (!File.Exists(fullPath) || !addedPaths.Add(fullPath)) return;

                try
                {
                    object mref = GetOrCreateMetadataReference(
                        fullPath,
                        p => RoslynReflectionHost.InvokeCreateFromFile(RoslynReflectionHost.CreateFromFileMethod, p));
                    if (mref != null)
                    {
                        refList.Add(mref);
                    }
                }
                catch { }
            }

            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (asm.IsDynamic) continue;
                try { AddPath(asm.Location); } catch { }
            }

            try
            {
                var editorAssemblies = UnityEditor.Compilation.CompilationPipeline.GetAssemblies();
                if (editorAssemblies != null)
                {
                    foreach (var asm in editorAssemblies)
                    {
                        AddPath(asm.outputPath);
                        if (asm.compiledAssemblyReferences != null)
                        {
                            foreach (var r in asm.compiledAssemblyReferences)
                            {
                                AddPath(r);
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
                        AddPath(p);
                    }
                }
            }
            catch { }

            var refArray = Array.CreateInstance(RoslynReflectionHost.MetadataReferenceType, refList.Count);
            for (int i = 0; i < refList.Count; i++)
            {
                refArray.SetValue(refList[i], i);
            }
            return refArray;
        }
    }
}
