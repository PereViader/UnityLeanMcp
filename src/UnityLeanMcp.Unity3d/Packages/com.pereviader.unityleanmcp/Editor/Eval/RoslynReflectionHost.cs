using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Threading;
using UnityEditor;

namespace UnityLeanMcp
{
    internal static class RoslynReflectionHost
    {
        internal sealed class InitializationState
        {
            public bool IsSupported;
            public string UnsupportedReason = "";

            public Assembly CodeAnalysisAssembly;
            public Assembly CSharpAssembly;
            public string RoslynDirectory;

            public MethodInfo ParseTextMethod;
            public MethodInfo CreateFromFileMethod;
            public MethodInfo CreateCompilationMethod;
            public MethodInfo AddSyntaxTreesMethod;
            public MethodInfo EmitMethod;
            public MethodInfo GetRootMethod;
            public MethodInfo DescendantNodesMethod;

            public Type CompilationType;
            public Type CompilationOptionsType;
            public Type SyntaxTreeType;
            public Type SyntaxTreeBaseType;
            public Type MetadataReferenceType;
            public object CompilationOptions;
        }

        private sealed class CachedMetadataReference
        {
            public readonly long LastWriteTicks;
            public readonly object Reference;

            public CachedMetadataReference(long lastWriteTicks, object reference)
            {
                LastWriteTicks = lastWriteTicks;
                Reference = reference;
            }
        }

        private static readonly ConcurrentDictionary<string, CachedMetadataReference> s_MetadataReferenceCache =
            new ConcurrentDictionary<string, CachedMetadataReference>(RealPathResolver.PathComparer);

        private static readonly object s_Lock = new object();
        private static bool s_Initialized;
        private static bool s_IsSupported;
        private static string s_UnsupportedReason = "";

        internal static int CachedMetadataReferenceCount => s_MetadataReferenceCache.Count;

        internal static Assembly CodeAnalysisAssembly { get; private set; }
        internal static string RoslynDirectory { get; private set; }
        internal static MethodInfo ParseTextMethod { get; private set; }
        internal static MethodInfo CreateFromFileMethod { get; private set; }
        internal static MethodInfo CreateCompilationMethod { get; private set; }
        internal static MethodInfo AddSyntaxTreesMethod { get; private set; }
        internal static MethodInfo EmitMethod { get; private set; }
        internal static MethodInfo GetRootMethod { get; private set; }
        internal static MethodInfo DescendantNodesMethod { get; private set; }
        internal static Type CompilationType { get; private set; }
        internal static Type SyntaxTreeType { get; private set; }
        internal static Type SyntaxTreeBaseType { get; private set; }
        internal static Type MetadataReferenceType { get; private set; }
        internal static object CompilationOptions { get; private set; }

        public static RoslynSupportStatus GetSupportStatus()
        {
            EnsureInitialized();
            lock (s_Lock)
            {
                return new RoslynSupportStatus(s_IsSupported, s_UnsupportedReason);
            }
        }

        internal static void EnsureInitialized()
        {
            if (Volatile.Read(ref s_Initialized)) return;

            lock (s_Lock)
            {
                if (Volatile.Read(ref s_Initialized)) return;

                InitializationState state = TryInitialize();
                if (!state.IsSupported)
                {
                    s_IsSupported = false;
                    s_UnsupportedReason = state.UnsupportedReason;
                    return;
                }

                CodeAnalysisAssembly = state.CodeAnalysisAssembly;
                RoslynDirectory = state.RoslynDirectory;
                ParseTextMethod = state.ParseTextMethod;
                CreateFromFileMethod = state.CreateFromFileMethod;
                CreateCompilationMethod = state.CreateCompilationMethod;
                AddSyntaxTreesMethod = state.AddSyntaxTreesMethod;
                EmitMethod = state.EmitMethod;
                GetRootMethod = state.GetRootMethod;
                DescendantNodesMethod = state.DescendantNodesMethod;
                CompilationType = state.CompilationType;
                SyntaxTreeType = state.SyntaxTreeType;
                SyntaxTreeBaseType = state.SyntaxTreeBaseType;
                MetadataReferenceType = state.MetadataReferenceType;
                CompilationOptions = state.CompilationOptions;
                s_IsSupported = true;
                s_UnsupportedReason = "";

#pragma warning disable CS8622
                AppDomain.CurrentDomain.AssemblyResolve -= OnAssemblyResolve;
                AppDomain.CurrentDomain.AssemblyResolve += OnAssemblyResolve;
                AppDomain.CurrentDomain.AssemblyLoad -= OnAssemblyLoad;
                AppDomain.CurrentDomain.AssemblyLoad += OnAssemblyLoad;
#pragma warning restore CS8622

                Volatile.Write(ref s_Initialized, true);
            }
        }

