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

            public object[] ParseTextDefaultArgsTemplate;
            public object[] CreateFromFileDefaultArgsTemplate;
            public object[] EmitDefaultArgsTemplate;
            public object[] GetRootInvokeArgs;
            public object[] DescendantNodesInvokeArgs;

            public PropertyInfo EmitResultSuccessProperty;
            public PropertyInfo EmitResultDiagnosticsProperty;
            public PropertyInfo SyntaxNodeSpanProperty;
            public PropertyInfo SyntaxNodeParentProperty;
            public PropertyInfo TextSpanStartProperty;
            public PropertyInfo TextSpanLengthProperty;
            public PropertyInfo ReturnStatementExpressionProperty;
            public PropertyInfo MethodDeclarationIdentifierProperty;

            public Type CompilationType;
            public Type CompilationOptionsType;
            public Type SyntaxTreeType;
            public Type SyntaxTreeBaseType;
            public Type MetadataReferenceType;
            public Type UsingDirectiveSyntaxType;
            public Type ReturnStatementSyntaxType;
            public Type MethodDeclarationSyntaxType;
            public Type SimpleLambdaExpressionSyntaxType;
            public Type ParenthesizedLambdaExpressionSyntaxType;
            public Type AnonymousMethodExpressionSyntaxType;
            public Type LocalFunctionStatementSyntaxType;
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
        internal static object[] ParseTextDefaultArgsTemplate { get; private set; }
        internal static object[] CreateFromFileDefaultArgsTemplate { get; private set; }
        internal static object[] EmitDefaultArgsTemplate { get; private set; }
        internal static object[] GetRootInvokeArgs { get; private set; }
        internal static object[] DescendantNodesInvokeArgs { get; private set; }
        internal static PropertyInfo EmitResultSuccessProperty { get; private set; }
        internal static PropertyInfo EmitResultDiagnosticsProperty { get; private set; }
        internal static PropertyInfo SyntaxNodeSpanProperty { get; private set; }
        internal static PropertyInfo SyntaxNodeParentProperty { get; private set; }
        internal static PropertyInfo TextSpanStartProperty { get; private set; }
        internal static PropertyInfo TextSpanLengthProperty { get; private set; }
        internal static PropertyInfo ReturnStatementExpressionProperty { get; private set; }
        internal static PropertyInfo MethodDeclarationIdentifierProperty { get; private set; }
        internal static Type CompilationType { get; private set; }
        internal static Type SyntaxTreeType { get; private set; }
        internal static Type SyntaxTreeBaseType { get; private set; }
        internal static Type MetadataReferenceType { get; private set; }
        internal static Type UsingDirectiveSyntaxType { get; private set; }
        internal static Type ReturnStatementSyntaxType { get; private set; }
        internal static Type MethodDeclarationSyntaxType { get; private set; }
        internal static Type SimpleLambdaExpressionSyntaxType { get; private set; }
        internal static Type ParenthesizedLambdaExpressionSyntaxType { get; private set; }
        internal static Type AnonymousMethodExpressionSyntaxType { get; private set; }
        internal static Type LocalFunctionStatementSyntaxType { get; private set; }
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
                ParseTextDefaultArgsTemplate = state.ParseTextDefaultArgsTemplate;
                CreateFromFileDefaultArgsTemplate = state.CreateFromFileDefaultArgsTemplate;
                EmitDefaultArgsTemplate = state.EmitDefaultArgsTemplate;
                GetRootInvokeArgs = state.GetRootInvokeArgs;
                DescendantNodesInvokeArgs = state.DescendantNodesInvokeArgs;
                EmitResultSuccessProperty = state.EmitResultSuccessProperty;
                EmitResultDiagnosticsProperty = state.EmitResultDiagnosticsProperty;
                SyntaxNodeSpanProperty = state.SyntaxNodeSpanProperty;
                SyntaxNodeParentProperty = state.SyntaxNodeParentProperty;
                TextSpanStartProperty = state.TextSpanStartProperty;
                TextSpanLengthProperty = state.TextSpanLengthProperty;
                ReturnStatementExpressionProperty = state.ReturnStatementExpressionProperty;
                MethodDeclarationIdentifierProperty = state.MethodDeclarationIdentifierProperty;
                CompilationType = state.CompilationType;
                SyntaxTreeType = state.SyntaxTreeType;
                SyntaxTreeBaseType = state.SyntaxTreeBaseType;
                MetadataReferenceType = state.MetadataReferenceType;
                UsingDirectiveSyntaxType = state.UsingDirectiveSyntaxType;
                ReturnStatementSyntaxType = state.ReturnStatementSyntaxType;
                MethodDeclarationSyntaxType = state.MethodDeclarationSyntaxType;
                SimpleLambdaExpressionSyntaxType = state.SimpleLambdaExpressionSyntaxType;
                ParenthesizedLambdaExpressionSyntaxType = state.ParenthesizedLambdaExpressionSyntaxType;
                AnonymousMethodExpressionSyntaxType = state.AnonymousMethodExpressionSyntaxType;
                LocalFunctionStatementSyntaxType = state.LocalFunctionStatementSyntaxType;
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
                ParseTextDefaultArgsTemplate = null;
                CreateFromFileDefaultArgsTemplate = null;
                EmitDefaultArgsTemplate = null;
                GetRootInvokeArgs = null;
                DescendantNodesInvokeArgs = null;
                EmitResultSuccessProperty = null;
                EmitResultDiagnosticsProperty = null;
                SyntaxNodeSpanProperty = null;
                SyntaxNodeParentProperty = null;
                TextSpanStartProperty = null;
                TextSpanLengthProperty = null;
                ReturnStatementExpressionProperty = null;
                MethodDeclarationIdentifierProperty = null;
                CompilationType = null;
                SyntaxTreeType = null;
                SyntaxTreeBaseType = null;
                MetadataReferenceType = null;
                UsingDirectiveSyntaxType = null;
                ReturnStatementSyntaxType = null;
                MethodDeclarationSyntaxType = null;
                SimpleLambdaExpressionSyntaxType = null;
                ParenthesizedLambdaExpressionSyntaxType = null;
                AnonymousMethodExpressionSyntaxType = null;
                LocalFunctionStatementSyntaxType = null;
                CompilationOptions = null;
            }
        }

        internal static string[] GetCandidateDirectories(string dataPath) =>
            GetCandidateDirectories(dataPath, UnityRuntimeCompat.IsCoreClrRuntime);

        internal static string[] GetCandidateDirectories(string dataPath, bool preferCoreClr)
        {
            if (string.IsNullOrEmpty(dataPath))
            {
                return Array.Empty<string>();
            }

            string scriptingRoot = Path.Combine(dataPath, "Resources", "Scripting");
            var candidates = new List<string>();

            var dotNetSdkDirs = DiscoverDotNetSdkRoslynDirectories(dataPath);
            var scriptingDotNetSdkDirs = DiscoverDotNetSdkRoslynDirectories(scriptingRoot);

            if (preferCoreClr)
            {
                candidates.AddRange(dotNetSdkDirs);
                candidates.AddRange(scriptingDotNetSdkDirs);
                candidates.Add(Path.Combine(dataPath, "DotNetSdkRoslyn"));
                candidates.Add(Path.Combine(scriptingRoot, "DotNetSdkRoslyn"));
                candidates.Add(Path.Combine(dataPath, "Tools", "Roslyn"));
                candidates.Add(Path.Combine(scriptingRoot, "Tools", "Roslyn"));
                candidates.Add(Path.Combine(dataPath, "MonoBleedingEdge", "lib", "mono", "msbuild", "Current", "bin", "Roslyn"));
                candidates.Add(Path.Combine(dataPath, "MonoBleedingEdge", "lib", "mono", "4.5"));
                candidates.Add(Path.Combine(dataPath, "Frameworks", "MonoBleedingEdge", "lib", "mono", "msbuild", "Current", "bin", "Roslyn"));
                candidates.Add(Path.Combine(scriptingRoot, "MonoBleedingEdge", "lib", "mono", "msbuild", "Current", "bin", "Roslyn"));
                candidates.Add(Path.Combine(scriptingRoot, "MonoBleedingEdge", "lib", "mono", "4.5"));
                candidates.Add(Path.Combine(scriptingRoot, "Frameworks", "MonoBleedingEdge", "lib", "mono", "msbuild", "Current", "bin", "Roslyn"));
            }
            else
            {
                candidates.Add(Path.Combine(dataPath, "MonoBleedingEdge", "lib", "mono", "msbuild", "Current", "bin", "Roslyn"));
                candidates.Add(Path.Combine(dataPath, "DotNetSdkRoslyn"));
                candidates.Add(Path.Combine(dataPath, "Tools", "Roslyn"));
                candidates.Add(Path.Combine(dataPath, "MonoBleedingEdge", "lib", "mono", "4.5"));
                candidates.Add(Path.Combine(dataPath, "Frameworks", "MonoBleedingEdge", "lib", "mono", "msbuild", "Current", "bin", "Roslyn"));
                candidates.Add(Path.Combine(scriptingRoot, "MonoBleedingEdge", "lib", "mono", "msbuild", "Current", "bin", "Roslyn"));
                candidates.Add(Path.Combine(scriptingRoot, "DotNetSdkRoslyn"));
                candidates.Add(Path.Combine(scriptingRoot, "Tools", "Roslyn"));
                candidates.Add(Path.Combine(scriptingRoot, "MonoBleedingEdge", "lib", "mono", "4.5"));
                candidates.Add(Path.Combine(scriptingRoot, "Frameworks", "MonoBleedingEdge", "lib", "mono", "msbuild", "Current", "bin", "Roslyn"));
                candidates.AddRange(dotNetSdkDirs);
                candidates.AddRange(scriptingDotNetSdkDirs);
            }

            return candidates.ToArray();
        }

        private static List<string> DiscoverDotNetSdkRoslynDirectories(string baseDir)
        {
            var results = new List<string>();
            if (string.IsNullOrEmpty(baseDir))
            {
                return results;
            }

            string sdkRoot = Path.Combine(baseDir, "DotNetSdk", "sdk");
            if (!Directory.Exists(sdkRoot))
            {
                return results;
            }

            try
            {
                string[] versionDirs = Directory.GetDirectories(sdkRoot);
                var parsed = new List<(Version ParsedVersion, string DirName, string RoslynDir)>(versionDirs.Length);
                foreach (string versionDir in versionDirs)
                {
                    string dirName = Path.GetFileName(versionDir);
                    if (string.IsNullOrEmpty(dirName))
                    {
                        continue;
                    }

                    int dashIndex = dirName.IndexOf('-');
                    string versionPrefix = dashIndex >= 0 ? dirName.Substring(0, dashIndex) : dirName;
                    Version.TryParse(versionPrefix, out Version version);
#pragma warning disable CS8620
                    parsed.Add((version, dirName, Path.Combine(versionDir, "Roslyn", "bincore")));
#pragma warning restore CS8620
                }

                parsed.Sort((a, b) =>
                {
                    if (a.ParsedVersion != null && b.ParsedVersion != null)
                    {
                        int cmp = b.ParsedVersion.CompareTo(a.ParsedVersion);
                        if (cmp != 0)
                        {
                            return cmp;
                        }

                        bool aIsPrerelease = a.DirName.IndexOf('-') >= 0;
                        bool bIsPrerelease = b.DirName.IndexOf('-') >= 0;
                        if (aIsPrerelease != bIsPrerelease)
                        {
                            return aIsPrerelease ? 1 : -1;
                        }
                    }
                    else if (a.ParsedVersion != null)
                    {
                        return -1;
                    }
                    else if (b.ParsedVersion != null)
                    {
                        return 1;
                    }

                    return StringComparer.Ordinal.Compare(b.DirName, a.DirName);
                });

                for (int i = 0; i < parsed.Count; i++)
                {
                    results.Add(parsed[i].RoslynDir);
                }
            }
            catch { }

            return results;
        }

        internal static object[] BuildDefaultArgumentTemplate(MethodInfo method)
        {
            if (method == null)
            {
                return null;
            }

            var pars = method.GetParameters();
            var template = new object[pars.Length];
            for (int i = 1; i < pars.Length; i++)
            {
                if (pars[i].DefaultValue != DBNull.Value && pars[i].DefaultValue != null)
                {
                    template[i] = pars[i].DefaultValue;
                }
                else if (pars[i].ParameterType.IsValueType)
                {
                    template[i] = Activator.CreateInstance(pars[i].ParameterType);
                }
                else
                {
                    template[i] = null;
                }
            }

            return template;
        }

        internal static object[] CreateInvocationArguments(object[] template, object firstArg)
        {
            if (template == null || template.Length <= 1)
            {
                return new object[] { firstArg };
            }

            var args = (object[])template.Clone();
            args[0] = firstArg;
            return args;
        }

        internal static object InvokeCreateFromFile(MethodInfo method, string path) =>
            InvokeCreateFromFile(
                method,
                ReferenceEquals(method, CreateFromFileMethod) ? CreateFromFileDefaultArgsTemplate : null,
                path);

        internal static object InvokeCreateFromFile(MethodInfo method, object[] defaultArgsTemplate, string path)
        {
            object[] template = defaultArgsTemplate ?? BuildDefaultArgumentTemplate(method);
            return method.Invoke(null, CreateInvocationArguments(template, path));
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
                Assembly loadedCodeAnalysis = null;
                Assembly loadedCSharp = null;
                foreach (var dir in GetCandidateDirectories(dataPath))
                {
                    string codeAnalysisPath = Path.Combine(dir, "Microsoft.CodeAnalysis.dll");
                    string csharpPath = Path.Combine(dir, "Microsoft.CodeAnalysis.CSharp.dll");
                    if (Directory.Exists(dir) && File.Exists(codeAnalysisPath) && File.Exists(csharpPath))
                    {
                        try
                        {
                            LoadOptionalDependency(dir, "System.Collections.Immutable.dll");
                            LoadOptionalDependency(dir, "System.Reflection.Metadata.dll");
                            var caAsm = UnityRuntimeCompat.LoadAssemblyFromPath(codeAnalysisPath);
                            var csAsm = UnityRuntimeCompat.LoadAssemblyFromPath(csharpPath);
                            if (caAsm != null && csAsm != null)
                            {
                                roslynDir = dir;
                                loadedCodeAnalysis = caAsm;
                                loadedCSharp = csAsm;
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
                state.CodeAnalysisAssembly = loadedCodeAnalysis;
                state.CSharpAssembly = loadedCSharp;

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

                state.ParseTextDefaultArgsTemplate = BuildDefaultArgumentTemplate(state.ParseTextMethod);
                state.CreateFromFileDefaultArgsTemplate = BuildDefaultArgumentTemplate(state.CreateFromFileMethod);
                state.EmitDefaultArgsTemplate = BuildDefaultArgumentTemplate(state.EmitMethod);

                Type emitResultType = state.EmitMethod.ReturnType;
                state.EmitResultSuccessProperty = emitResultType != null ? emitResultType.GetProperty("Success") : null;
                state.EmitResultDiagnosticsProperty = emitResultType != null ? emitResultType.GetProperty("Diagnostics") : null;

                state.GetRootMethod = FindGetRootMethod(state.SyntaxTreeType);
                if (state.GetRootMethod != null)
                {
                    state.GetRootInvokeArgs = state.GetRootMethod.GetParameters().Length == 1
                        ? new object[] { CancellationToken.None }
                        : null;
                }

                Type syntaxNodeType = state.CodeAnalysisAssembly.GetType("Microsoft.CodeAnalysis.SyntaxNode");
                if (syntaxNodeType != null)
                {
                    state.DescendantNodesMethod = FindDescendantNodesMethod(syntaxNodeType);
                    if (state.DescendantNodesMethod != null)
                    {
                        state.DescendantNodesInvokeArgs = state.DescendantNodesMethod.GetParameters().Length == 2
                            ? new object[] { null, false }
                            : null;
                    }

                    state.SyntaxNodeSpanProperty = syntaxNodeType.GetProperty("Span");
                    state.SyntaxNodeParentProperty = syntaxNodeType.GetProperty("Parent");
                    if (state.SyntaxNodeSpanProperty != null)
                    {
                        Type textSpanType = state.SyntaxNodeSpanProperty.PropertyType;
                        state.TextSpanStartProperty = textSpanType.GetProperty("Start");
                        state.TextSpanLengthProperty = textSpanType.GetProperty("Length");
                    }
                }

                state.UsingDirectiveSyntaxType = state.CSharpAssembly.GetType("Microsoft.CodeAnalysis.CSharp.Syntax.UsingDirectiveSyntax");
                state.ReturnStatementSyntaxType = state.CSharpAssembly.GetType("Microsoft.CodeAnalysis.CSharp.Syntax.ReturnStatementSyntax");
                state.MethodDeclarationSyntaxType = state.CSharpAssembly.GetType("Microsoft.CodeAnalysis.CSharp.Syntax.MethodDeclarationSyntax");
                state.SimpleLambdaExpressionSyntaxType = state.CSharpAssembly.GetType("Microsoft.CodeAnalysis.CSharp.Syntax.SimpleLambdaExpressionSyntax");
                state.ParenthesizedLambdaExpressionSyntaxType = state.CSharpAssembly.GetType("Microsoft.CodeAnalysis.CSharp.Syntax.ParenthesizedLambdaExpressionSyntax");
                state.AnonymousMethodExpressionSyntaxType = state.CSharpAssembly.GetType("Microsoft.CodeAnalysis.CSharp.Syntax.AnonymousMethodExpressionSyntax");
                state.LocalFunctionStatementSyntaxType = state.CSharpAssembly.GetType("Microsoft.CodeAnalysis.CSharp.Syntax.LocalFunctionStatementSyntax");
                state.ReturnStatementExpressionProperty = state.ReturnStatementSyntaxType != null ? state.ReturnStatementSyntaxType.GetProperty("Expression") : null;
                state.MethodDeclarationIdentifierProperty = state.MethodDeclarationSyntaxType != null ? state.MethodDeclarationSyntaxType.GetProperty("Identifier") : null;

                if (!HasRequiredSyntaxMembers(state))
                {
                    state.UnsupportedReason = "Could not bind all required Roslyn syntax reflection members.";
                    return state;
                }

                try
                {
                    string testPath = UnityRuntimeCompat.GetLoadedAssemblyPath(typeof(object).Assembly);
                    if (string.IsNullOrEmpty(testPath) && UnityRuntimeCompat.IsCoreClrRuntime)
                    {
                        string runtimeDir = System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory();
                        if (!string.IsNullOrEmpty(runtimeDir))
                        {
                            testPath = Path.Combine(runtimeDir, "System.Private.CoreLib.dll");
                        }
                    }
                    if (!string.IsNullOrEmpty(testPath) && File.Exists(testPath))
                    {
                        var testRef = InvokeCreateFromFile(state.CreateFromFileMethod, state.CreateFromFileDefaultArgsTemplate, testPath);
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
                try { UnityRuntimeCompat.LoadAssemblyFromPath(path); } catch { }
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

        internal static MethodInfo FindGetRootMethod(Type syntaxTreeType)
        {
            if (syntaxTreeType == null)
            {
                return null;
            }

            return syntaxTreeType.GetMethod(
                    "GetRoot",
                    BindingFlags.Public | BindingFlags.Instance,
                    null,
                    new Type[] { typeof(CancellationToken) },
                    null)
                ?? syntaxTreeType.GetMethod(
                    "GetRoot",
                    BindingFlags.Public | BindingFlags.Instance,
                    null,
                    Type.EmptyTypes,
                    null);
        }

        internal static MethodInfo FindDescendantNodesMethod(Type syntaxNodeType)
        {
            if (syntaxNodeType == null)
            {
                return null;
            }

            return syntaxNodeType.GetMethod(
                    "DescendantNodes",
                    BindingFlags.Public | BindingFlags.Instance,
                    null,
                    new Type[] { typeof(Func<,>).MakeGenericType(syntaxNodeType, typeof(bool)), typeof(bool) },
                    null)
                ?? syntaxNodeType.GetMethod(
                    "DescendantNodes",
                    BindingFlags.Public | BindingFlags.Instance,
                    null,
                    Type.EmptyTypes,
                    null);
        }

        internal static bool HasRequiredSyntaxMembers(InitializationState state)
        {
            return state != null &&
                state.GetRootMethod != null &&
                state.DescendantNodesMethod != null &&
                state.SyntaxNodeSpanProperty != null &&
                state.SyntaxNodeParentProperty != null &&
                state.TextSpanStartProperty != null &&
                state.TextSpanLengthProperty != null &&
                state.UsingDirectiveSyntaxType != null &&
                state.ReturnStatementSyntaxType != null &&
                state.MethodDeclarationSyntaxType != null &&
                state.SimpleLambdaExpressionSyntaxType != null &&
                state.ParenthesizedLambdaExpressionSyntaxType != null &&
                state.AnonymousMethodExpressionSyntaxType != null &&
                state.LocalFunctionStatementSyntaxType != null &&
                state.ReturnStatementExpressionProperty != null &&
                state.MethodDeclarationIdentifierProperty != null;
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
                string location = UnityRuntimeCompat.GetLoadedAssemblyPath(loadedAssembly);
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

                string roslynDir = RoslynDirectory;
                if (!string.IsNullOrEmpty(roslynDir))
                {
                    string roslynPath = Path.Combine(roslynDir, simpleName + ".dll");
                    if (File.Exists(roslynPath))
                    {
                        return UnityRuntimeCompat.LoadAssemblyFromPath(roslynPath);
                    }
                }

                string scriptPath = Path.GetFullPath(Path.Combine(UnityLeanMcpPaths.ProjectRoot, "Library", "ScriptAssemblies", simpleName + ".dll"));
                if (File.Exists(scriptPath))
                {
                    return UnityRuntimeCompat.LoadAssemblyFromPath(scriptPath);
                }

                string pluginPath = UnityEditor.Compilation.CompilationPipeline.GetPrecompiledAssemblyPathFromAssemblyName(simpleName);
                if (!string.IsNullOrEmpty(pluginPath) && File.Exists(pluginPath))
                {
                    return UnityRuntimeCompat.LoadAssemblyFromPath(pluginPath);
                }
            }
            catch { }

            return null;
        }
    }
}
