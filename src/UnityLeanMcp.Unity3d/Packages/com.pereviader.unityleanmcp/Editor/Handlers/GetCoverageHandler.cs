#nullable disable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using UnityEngine;
using UnityEngine.TestTools;

namespace UnityLeanMcp
{
    internal class GetCoverageHandler : ICommandHandler
    {
        public CommandExecutionTarget ExecutionTarget => CommandExecutionTarget.MainThread;
        public bool IsMutating => false;
        public bool RequiresCompilationSettled => false;

        public void Handle(string payload, StreamWriter writer)
        {
            var activeOp = UnityCommandGate.ReadSnapshot();
            if (activeOp != null)
            {
                writer.WriteLine($"BUSY {activeOp.Kind} {activeOp.OperationId}");
                return;
            }

            string trimmedPayload = (payload ?? "").Trim();
            if (string.IsNullOrEmpty(trimmedPayload))
            {
                writer.WriteLine("ERROR: Missing arguments");
                return;
            }

            string unescapedJson = ProtocolCodec.UnescapeLine(trimmedPayload);
            GetCoverageArgs args = null;
            try
            {
                args = JsonUtility.FromJson<GetCoverageArgs>(unescapedJson);
            }
            catch (Exception ex)
            {
                writer.WriteLine($"ERROR: Invalid JSON for GetCoverageArgs: {ProtocolCodec.EscapeLine(ex.Message)}");
                return;
            }

            if (args == null || args.paths == null || args.paths.Length == 0)
            {
                writer.WriteLine("ERROR: Missing or empty 'paths' argument");
                return;
            }

            for (int i = 0; i < args.paths.Length; i++)
            {
                if (string.IsNullOrWhiteSpace(args.paths[i]))
                {
                    writer.WriteLine("ERROR: The 'paths' parameter contains an empty or whitespace-only path.");
                    return;
                }
            }

            string projectRoot = UnityLeanMcpPaths.ProjectRoot.Replace('\\', '/').TrimEnd('/') + "/";

            // Validate that requested paths exist on disk before querying runtime stats
            var nonExistentPaths = new List<string>();
            var resolvedPaths = new List<string>();
            foreach (var rawPath in args.paths)
            {
                if (!RealPathResolver.TryResolveExistingPath(rawPath, projectRoot, out string fullPath))
                {
                    string trimmed = rawPath.Trim();
                    if (!nonExistentPaths.Contains(trimmed, RealPathResolver.PathComparer))
                    {
                        nonExistentPaths.Add(trimmed);
                    }
                }
                else
                {
                    resolvedPaths.Add(fullPath);
                }
            }

            if (nonExistentPaths.Count > 0)
            {
                if (nonExistentPaths.Count == 1)
                {
                    writer.WriteLine($"FAILURE Path does not exist: '{nonExistentPaths[0]}'.");
                }
                else
                {
                    writer.WriteLine($"FAILURE Specified paths do not exist: {string.Join(", ", nonExistentPaths.Select(p => $"'{p}'"))}.");
                }
                return;
            }

            WriteCoverage(resolvedPaths, projectRoot, writer);
        }

        internal static void WriteCoverage(List<string> resolvedPaths, string projectRoot, StreamWriter writer)
        {
            var captured = CoverageLifecycleManager.ReadCapturedCoverage();
            if (captured?.files == null)
            {
                writer.WriteLine("FAILURE No coverage data recorded. Run 'unity_test' with coverage: true first.");
                return;
            }

            if (captured.inputsChangedDuringRun)
            {
                writer.WriteLine("FAILURE Coverage data is obsolete because compilation inputs changed during or after the test run. Run 'unity_test' with coverage: true to measure the current code.");
                return;
            }

            string currentIdentity;
            try
            {
                currentIdentity = CompilationInputIdentityCalculator.ComputeCompilationInputIdentity();
            }
            catch (Exception ex)
            {
                writer.WriteLine($"FAILURE Could not verify whether coverage matches current compilation inputs: {ProtocolCodec.EscapeLine(ex.Message)} Run 'unity_test' with coverage: true to measure the current code.");
                return;
            }

            if (!string.Equals(captured.inputIdentity, currentIdentity, StringComparison.Ordinal))
            {
                writer.WriteLine("FAILURE Coverage data is obsolete because compilation inputs changed during or after the test run. Run 'unity_test' with coverage: true to measure the current code.");
                return;
            }

            // Normalize requested filter paths
            var normalizedFilters = new List<string>();
            foreach (var rawPath in resolvedPaths)
            {
                string p = RealPathResolver.NormalizePathRelativeToProject(rawPath, projectRoot);

                // If path is not empty and does not end in .cs, ensure trailing slash for directory matching
                if (!string.IsNullOrEmpty(p) && !p.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) && !p.EndsWith("/"))
                {
                    p += "/";
                }

                normalizedFilters.Add(p);
            }

            if (normalizedFilters.Count == 0)
            {
                writer.WriteLine("ERROR: No valid paths provided");
                return;
            }

            var reports = captured.files.Where(r => RealPathResolver.MatchesAnyFilter(r.path, normalizedFilters)).ToList();

            foreach (string filter in normalizedFilters)
            {
                if (filter.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) &&
                    !reports.Any(r => r.path.Equals(filter, RealPathResolver.PathComparison)))
                {
                    reports.Add(CoverageSequencePointHarvester.CreateEmptyFileReport(filter));
                }
            }

            string json = JsonUtility.ToJson(new CoverageResponsePayload
            {
                files = reports.OrderBy(r => r.path, RealPathResolver.PathComparer).ToList()
            });
            writer.WriteLine($"SUCCESS {ProtocolCodec.EscapeLine(json)}");
        }
    }
}