        internal static void ResetState()
        {
            lock (s_Lock)
            {
#pragma warning disable CS8622
                AppDomain.CurrentDomain.AssemblyResolve -= OnAssemblyResolve;
                AppDomain.CurrentDomain.AssemblyLoad -= OnAssemblyLoad;
#pragma warning restore CS8622
                s_MetadataReferenceCache.Clear();
                RoslynCompilerHelper.InvalidateCompilationCache();
                s_Initialized = false;
                s_IsSupported = false;
                s_UnsupportedReason = "";
                CodeAnalysisAssembly = null;
                RoslynDirectory = null;
                ParseTextMethod = null;
                CreateFromFileMethod = null;
                CreateCompilationMethod = null;
                AddSyntaxTreesMethod = null;
                EmitMethod = null;
                GetRootMethod = null;
                DescendantNodesMethod = null;
                CompilationType = null;
                SyntaxTreeType = null;
                SyntaxTreeBaseType = null;
                MetadataReferenceType = null;
                CompilationOptions = null;
            }
        }

        internal static string[] GetCandidateDirectories(string dataPath)
        {
            if (string.IsNullOrEmpty(dataPath))
            {
                return Array.Empty<string>();
            }

            return new[]
            {
                Path.Combine(dataPath, "MonoBleedingEdge", "lib", "mono", "msbuild", "Current", "bin", "Roslyn"),
                Path.Combine(dataPath, "DotNetSdkRoslyn"),
                Path.Combine(dataPath, "Tools", "Roslyn"),
                Path.Combine(dataPath, "MonoBleedingEdge", "lib", "mono", "4.5"),
                Path.Combine(dataPath, "Frameworks", "MonoBleedingEdge", "lib", "mono", "msbuild", "Current", "bin", "Roslyn"),
                Path.Combine(dataPath, "Resources", "Scripting", "MonoBleedingEdge", "lib", "mono", "msbuild", "Current", "bin", "Roslyn"),
                Path.Combine(dataPath, "Resources", "Scripting", "DotNetSdkRoslyn"),
                Path.Combine(dataPath, "Resources", "Scripting", "Tools", "Roslyn"),
                Path.Combine(dataPath, "Resources", "Scripting", "MonoBleedingEdge", "lib", "mono", "4.5"),
                Path.Combine(dataPath, "Resources", "Scripting", "Frameworks", "MonoBleedingEdge", "lib", "mono", "msbuild", "Current", "bin", "Roslyn")
            };
        }

        internal static object InvokeCreateFromFile(MethodInfo method, string path)
        {
            var pars = method.GetParameters();
            if (pars.Length == 1)
            {
                return method.Invoke(null, new object[] { path });
            }

            var args = new object[pars.Length];
            args[0] = path;
            for (int i = 1; i < pars.Length; i++)
            {
                if (pars[i].DefaultValue != DBNull.Value && pars[i].DefaultValue != null)
                {
                    args[i] = pars[i].DefaultValue;
                }
                else if (pars[i].ParameterType.IsValueType)
                {
                    args[i] = Activator.CreateInstance(pars[i].ParameterType);
                }
                else
                {
                    args[i] = null;
                }
            }

            return method.Invoke(null, args);
        }

        internal static object GetOrCreateMetadataReference(string fullPath, Func<string, object> factory, bool verifyFileExists = true)
        {
            if (string.IsNullOrEmpty(fullPath))
            {
                return null;
            }

            if (verifyFileExists && !File.Exists(fullPath))
            {
                return null;
            }

            long lastWriteTicks = File.GetLastWriteTimeUtc(fullPath).Ticks;
            if (s_MetadataReferenceCache.TryGetValue(fullPath, out var cached) &&
                cached.LastWriteTicks == lastWriteTicks &&
                cached.Reference != null)
            {
                return cached.Reference;
            }

