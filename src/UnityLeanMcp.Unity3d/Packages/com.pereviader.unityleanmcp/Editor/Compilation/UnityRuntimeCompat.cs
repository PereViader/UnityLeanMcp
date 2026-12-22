#nullable disable
using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEditor.Compilation;
#if UNITY_7000_0_OR_NEWER
using UnityEngine;
using UnityEngine.Assemblies;
#endif

namespace UnityLeanMcp
{
    internal sealed class CompiledProjectSnapshot
    {
        public string Name;
        public string OutputPath;
        public string ProjectFilePath;
        public bool IsEditorOnly;
        public string FlagsString;
        public string[] Defines;
        public string[] SourceFiles;
        public string[] ReferencePaths;
        public string[] ReferencedProjectNames;
        public ScriptCompilerOptions CompilerOptions;
    }

    internal static class UnityRuntimeCompat
    {
        internal static bool IsCoreClrRuntime =>
            string.Equals(typeof(object).Assembly.GetName().Name, "System.Private.CoreLib", StringComparison.Ordinal);

        internal static IReadOnlyList<System.Reflection.Assembly> GetLoadedAssemblies()
        {
#if UNITY_7000_0_OR_NEWER
            return CurrentAssemblies.GetLoadedAssemblies();
#else
            return AppDomain.CurrentDomain.GetAssemblies();
#endif
        }

        internal static string GetLoadedAssemblyPath(System.Reflection.Assembly assembly)
        {
            if (assembly == null || assembly.IsDynamic)
            {
                return string.Empty;
            }

#if UNITY_7000_0_OR_NEWER
            try
            {
                return assembly.GetLoadedAssemblyPath() ?? string.Empty;
            }
            catch
            {
                return string.Empty;
            }
#else
            try
            {
                return assembly.Location ?? string.Empty;
            }
            catch
            {
                return string.Empty;
            }
#endif
        }

        internal static System.Reflection.Assembly LoadAssemblyFromPath(string path)
        {
#if UNITY_7000_0_OR_NEWER
            return CurrentAssemblies.LoadFromPath(path);
#else
            return System.Reflection.Assembly.LoadFrom(path);
#endif
        }

#if UNITY_7000_0_OR_NEWER
        private static long s_EvalLoadContextId;

        private sealed class EvalAssemblyLoadContext : System.Runtime.Loader.AssemblyLoadContext
        {
            public EvalAssemblyLoadContext(string name) : base(name, isCollectible: true)
            {
            }

            protected override System.Reflection.Assembly Load(System.Reflection.AssemblyName assemblyName)
            {
                if (assemblyName == null || string.IsNullOrEmpty(assemblyName.Name))
                {
                    return null;
                }

                var loaded = CurrentAssemblies.GetLoadedAssemblies();
                for (int i = 0; i < loaded.Count; i++)
                {
                    var candidate = loaded[i];
                    if (candidate != null &&
                        string.Equals(candidate.GetName().Name, assemblyName.Name, StringComparison.OrdinalIgnoreCase))
                    {
                        return candidate;
                    }
                }

                return null;
            }
        }
#endif

        internal static System.Reflection.Assembly LoadAssemblyFromBytes(byte[] rawAssembly)
        {
#if UNITY_7000_0_OR_NEWER
            // CoreCLR forbids loading multiple assemblies with the same simple name (__UnityLeanMcpEval)
            // into the same AssemblyLoadContext, and CurrentAssemblies.LoadFromBytes both returns the
            // first loaded assembly and registers it with an empty path. Loading each emitted eval
            // assembly into its own AssemblyLoadContext preserves Roslyn's ReferenceManager reuse on
            // a fixed assembly name, isolates eval assemblies from CurrentAssemblies, and resolves
            // Unity's collectible script assemblies directly via Load(AssemblyName) instead of
            // AssemblyResolve.
            long id = System.Threading.Interlocked.Increment(ref s_EvalLoadContextId);
            var context = new EvalAssemblyLoadContext("UnityLeanMcpEval_" + id);
            using (var ms = new System.IO.MemoryStream(rawAssembly))
            {
                return context.LoadFromStream(ms);
            }
#else
            return System.Reflection.Assembly.Load(rawAssembly);
#endif
        }

        internal static CompiledProjectSnapshot[] GetCompiledProjects()
        {
#if UNITY_7000_0_OR_NEWER
            var projects = CompilationPipeline.GetProjects(ProjectTarget.Editor);
            if (projects == null || projects.Length == 0)
            {
                return Array.Empty<CompiledProjectSnapshot>();
            }

            var snapshots = new CompiledProjectSnapshot[projects.Length];
            for (int i = 0; i < projects.Length; i++)
            {
                var p = projects[i];
                if (p == null)
                {
                    continue;
                }

                snapshots[i] = new CompiledProjectSnapshot
                {
                    Name = p.name,
                    OutputPath = p.outputPath,
                    ProjectFilePath = p.projectFilePath,
                    IsEditorOnly = p.isEditorOnly,
                    FlagsString = null,
                    Defines = p.defines ?? Array.Empty<string>(),
                    SourceFiles = p.sourceFileRelativePaths ?? Array.Empty<string>(),
                    ReferencePaths = p.referencePaths ?? Array.Empty<string>(),
                    ReferencedProjectNames = p.referencedProjects ?? Array.Empty<string>(),
                    CompilerOptions = null
                };
            }

            return snapshots;
#else
            var assemblies = CompilationPipeline.GetAssemblies();
            if (assemblies == null || assemblies.Length == 0)
            {
                return Array.Empty<CompiledProjectSnapshot>();
            }

            var snapshots = new CompiledProjectSnapshot[assemblies.Length];
            for (int i = 0; i < assemblies.Length; i++)
            {
                var a = assemblies[i];
                if (a == null)
                {
                    continue;
                }

                string[] referencedNames;
                if (a.assemblyReferences != null && a.assemblyReferences.Length > 0)
                {
                    referencedNames = new string[a.assemblyReferences.Length];
                    for (int j = 0; j < a.assemblyReferences.Length; j++)
                    {
                        referencedNames[j] = a.assemblyReferences[j]?.name;
                    }
                }
                else
                {
                    referencedNames = Array.Empty<string>();
                }

                snapshots[i] = new CompiledProjectSnapshot
                {
                    Name = a.name,
                    OutputPath = a.outputPath,
                    ProjectFilePath = null,
                    IsEditorOnly = (a.flags & UnityEditor.Compilation.AssemblyFlags.EditorAssembly) != 0,
                    FlagsString = a.flags.ToString(),
                    Defines = a.defines ?? Array.Empty<string>(),
                    SourceFiles = a.sourceFiles ?? Array.Empty<string>(),
                    ReferencePaths = a.compiledAssemblyReferences ?? Array.Empty<string>(),
                    ReferencedProjectNames = referencedNames,
                    CompilerOptions = a.compilerOptions
                };
            }

            return snapshots;
#endif
        }
    }
}
