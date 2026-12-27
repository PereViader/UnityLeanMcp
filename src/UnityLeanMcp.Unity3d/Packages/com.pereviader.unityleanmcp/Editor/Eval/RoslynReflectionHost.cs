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
            public readonly bool IsSupported;
            public readonly string UnsupportedReason;

            public readonly Assembly CodeAnalysisAssembly;
            public readonly string RoslynDirectory;

            public readonly MethodInfo ParseTextMethod;
            public readonly MethodInfo CreateFromFileMethod;
            public readonly MethodInfo CreateCompilationMethod;
            public readonly MethodInfo AddSyntaxTreesMethod;
            public readonly MethodInfo EmitMethod;
            public readonly MethodInfo GetRootMethod;
            public readonly MethodInfo DescendantNodesMethod;

            public readonly object[] ParseTextDefaultArgsTemplate;
            public readonly object[] CreateFromFileDefaultArgsTemplate;
            public readonly object[] EmitDefaultArgsTemplate;
            public readonly object[] GetRootInvokeArgs;
            public readonly object[] DescendantNodesInvokeArgs;

            public readonly PropertyInfo EmitResultSuccessProperty;
            public readonly PropertyInfo EmitResultDiagnosticsProperty;
            public readonly PropertyInfo SyntaxNodeSpanProperty;
            public readonly PropertyInfo SyntaxNodeParentProperty;
            public readonly PropertyInfo TextSpanStartProperty;
            public readonly PropertyInfo TextSpanLengthProperty;
            public readonly PropertyInfo ReturnStatementExpressionProperty;
            public readonly PropertyInfo MethodDeclarationIdentifierProperty;

            public readonly Type CompilationType;
            public readonly Type SyntaxTreeType;
            public readonly Type SyntaxTreeBaseType;
            public readonly Type MetadataReferenceType;
            public readonly Type UsingDirectiveSyntaxType;
            public readonly Type ReturnStatementSyntaxType;
            public readonly Type MethodDeclarationSyntaxType;
            public readonly Type SimpleLambdaExpressionSyntaxType;
            public readonly Type ParenthesizedLambdaExpressionSyntaxType;
            public readonly Type AnonymousMethodExpressionSyntaxType;
            public readonly Type LocalFunctionStatementSyntaxType;
            public readonly object CompilationOptions;

            internal InitializationState(string dataPath)
            {
                UnsupportedReason = "";

                try
                {
                    if (string.IsNullOrEmpty(dataPath) || !Directory.Exists(dataPath))
                    {
                        UnsupportedReason = "EditorApplication.applicationContentsPath is invalid or does not exist.";
                        return;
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
                        UnsupportedReason = "Roslyn compiler assemblies (Microsoft.CodeAnalysis.CSharp.dll) could not be found or loaded in the Unity Editor installation.";
                        return;
                    }

                    RoslynDirectory = NormalizeDirectoryPrefix(roslynDir);
                    CodeAnalysisAssembly = loadedCodeAnalysis;
                    Assembly csharpAssembly = loadedCSharp;

                    SyntaxTreeType = csharpAssembly.GetType("Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree");
                    SyntaxTreeBaseType = CodeAnalysisAssembly.GetType("Microsoft.CodeAnalysis.SyntaxTree");
                    CompilationType = csharpAssembly.GetType("Microsoft.CodeAnalysis.CSharp.CSharpCompilation");
                    Type compilationOptionsType = csharpAssembly.GetType("Microsoft.CodeAnalysis.CSharp.CSharpCompilationOptions");
                    MetadataReferenceType = CodeAnalysisAssembly.GetType("Microsoft.CodeAnalysis.MetadataReference");
                    var outputKindEnum = CodeAnalysisAssembly.GetType("Microsoft.CodeAnalysis.OutputKind");

                    if (SyntaxTreeType == null || SyntaxTreeBaseType == null || CompilationType == null || compilationOptionsType == null || MetadataReferenceType == null || outputKindEnum == null)
                    {
                        UnsupportedReason = "Failed to resolve required Roslyn reflection types.";
                        return;
                    }

                    ParseTextMethod = FindParseTextMethod(SyntaxTreeType);
                    CreateFromFileMethod = FindCreateFromFileMethod(MetadataReferenceType);
                    CompilationOptions = CreateCompilationOptions(compilationOptionsType, outputKindEnum);
                    CreateCompilationMethod = FindCreateCompilationMethod(CompilationType, compilationOptionsType);
                    AddSyntaxTreesMethod = FindAddSyntaxTreesMethod(CompilationType, SyntaxTreeBaseType);
                    EmitMethod = FindEmitMethod(CompilationType);

                    if (ParseTextMethod == null || CreateFromFileMethod == null || CompilationOptions == null || CreateCompilationMethod == null || AddSyntaxTreesMethod == null || EmitMethod == null)
                    {
                        UnsupportedReason = "Could not bind all required Roslyn methods.";
                        return;
                    }

                    ParseTextDefaultArgsTemplate = BuildDefaultArgumentTemplate(ParseTextMethod);
                    CreateFromFileDefaultArgsTemplate = BuildDefaultArgumentTemplate(CreateFromFileMethod);
                    EmitDefaultArgsTemplate = BuildDefaultArgumentTemplate(EmitMethod);

                    Type emitResultType = EmitMethod.ReturnType;
                    EmitResultSuccessProperty = emitResultType != null ? emitResultType.GetProperty("Success") : null;
                    EmitResultDiagnosticsProperty = emitResultType != null ? emitResultType.GetProperty("Diagnostics") : null;

                    GetRootMethod = FindGetRootMethod(SyntaxTreeType);
                    if (GetRootMethod != null)
                    {
                        GetRootInvokeArgs = GetRootMethod.GetParameters().Length == 1
                            ? new object[] { CancellationToken.None }
                            : null;
                    }

                    Type syntaxNodeType = CodeAnalysisAssembly.GetType("Microsoft.CodeAnalysis.SyntaxNode");
                    if (syntaxNodeType != null)
                    {
                        DescendantNodesMethod = FindDescendantNodesMethod(syntaxNodeType);
                        if (DescendantNodesMethod != null)
                        {
                            DescendantNodesInvokeArgs = DescendantNodesMethod.GetParameters().Length == 2
                                ? new object[] { null, false }
                                : null;
                        }

                        SyntaxNodeSpanProperty = syntaxNodeType.GetProperty("Span");
                        SyntaxNodeParentProperty = syntaxNodeType.GetProperty("Parent");
                        if (SyntaxNodeSpanProperty != null)
                        {
                            Type textSpanType = SyntaxNodeSpanProperty.PropertyType;
                            TextSpanStartProperty = textSpanType.GetProperty("Start");
                            TextSpanLengthProperty = textSpanType.GetProperty("Length");
                        }
                    }

                    UsingDirectiveSyntaxType = csharpAssembly.GetType("Microsoft.CodeAnalysis.CSharp.Syntax.UsingDirectiveSyntax");
                    ReturnStatementSyntaxType = csharpAssembly.GetType("Microsoft.CodeAnalysis.CSharp.Syntax.ReturnStatementSyntax");
                    MethodDeclarationSyntaxType = csharpAssembly.GetType("Microsoft.CodeAnalysis.CSharp.Syntax.MethodDeclarationSyntax");
                    SimpleLambdaExpressionSyntaxType = csharpAssembly.GetType("Microsoft.CodeAnalysis.CSharp.Syntax.SimpleLambdaExpressionSyntax");
                    ParenthesizedLambdaExpressionSyntaxType = csharpAssembly.GetType("Microsoft.CodeAnalysis.CSharp.Syntax.ParenthesizedLambdaExpressionSyntax");
                    AnonymousMethodExpressionSyntaxType = csharpAssembly.GetType("Microsoft.CodeAnalysis.CSharp.Syntax.AnonymousMethodExpressionSyntax");
                    LocalFunctionStatementSyntaxType = csharpAssembly.GetType("Microsoft.CodeAnalysis.CSharp.Syntax.LocalFunctionStatementSyntax");
                    ReturnStatementExpressionProperty = ReturnStatementSyntaxType != null ? ReturnStatementSyntaxType.GetProperty("Expression") : null;
                    MethodDeclarationIdentifierProperty = MethodDeclarationSyntaxType != null ? MethodDeclarationSyntaxType.GetProperty("Identifier") : null;

                    if (!HasRequiredSyntaxMembers(this))
                    {
                        UnsupportedReason = "Could not bind all required Roslyn syntax reflection members.";
                        return;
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
                            var testRef = InvokeCreateFromFile(CreateFromFileMethod, CreateFromFileDefaultArgsTemplate, testPath);
                            if (testRef == null)
                            {
                                UnsupportedReason = "MetadataReference.CreateFromFile returned null.";
                                return;
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        UnsupportedReason = "MetadataReference.CreateFromFile failed: " + ex.Message;
                        return;
                    }

                    IsSupported = true;
                }
                catch (Exception ex)
                {
                    UnsupportedReason = "Exception initializing Roslyn compiler: " + ex.Message;
                }
            }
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
        private static InitializationState s_State;
        private static string s_LastUnsupportedReason = "";

        internal static int CachedMetadataReferenceCount => s_MetadataReferenceCache.Count;
        internal static InitializationState CurrentState => Volatile.Read(ref s_State);

        internal static Assembly CodeAnalysisAssembly => Volatile.Read(ref s_State)?.CodeAnalysisAssembly;
        internal static string RoslynDirectory => Volatile.Read(ref s_State)?.RoslynDirectory;
        internal static MethodInfo ParseTextMethod => Volatile.Read(ref s_State)?.ParseTextMethod;
        internal static MethodInfo CreateFromFileMethod => Volatile.Read(ref s_State)?.CreateFromFileMethod;
        internal static MethodInfo CreateCompilationMethod => Volatile.Read(ref s_State)?.CreateCompilationMethod;
        internal static MethodInfo AddSyntaxTreesMethod => Volatile.Read(ref s_State)?.AddSyntaxTreesMethod;
        internal static MethodInfo EmitMethod => Volatile.Read(ref s_State)?.EmitMethod;
        internal static MethodInfo GetRootMethod => Volatile.Read(ref s_State)?.GetRootMethod;
        internal static MethodInfo DescendantNodesMethod => Volatile.Read(ref s_State)?.DescendantNodesMethod;
        internal static object[] ParseTextDefaultArgsTemplate => Volatile.Read(ref s_State)?.ParseTextDefaultArgsTemplate;
        internal static object[] CreateFromFileDefaultArgsTemplate => Volatile.Read(ref s_State)?.CreateFromFileDefaultArgsTemplate;
        internal static object[] EmitDefaultArgsTemplate => Volatile.Read(ref s_State)?.EmitDefaultArgsTemplate;
        internal static object[] GetRootInvokeArgs => Volatile.Read(ref s_State)?.GetRootInvokeArgs;
        internal static object[] DescendantNodesInvokeArgs => Volatile.Read(ref s_State)?.DescendantNodesInvokeArgs;
        internal static PropertyInfo EmitResultSuccessProperty => Volatile.Read(ref s_State)?.EmitResultSuccessProperty;
        internal static PropertyInfo EmitResultDiagnosticsProperty => Volatile.Read(ref s_State)?.EmitResultDiagnosticsProperty;
        internal static PropertyInfo SyntaxNodeSpanProperty => Volatile.Read(ref s_State)?.SyntaxNodeSpanProperty;
        internal static PropertyInfo SyntaxNodeParentProperty => Volatile.Read(ref s_State)?.SyntaxNodeParentProperty;
        internal static PropertyInfo TextSpanStartProperty => Volatile.Read(ref s_State)?.TextSpanStartProperty;
        internal static PropertyInfo TextSpanLengthProperty => Volatile.Read(ref s_State)?.TextSpanLengthProperty;
        internal static PropertyInfo ReturnStatementExpressionProperty => Volatile.Read(ref s_State)?.ReturnStatementExpressionProperty;
        internal static PropertyInfo MethodDeclarationIdentifierProperty => Volatile.Read(ref s_State)?.MethodDeclarationIdentifierProperty;
        internal static Type CompilationType => Volatile.Read(ref s_State)?.CompilationType;
        internal static Type SyntaxTreeType => Volatile.Read(ref s_State)?.SyntaxTreeType;
        internal static Type SyntaxTreeBaseType => Volatile.Read(ref s_State)?.SyntaxTreeBaseType;
        internal static Type MetadataReferenceType => Volatile.Read(ref s_State)?.MetadataReferenceType;
        internal static Type UsingDirectiveSyntaxType => Volatile.Read(ref s_State)?.UsingDirectiveSyntaxType;
        internal static Type ReturnStatementSyntaxType => Volatile.Read(ref s_State)?.ReturnStatementSyntaxType;
        internal static Type MethodDeclarationSyntaxType => Volatile.Read(ref s_State)?.MethodDeclarationSyntaxType;
        internal static Type SimpleLambdaExpressionSyntaxType => Volatile.Read(ref s_State)?.SimpleLambdaExpressionSyntaxType;
        internal static Type ParenthesizedLambdaExpressionSyntaxType => Volatile.Read(ref s_State)?.ParenthesizedLambdaExpressionSyntaxType;
        internal static Type AnonymousMethodExpressionSyntaxType => Volatile.Read(ref s_State)?.AnonymousMethodExpressionSyntaxType;
        internal static Type LocalFunctionStatementSyntaxType => Volatile.Read(ref s_State)?.LocalFunctionStatementSyntaxType;
        internal static object CompilationOptions => Volatile.Read(ref s_State)?.CompilationOptions;

        public static RoslynSupportStatus GetSupportStatus()
        {
            if (Volatile.Read(ref s_State) != null)
            {
                return new RoslynSupportStatus(true, "");
            }

            lock (s_Lock)
            {
                InitializationState state = EnsureInitializedLocked();
                if (state != null)
                {
                    return new RoslynSupportStatus(true, "");
                }

                return new RoslynSupportStatus(false, s_LastUnsupportedReason);
            }
        }

        internal static void EnsureInitialized()
        {
            if (Volatile.Read(ref s_State) != null)
            {
                return;
            }

            lock (s_Lock)
            {
                EnsureInitializedLocked();
            }
        }

        private static InitializationState EnsureInitializedLocked()
        {
            InitializationState existing = Volatile.Read(ref s_State);
            if (existing != null)
            {
                return existing;
            }

            var state = new InitializationState(EditorApplication.applicationContentsPath);
            if (!state.IsSupported)
            {
                s_LastUnsupportedReason = state.UnsupportedReason ?? "";
                return null;
            }

            s_LastUnsupportedReason = "";

#pragma warning disable CS8622
            AppDomain.CurrentDomain.AssemblyResolve -= OnAssemblyResolve;
            AppDomain.CurrentDomain.AssemblyResolve += OnAssemblyResolve;
            AppDomain.CurrentDomain.AssemblyLoad -= OnAssemblyLoad;
            AppDomain.CurrentDomain.AssemblyLoad += OnAssemblyLoad;
#pragma warning restore CS8622

            Volatile.Write(ref s_State, state);
            return state;
        }

        internal static void ResetState()
        {
            lock (s_Lock)
            {
#pragma warning disable CS8622
                AppDomain.CurrentDomain.AssemblyResolve -= OnAssemblyResolve;
                AppDomain.CurrentDomain.AssemblyLoad -= OnAssemblyLoad;
#pragma warning restore CS8622
                Volatile.Write(ref s_State, null);
                s_LastUnsupportedReason = "";
                s_MetadataReferenceCache.Clear();
                RoslynCompilerHelper.InvalidateCompilationCache();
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

        internal static object InvokeCreateFromFile(MethodInfo method, string path)
        {
            InitializationState state = Volatile.Read(ref s_State);
            return InvokeCreateFromFile(
                method,
                state != null && ReferenceEquals(method, state.CreateFromFileMethod)
                    ? state.CreateFromFileDefaultArgsTemplate
                    : null,
                path);
        }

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