            object created = factory(fullPath);
            if (created != null)
            {
                s_MetadataReferenceCache[fullPath] = new CachedMetadataReference(lastWriteTicks, created);
            }

            return created;
        }

        private static InitializationState TryInitialize()
        {
            var state = new InitializationState();

            try
            {
                string dataPath = EditorApplication.applicationContentsPath;
                if (string.IsNullOrEmpty(dataPath) || !Directory.Exists(dataPath))
                {
                    state.UnsupportedReason = "EditorApplication.applicationContentsPath is invalid or does not exist.";
                    return state;
                }

                string roslynDir = null;
                foreach (var dir in GetCandidateDirectories(dataPath))
                {
                    if (Directory.Exists(dir) && File.Exists(Path.Combine(dir, "Microsoft.CodeAnalysis.CSharp.dll")))
                    {
                        try
                        {
                            var testAsm = Assembly.LoadFrom(Path.Combine(dir, "Microsoft.CodeAnalysis.CSharp.dll"));
                            if (testAsm != null)
                            {
                                roslynDir = dir;
                                break;
                            }
                        }
                        catch { }
                    }
                }

                if (roslynDir == null)
                {
                    state.UnsupportedReason = "Roslyn compiler assemblies (Microsoft.CodeAnalysis.CSharp.dll) could not be found or loaded in the Unity Editor installation.";
                    return state;
                }

                state.RoslynDirectory = NormalizeDirectoryPrefix(roslynDir);

                LoadOptionalDependency(roslynDir, "System.Collections.Immutable.dll");
                LoadOptionalDependency(roslynDir, "System.Reflection.Metadata.dll");

                state.CodeAnalysisAssembly = Assembly.LoadFrom(Path.Combine(roslynDir, "Microsoft.CodeAnalysis.dll"));
                state.CSharpAssembly = Assembly.LoadFrom(Path.Combine(roslynDir, "Microsoft.CodeAnalysis.CSharp.dll"));

                if (state.CodeAnalysisAssembly == null || state.CSharpAssembly == null)
                {
                    state.UnsupportedReason = "Failed to load Microsoft.CodeAnalysis or Microsoft.CodeAnalysis.CSharp assemblies.";
                    return state;
                }

                state.SyntaxTreeType = state.CSharpAssembly.GetType("Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree");
                state.SyntaxTreeBaseType = state.CodeAnalysisAssembly.GetType("Microsoft.CodeAnalysis.SyntaxTree");
                state.CompilationType = state.CSharpAssembly.GetType("Microsoft.CodeAnalysis.CSharp.CSharpCompilation");
                state.CompilationOptionsType = state.CSharpAssembly.GetType("Microsoft.CodeAnalysis.CSharp.CSharpCompilationOptions");
                state.MetadataReferenceType = state.CodeAnalysisAssembly.GetType("Microsoft.CodeAnalysis.MetadataReference");
                var outputKindEnum = state.CodeAnalysisAssembly.GetType("Microsoft.CodeAnalysis.OutputKind");

                if (state.SyntaxTreeType == null || state.SyntaxTreeBaseType == null || state.CompilationType == null || state.CompilationOptionsType == null || state.MetadataReferenceType == null || outputKindEnum == null)
                {
                    state.UnsupportedReason = "Failed to resolve required Roslyn reflection types.";
                    return state;
                }

                state.ParseTextMethod = FindParseTextMethod(state.SyntaxTreeType);
                state.CreateFromFileMethod = FindCreateFromFileMethod(state.MetadataReferenceType);
                state.CompilationOptions = CreateCompilationOptions(state.CompilationOptionsType, outputKindEnum);
                state.CreateCompilationMethod = FindCreateCompilationMethod(state.CompilationType, state.CompilationOptionsType);
                state.AddSyntaxTreesMethod = FindAddSyntaxTreesMethod(state.CompilationType, state.SyntaxTreeBaseType);
                state.EmitMethod = FindEmitMethod(state.CompilationType);

                if (state.ParseTextMethod == null || state.CreateFromFileMethod == null || state.CompilationOptions == null || state.CreateCompilationMethod == null || state.AddSyntaxTreesMethod == null || state.EmitMethod == null)
                {
                    state.UnsupportedReason = "Could not bind all required Roslyn methods.";
                    return state;
                }

                state.GetRootMethod = state.SyntaxTreeType.GetMethod("GetRoot", new Type[] { typeof(CancellationToken) }) ?? state.SyntaxTreeType.GetMethod("GetRoot", Type.EmptyTypes);
                Type syntaxNodeType = state.CodeAnalysisAssembly.GetType("Microsoft.CodeAnalysis.SyntaxNode");
                if (syntaxNodeType != null)
                {
                    state.DescendantNodesMethod = syntaxNodeType.GetMethod("DescendantNodes", new Type[] { typeof(Func<,>).MakeGenericType(syntaxNodeType, typeof(bool)), typeof(bool) }) ?? syntaxNodeType.GetMethod("DescendantNodes", Type.EmptyTypes);
                }

                try
                {
                    string testPath = typeof(object).Assembly.Location;
                    if (!string.IsNullOrEmpty(testPath) && File.Exists(testPath))
                    {
                        var testRef = InvokeCreateFromFile(state.CreateFromFileMethod, testPath);
                        if (testRef == null)
                        {
                            state.UnsupportedReason = "MetadataReference.CreateFromFile returned null.";
                            return state;
                        }
                    }
                }
                catch (Exception ex)
                {
                    state.UnsupportedReason = "MetadataReference.CreateFromFile failed: " + ex.Message;
                    return state;
                }

                state.IsSupported = true;
                return state;
            }
            catch (Exception ex)
            {
                state.UnsupportedReason = "Exception initializing Roslyn compiler: " + ex.Message;
                return state;
            }
        }

