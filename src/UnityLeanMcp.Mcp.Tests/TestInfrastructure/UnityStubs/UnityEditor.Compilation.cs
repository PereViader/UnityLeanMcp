using System;

namespace UnityEditor.Compilation
{
    public enum AssembliesType
    {
        Editor,
        Player,
        PlayerWithoutTestAssemblies
    }

    public enum CompilerMessageType
    {
        Error,
        Warning,
        Info
    }

    public struct CompilerMessage
    {
        public string message;
        public string file;
        public int line;
        public int column;
        public CompilerMessageType type;
    }

    public enum CodeOptimization
    {
        None,
        Debug,
        Release
    }

    [Flags]
    public enum AssemblyFlags
    {
        None = 0,
        EditorAssembly = 1
    }

    public class Assembly
    {
        public string name { get; set; } = string.Empty;
        public string outputPath { get; set; } = string.Empty;
        public string[] sourceFiles { get; set; } = System.Array.Empty<string>();
        public string[] compiledAssemblyReferences { get; set; } = System.Array.Empty<string>();
        public Assembly[] assemblyReferences { get; set; } = System.Array.Empty<Assembly>();
        public string[] defines { get; set; } = System.Array.Empty<string>();
        public AssemblyFlags flags { get; set; }
        public ScriptCompilerOptions compilerOptions { get; set; } = new ScriptCompilerOptions();
        public string[] allReferences { get; set; } = System.Array.Empty<string>();
    }

    public class ScriptCompilerOptions
    {
        public string[] AdditionalCompilerArguments { get; set; } = System.Array.Empty<string>();
        public bool AllowUnsafeCode { get; set; }
        public string AnalyzerConfigPath { get; set; } = string.Empty;
        public string ApiCompatibilityLevel { get; set; } = string.Empty;
        public string CodeOptimization { get; set; } = string.Empty;
        public string LanguageVersion { get; set; } = string.Empty;
        public string[] ResponseFiles { get; set; } = System.Array.Empty<string>();
        public string[] RoslynAdditionalFilePaths { get; set; } = System.Array.Empty<string>();
        public string[] RoslynAnalyzerDllPaths { get; set; } = System.Array.Empty<string>();
        public string RoslynAnalyzerRulesetPath { get; set; } = string.Empty;
    }

    [Flags]
    public enum RequestScriptCompilationOptions
    {
        None = 0,
        CleanBuildCache = 1
    }

    public static class CompilationPipeline
    {
        public enum PrecompiledAssemblySources
        {
            UserAssembly = 1,
            UnityEngine = 2,
            UnityEditor = 4,
            SystemAssembly = 8,
            UnityAssembly = 16,
            All = -1
        }

        public static CodeOptimization codeOptimization { get; set; } = CodeOptimization.Debug;
        public static Func<Assembly[]>? GetAssembliesFunc;
        public static Func<string[]>? GetPrecompiledAssemblyPathsFunc;
        public static Action? RequestScriptCompilationAction;
        public static Action<RequestScriptCompilationOptions>? RequestScriptCompilationWithOptionsAction;

        public static event Action<object>? compilationStarted;
        public static event Action<object>? compilationFinished;
        public static event Action<string, CompilerMessage[]>? assemblyCompilationFinished;

        public static void RaiseCompilationStarted(object? context = null) => compilationStarted?.Invoke(context!);
        public static void RaiseCompilationFinished(object? context = null) => compilationFinished?.Invoke(context!);
        public static void RaiseAssemblyCompilationFinished(string assemblyPath, CompilerMessage[] messages) =>
            assemblyCompilationFinished?.Invoke(assemblyPath, messages);

        public static Assembly[] GetAssemblies() => GetAssembliesFunc?.Invoke() ?? System.Array.Empty<Assembly>();
        public static Assembly[] GetAssemblies(AssembliesType assembliesType) => GetAssembliesFunc?.Invoke() ?? System.Array.Empty<Assembly>();
        public static string[] GetPrecompiledAssemblyPaths(PrecompiledAssemblySources sources) => GetPrecompiledAssemblyPathsFunc?.Invoke() ?? System.Array.Empty<string>();
        public static string? GetPrecompiledAssemblyPathFromAssemblyName(string assemblyName) => null;
        public static void RequestScriptCompilation() => RequestScriptCompilationAction?.Invoke();
        public static void RequestScriptCompilation(RequestScriptCompilationOptions options)
        {
            if (RequestScriptCompilationWithOptionsAction != null)
            {
                RequestScriptCompilationWithOptionsAction(options);
            }
            else
            {
                RequestScriptCompilationAction?.Invoke();
            }
        }
    }
}
