using System;
using System.Collections.ObjectModel;

namespace UnityEditor
{
    public enum BuildTarget
    {
        NoTarget = -2,
        StandaloneOSX = 2,
        StandaloneWindows = 5,
        iOS = 9,
        Android = 13,
        StandaloneWindows64 = 19,
        WebGL = 20,
        StandaloneLinux64 = 24
    }

    public enum BuildTargetGroup
    {
        Unknown = 0,
        Standalone = 1,
        iOS = 4,
        Android = 7,
        WebGL = 13
    }

    public static class EditorUserBuildSettings
    {
        public static BuildTarget activeBuildTarget { get; set; } = BuildTarget.StandaloneWindows64;

        public static void Reset()
        {
            activeBuildTarget = BuildTarget.StandaloneWindows64;
        }
    }

    public static class BuildPipeline
    {
        public static Func<BuildTarget, BuildTargetGroup>? GetBuildTargetGroupFunc;
        public static Func<BuildTargetGroup, BuildTarget, bool>? IsBuildTargetSupportedFunc;

        public static BuildTargetGroup GetBuildTargetGroup(BuildTarget platform)
        {
            if (GetBuildTargetGroupFunc != null)
            {
                return GetBuildTargetGroupFunc(platform);
            }

            return platform switch
            {
                BuildTarget.StandaloneWindows or
                BuildTarget.StandaloneWindows64 or
                BuildTarget.StandaloneOSX or
                BuildTarget.StandaloneLinux64 => BuildTargetGroup.Standalone,
                BuildTarget.Android => BuildTargetGroup.Android,
                BuildTarget.iOS => BuildTargetGroup.iOS,
                BuildTarget.WebGL => BuildTargetGroup.WebGL,
                _ => BuildTargetGroup.Unknown
            };
        }

        public static bool IsBuildTargetSupported(BuildTargetGroup buildTargetGroup, BuildTarget target)
        {
            if (IsBuildTargetSupportedFunc != null)
            {
                return IsBuildTargetSupportedFunc(buildTargetGroup, target);
            }

            return buildTargetGroup != BuildTargetGroup.Unknown && target != BuildTarget.NoTarget;
        }

        public static void Reset()
        {
            GetBuildTargetGroupFunc = null;
            IsBuildTargetSupportedFunc = null;
        }
    }
}

namespace UnityEditor.Build.Player
{
    [Flags]
    public enum ScriptCompilationOptions
    {
        None = 0,
        DevelopmentBuild = 1,
        Assertions = 2
    }

    public struct ScriptCompilationSettings
    {
        public BuildTarget target { get; set; }
        public BuildTargetGroup group { get; set; }
        public ScriptCompilationOptions options { get; set; }
        public string[]? extraScriptingDefines { get; set; }
    }

    public struct ScriptCompilationResult
    {
        public ReadOnlyCollection<string>? assemblies { get; set; }
    }

    public static class PlayerBuildInterface
    {
        public static Func<ScriptCompilationSettings, string, ScriptCompilationResult>? CompilePlayerScriptsFunc;

        public static ScriptCompilationResult CompilePlayerScripts(
            ScriptCompilationSettings input,
            string tempOutputFolder)
        {
            if (CompilePlayerScriptsFunc != null)
            {
                return CompilePlayerScriptsFunc(input, tempOutputFolder);
            }

            return new ScriptCompilationResult
            {
                assemblies = new ReadOnlyCollection<string>(new[] { "Assembly-CSharp.dll" })
            };
        }

        public static void Reset()
        {
            CompilePlayerScriptsFunc = null;
        }
    }
}