        private static void LoadOptionalDependency(string dir, string fileName)
        {
            string path = Path.Combine(dir, fileName);
            if (File.Exists(path))
            {
                try { Assembly.LoadFrom(path); } catch { }
            }
        }

        private static MethodInfo FindParseTextMethod(Type syntaxTreeType)
        {
            foreach (var m in syntaxTreeType.GetMethods(BindingFlags.Public | BindingFlags.Static))
            {
                if (m.Name == "ParseText" && m.GetParameters().Length >= 1 && m.GetParameters()[0].ParameterType == typeof(string))
                {
                    return m;
                }
            }

            return null;
        }

        private static MethodInfo FindCreateFromFileMethod(Type metadataReferenceType)
        {
            MethodInfo best = null;
            foreach (var m in metadataReferenceType.GetMethods(BindingFlags.Public | BindingFlags.Static))
            {
                if (m.Name == "CreateFromFile" && m.GetParameters().Length >= 1 && m.GetParameters()[0].ParameterType == typeof(string))
                {
                    if (best == null || m.GetParameters().Length < best.GetParameters().Length)
                    {
                        best = m;
                    }
                }
            }

            return best;
        }

        private static object CreateCompilationOptions(Type compilationOptionsType, Type outputKindEnum)
        {
            object outputKindDynamicallyLinkedLibrary = Enum.Parse(outputKindEnum, "DynamicallyLinkedLibrary");
            foreach (var ctor in compilationOptionsType.GetConstructors())
            {
                var pars = ctor.GetParameters();
                if (pars.Length >= 1 && pars[0].ParameterType == outputKindEnum)
                {
                    var args = new object[pars.Length];
                    args[0] = outputKindDynamicallyLinkedLibrary;
                    for (int i = 1; i < pars.Length; i++)
                    {
                        args[i] = pars[i].DefaultValue != DBNull.Value ? pars[i].DefaultValue : null;
                    }

                    try
                    {
                        return ctor.Invoke(args);
                    }
                    catch { }
                }
            }

            return null;
        }

        private static MethodInfo FindCreateCompilationMethod(Type compilationType, Type compilationOptionsType)
        {
            foreach (var m in compilationType.GetMethods(BindingFlags.Public | BindingFlags.Static))
            {
                if (m.Name == "Create" && m.GetParameters().Length == 4)
                {
                    var p = m.GetParameters();
                    if (p[0].ParameterType == typeof(string) && p[3].ParameterType == compilationOptionsType)
                    {
                        return m;
                    }
                }
            }

            return null;
        }

