#nullable disable
#pragma warning disable CS0618

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using UnityEditor;
using UnityEditor.Build.Player;
using UnityEditor.Compilation;
using UnityEngine;

namespace UnityLeanMcp
{
    public static partial class Inspect
    {
        private const int DefaultCompilePlayerScriptsMaxWarnings = 10;

#if UNITY_7000_0_OR_NEWER
        // Unity 7's CoreCLR/MSBuild pipeline compiles player scripts into its own build cache
        // and returns an empty ScriptCompilationResult.assemblies collection even on success.
        internal const bool DefaultTreatEmptyAssembliesAsFailure = false;
#else
        internal const bool DefaultTreatEmptyAssembliesAsFailure = true;
#endif

        internal static bool TreatEmptyAssembliesAsFailure = DefaultTreatEmptyAssembliesAsFailure;

        private static readonly Regex s_DiagnosticCodePrefixRegex = new Regex(
            @"^((?:.+?:\s*)?(?:error|warning)\s+)[A-Za-z]{2,}\d{3,}:\s*",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

        /// <summary>
        /// Runs a dry player-script compilation via <see cref="PlayerBuildInterface.CompilePlayerScripts"/>
        /// into a temporary directory under <c>Temp/</c> without running a full player build, mutating
        /// <see cref="EditorUserBuildSettings.activeBuildTarget"/>, or clearing the Console.
        /// Catches <c>#if !UNITY_EDITOR</c> leaks, <c>UnityEditor</c> references in runtime assemblies,
        /// and target-platform compilation errors while isolating <see cref="UnityLeanMcpCompilationTracker"/>.
        /// </summary>
        public static string CompilePlayerScripts(
            BuildTarget? target = null,
            int maxWarnings = DefaultCompilePlayerScriptsMaxWarnings,
            CancellationToken cancellationToken = default)
        {
            int effectiveMaxWarnings = Math.Max(0, maxWarnings);

            CancellationTokenSource linkedCts = null;
            CancellationToken effectiveToken = CreateEffectiveOperationToken(cancellationToken, out linkedCts);
            try
            {
                effectiveToken.ThrowIfCancellationRequested();

                if (EditorApplication.isPlaying || EditorApplication.isPlayingOrWillChangePlaymode)
                {
                    return "Cannot compile player scripts while the Editor is in PlayMode. Exit PlayMode first.";
                }

                if (EditorApplication.isCompiling)
                {
                    return "Cannot compile player scripts while Editor compilation is in progress.";
                }

                if (EditorUtility.scriptCompilationFailed)
                {
                    return "Cannot compile player scripts while Editor script compilation has errors. Fix Editor compilation errors first.";
                }

                if (!TryResolvePlayerBuildTarget(target, out BuildTarget buildTarget, out BuildTargetGroup buildTargetGroup, out string targetError))
                {
                    return targetError;
                }

                effectiveToken.ThrowIfCancellationRequested();

                UnityLeanMcpPaths.EnsureInitialized();
                string baseTempDir = !string.IsNullOrEmpty(UnityLeanMcpPaths.TempDir)
                    ? UnityLeanMcpPaths.TempDir
                    : Path.GetTempPath();
                string tempOutputDir = Path.Combine(
                    baseTempDir,
                    "unity_player_compile_" + Guid.NewGuid().ToString("N"));

                Directory.CreateDirectory(tempOutputDir);

                object captureLock = new object();
                var errors = new List<string>();
                var warnings = new List<string>();
                var seenErrors = new Dictionary<string, (int Index, bool HasCode)>(StringComparer.Ordinal);
                var seenWarnings = new Dictionary<string, (int Index, bool HasCode)>(StringComparer.Ordinal);

                void AddDiagnostic(string formatted, bool isError)
                {
                    if (string.IsNullOrEmpty(formatted))
                    {
                        return;
                    }

                    string canonicalKey = GetCanonicalDiagnosticKey(formatted, out bool hasCode);

                    lock (captureLock)
                    {
                        var list = isError ? errors : warnings;
                        var seen = isError ? seenErrors : seenWarnings;

                        if (seen.TryGetValue(canonicalKey, out var existing))
                        {
                            if (hasCode && !existing.HasCode)
                            {
                                list[existing.Index] = formatted;
                                seen[canonicalKey] = (existing.Index, true);
                            }

                            return;
                        }

                        seen[canonicalKey] = (list.Count, hasCode);
                        list.Add(formatted);
                    }
                }

                void OnAssemblyCompilationFinished(string assemblyPath, CompilerMessage[] messages)
                {
                    if (messages == null || messages.Length == 0)
                    {
                        return;
                    }

                    for (int i = 0; i < messages.Length; i++)
                    {
                        var msg = messages[i];
                        if (msg.type == CompilerMessageType.Error || msg.type == CompilerMessageType.Warning)
                        {
                            bool isError = msg.type == CompilerMessageType.Error;
                            string formatted = UnityLeanMcpCompilationTracker.FormatCompilerDiagnostic(
                                msg.message,
                                msg.file,
                                msg.line,
                                msg.column,
                                isError);
                            AddDiagnostic(formatted, isError);
                        }
                    }
                }

                void OnLogMessageReceived(string condition, string stackTrace, LogType type)
                {
                    if (type != LogType.Error &&
                        type != LogType.Exception &&
                        type != LogType.Assert &&
                        type != LogType.Warning)
                    {
                        return;
                    }

                    if (condition != null && condition.StartsWith(InternalHarnessLogPrefix, StringComparison.Ordinal))
                    {
                        return;
                    }

                    bool isError = type != LogType.Warning;
                    string formatted = RefreshErrorLogCapture.FormatDiagnostic(condition, stackTrace, isError);
                    AddDiagnostic(formatted, isError);
                }

                ScriptCompilationResult result = default;
                Exception compileException = null;

                try
                {
                    using (UnityLeanMcpCompilationTracker.BeginPlayerScriptCompilationIsolation())
                    {
                        CompilationPipeline.assemblyCompilationFinished += OnAssemblyCompilationFinished;
                        Application.logMessageReceivedThreaded += OnLogMessageReceived;
                        try
                        {
                            var settings = new ScriptCompilationSettings
                            {
                                target = buildTarget,
                                group = buildTargetGroup,
                                options = ScriptCompilationOptions.None
                            };

                            result = PlayerBuildInterface.CompilePlayerScripts(settings, tempOutputDir);
                        }
                        catch (Exception ex)
                        {
                            compileException = ex;
                        }
                        finally
                        {
                            CompilationPipeline.assemblyCompilationFinished -= OnAssemblyCompilationFinished;
                            Application.logMessageReceivedThreaded -= OnLogMessageReceived;
                        }
                    }
                }
                finally
                {
                    TryDeleteTempOutputDirectory(tempOutputDir);
                }

                if (compileException != null)
                {
                    string exceptionMessage = string.IsNullOrWhiteSpace(compileException.Message)
                        ? compileException.GetType().Name
                        : $"{compileException.GetType().Name}: {compileException.Message}";
                    AddDiagnostic($"error: {exceptionMessage}", isError: true);
                }

                List<string> errorsSnapshot;
                List<string> warningsSnapshot;
                lock (captureLock)
                {
                    errorsSnapshot = new List<string>(errors);
                    warningsSnapshot = new List<string>(warnings);
                }

                int assemblyCount = result.assemblies != null ? result.assemblies.Count : 0;
                bool failed = compileException != null ||
                    errorsSnapshot.Count > 0 ||
                    (TreatEmptyAssembliesAsFailure && assemblyCount == 0);

                if (failed && errorsSnapshot.Count == 0)
                {
                    errorsSnapshot.Add("UnityLeanMcp(1,1): error UC0002: Player script compilation produced no assemblies and no compiler diagnostics were captured.");
                }

                return FormatCompilePlayerScriptsReport(
                    buildTarget,
                    buildTargetGroup,
                    failed,
                    assemblyCount,
                    errorsSnapshot,
                    warningsSnapshot,
                    effectiveMaxWarnings);
            }
            finally
            {
                linkedCts?.Dispose();
            }
        }

        internal static bool TryResolvePlayerBuildTarget(
            BuildTarget? target,
            out BuildTarget buildTarget,
            out BuildTargetGroup buildTargetGroup,
            out string error)
        {
            buildTarget = target ?? EditorUserBuildSettings.activeBuildTarget;
            buildTargetGroup = BuildTargetGroup.Unknown;
            error = null;

            if (!Enum.IsDefined(typeof(BuildTarget), buildTarget))
            {
                error = $"Invalid player build target '{buildTarget}'. {FormatAvailableTargetsHint()}";
                return false;
            }

            if (buildTarget == BuildTarget.NoTarget)
            {
                error = $"Cannot compile player scripts for BuildTarget.NoTarget. {FormatAvailableTargetsHint()}";
                return false;
            }

            buildTargetGroup = BuildPipeline.GetBuildTargetGroup(buildTarget);
            if (buildTargetGroup == BuildTargetGroup.Unknown)
            {
                error = $"Build target '{buildTarget}' maps to BuildTargetGroup.Unknown and cannot be compiled. {FormatAvailableTargetsHint()}";
                return false;
            }

            if (!BuildPipeline.IsBuildTargetSupported(buildTargetGroup, buildTarget))
            {
                error = $"Build target '{buildTarget}' ({buildTargetGroup}) is not supported or its build module is not installed in this Unity Editor. {FormatAvailableTargetsHint()}";
                return false;
            }

            return true;
        }

        private static string FormatAvailableTargetsHint()
        {
            BuildTarget activeTarget = EditorUserBuildSettings.activeBuildTarget;
            var supportedNames = new List<string>();
            var seenValues = new HashSet<BuildTarget>();
            Type buildTargetType = typeof(BuildTarget);

            foreach (string name in Enum.GetNames(buildTargetType))
            {
                FieldInfo field = buildTargetType.GetField(name);
                if (field != null && field.IsDefined(typeof(ObsoleteAttribute), inherit: false))
                {
                    continue;
                }

                BuildTarget candidate = (BuildTarget)Enum.Parse(buildTargetType, name);
                if (candidate == BuildTarget.NoTarget || !seenValues.Add(candidate))
                {
                    continue;
                }

                try
                {
                    BuildTargetGroup group = BuildPipeline.GetBuildTargetGroup(candidate);
                    if (group != BuildTargetGroup.Unknown && BuildPipeline.IsBuildTargetSupported(group, candidate))
                    {
                        supportedNames.Add(name);
                    }
                }
                catch
                {
                }
            }

            supportedNames.Sort(StringComparer.Ordinal);
            if (supportedNames.Count == 0)
            {
                return $"Active: {activeTarget}. No supported player build targets were detected in this Editor.";
            }

            return $"Active: {activeTarget}. Supported in this Editor: {string.Join(", ", supportedNames)}.";
        }

        private static string FormatCompilePlayerScriptsReport(
            BuildTarget buildTarget,
            BuildTargetGroup buildTargetGroup,
            bool failed,
            int assemblyCount,
            List<string> errors,
            List<string> warnings,
            int maxWarnings)
        {
            var sb = new StringBuilder();

            if (!failed)
            {
                if (assemblyCount > 0)
                {
                    string assemblyLabel = assemblyCount == 1 ? "assembly" : "assemblies";
                    if (warnings.Count > 0)
                    {
                        string warningLabel = warnings.Count == 1 ? "warning" : "warnings";
                        sb.AppendLine(string.Format(
                            CultureInfo.InvariantCulture,
                            "Player script compilation succeeded for {0} ({1}): {2} {3} compiled, {4} {5}.",
                            buildTarget,
                            buildTargetGroup,
                            assemblyCount,
                            assemblyLabel,
                            warnings.Count,
                            warningLabel));
                    }
                    else
                    {
                        sb.AppendLine(string.Format(
                            CultureInfo.InvariantCulture,
                            "Player script compilation succeeded for {0} ({1}): {2} {3} compiled.",
                            buildTarget,
                            buildTargetGroup,
                            assemblyCount,
                            assemblyLabel));
                    }
                }
                else if (warnings.Count > 0)
                {
                    string warningLabel = warnings.Count == 1 ? "warning" : "warnings";
                    sb.AppendLine(string.Format(
                        CultureInfo.InvariantCulture,
                        "Player script compilation succeeded for {0} ({1}): {2} {3}.",
                        buildTarget,
                        buildTargetGroup,
                        warnings.Count,
                        warningLabel));
                }
                else
                {
                    sb.AppendLine(string.Format(
                        CultureInfo.InvariantCulture,
                        "Player script compilation succeeded for {0} ({1}).",
                        buildTarget,
                        buildTargetGroup));
                }
            }
            else
            {
                string errorLabel = errors.Count == 1 ? "error" : "errors";
                if (warnings.Count > 0)
                {
                    string warningLabel = warnings.Count == 1 ? "warning" : "warnings";
                    sb.AppendLine(string.Format(
                        CultureInfo.InvariantCulture,
                        "Player script compilation failed for {0} ({1}): {2} {3}, {4} {5}.",
                        buildTarget,
                        buildTargetGroup,
                        errors.Count,
                        errorLabel,
                        warnings.Count,
                        warningLabel));
                }
                else
                {
                    sb.AppendLine(string.Format(
                        CultureInfo.InvariantCulture,
                        "Player script compilation failed for {0} ({1}): {2} {3}.",
                        buildTarget,
                        buildTargetGroup,
                        errors.Count,
                        errorLabel));
                }

                sb.AppendLine("Errors:");
                for (int i = 0; i < errors.Count; i++)
                {
                    sb.Append("- ").AppendLine(errors[i]);
                }
            }

            if (warnings.Count > 0)
            {
                int warningsToReport = Math.Min(warnings.Count, maxWarnings);
                if (warningsToReport > 0)
                {
                    if (failed)
                    {
                        sb.AppendLine();
                    }

                    sb.AppendLine("Warnings:");
                    for (int i = 0; i < warningsToReport; i++)
                    {
                        sb.Append("- ").AppendLine(warnings[i]);
                    }
                }

                if (warnings.Count > warningsToReport)
                {
                    int omitted = warnings.Count - warningsToReport;
                    sb.AppendLine(string.Format(
                        CultureInfo.InvariantCulture,
                        "... and {0} more {1} omitted.",
                        omitted,
                        omitted == 1 ? "warning" : "warnings"));
                }
            }

            return LimitOutput(sb.ToString().TrimEnd());
        }

        private static string GetCanonicalDiagnosticKey(string formatted, out bool hasCompilerCode)
        {
            Match match = s_DiagnosticCodePrefixRegex.Match(formatted);
            if (match.Success)
            {
                hasCompilerCode = true;
                return match.Groups[1].Value + formatted.Substring(match.Length);
            }

            hasCompilerCode = false;
            return formatted;
        }

        private static void TryDeleteTempOutputDirectory(string tempOutputDir)
        {
            if (string.IsNullOrEmpty(tempOutputDir))
            {
                return;
            }

            try
            {
                if (Directory.Exists(tempOutputDir))
                {
                    Directory.Delete(tempOutputDir, recursive: true);
                }
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }
}