        private static MethodInfo FindAddSyntaxTreesMethod(Type compilationType, Type syntaxTreeBaseType)
        {
            Type syntaxTreeArrayType = syntaxTreeBaseType.MakeArrayType();
            Type syntaxTreeEnumerableType = typeof(IEnumerable<>).MakeGenericType(syntaxTreeBaseType);

            MethodInfo fallback = null;
            foreach (var m in compilationType.GetMethods(BindingFlags.Public | BindingFlags.Instance))
            {
                if (m.Name != "AddSyntaxTrees") continue;
                var pars = m.GetParameters();
                if (pars.Length != 1) continue;

                Type paramType = pars[0].ParameterType;
                if (paramType == syntaxTreeArrayType)
                {
                    if (m.DeclaringType == compilationType)
                    {
                        return m;
                    }
                    fallback = m;
                }
                else if (paramType == syntaxTreeEnumerableType && fallback == null)
                {
                    fallback = m;
                }
            }

            return fallback;
        }

        private static MethodInfo FindEmitMethod(Type compilationType)
        {
            MethodInfo best = null;
            foreach (var m in compilationType.GetMethods(BindingFlags.Public | BindingFlags.Instance))
            {
                if (m.Name == "Emit" && m.GetParameters().Length >= 1 && m.GetParameters()[0].ParameterType == typeof(Stream))
                {
                    if (best == null || m.GetParameters().Length == 1)
                    {
                        best = m;
                        if (m.GetParameters().Length == 1) break;
                    }
                }
            }

            return best;
        }

#pragma warning disable CS8622
        private static void OnAssemblyLoad(object sender, AssemblyLoadEventArgs args)
#pragma warning restore CS8622
        {
            if (RoslynCompilerHelper.IsCompilingOnCurrentThread)
            {
                return;
            }

            if (TryGetInvalidatingAssemblyPath(args?.LoadedAssembly, RoslynDirectory, out string fullPath))
            {
                RoslynCompilerHelper.OnAssemblyLoadedFromDisk(fullPath);
            }
        }

        internal static bool ShouldInvalidateForLoadedAssembly(Assembly loadedAssembly) =>
            ShouldInvalidateForLoadedAssembly(loadedAssembly, RoslynDirectory);

        internal static bool ShouldInvalidateForLoadedAssembly(Assembly loadedAssembly, string roslynDirectoryPrefix) =>
            TryGetInvalidatingAssemblyPath(loadedAssembly, roslynDirectoryPrefix, out _);

        internal static bool TryGetInvalidatingAssemblyPath(Assembly loadedAssembly, string roslynDirectoryPrefix, out string fullPath)
        {
            fullPath = null;
            if (loadedAssembly == null || loadedAssembly.IsDynamic)
            {
                return false;
            }

            try
            {
                string location = loadedAssembly.Location;
                if (string.IsNullOrEmpty(location))
                {
                    return false;
                }

                string normalizedLocation = Path.GetFullPath(location);
                if (!string.IsNullOrEmpty(roslynDirectoryPrefix) &&
                    normalizedLocation.StartsWith(roslynDirectoryPrefix, RealPathResolver.PathComparison))
                {
                    return false;
                }

                fullPath = normalizedLocation;
                return true;
            }
            catch
            {
                return false;
            }
        }

        internal static string NormalizeDirectoryPrefix(string directory)
        {
            if (string.IsNullOrEmpty(directory))
            {
                return null;
            }

            return Path.GetFullPath(directory)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + Path.DirectorySeparatorChar;
        }

#pragma warning disable CS8622
        private static Assembly OnAssemblyResolve(object sender, ResolveEventArgs args)
#pragma warning restore CS8622
        {
            try
            {
                string simpleName = new AssemblyName(args.Name).Name;
                if (string.IsNullOrEmpty(simpleName)) return null;

                string scriptPath = Path.GetFullPath(Path.Combine(UnityLeanMcpPaths.ProjectRoot, "Library", "ScriptAssemblies", simpleName + ".dll"));
                if (File.Exists(scriptPath))
                {
                    return Assembly.LoadFrom(scriptPath);
                }

                string pluginPath = UnityEditor.Compilation.CompilationPipeline.GetPrecompiledAssemblyPathFromAssemblyName(simpleName);
                if (!string.IsNullOrEmpty(pluginPath) && File.Exists(pluginPath))
                {
                    return Assembly.LoadFrom(pluginPath);
                }
            }
            catch { }

            return null;
        }
    }
}
