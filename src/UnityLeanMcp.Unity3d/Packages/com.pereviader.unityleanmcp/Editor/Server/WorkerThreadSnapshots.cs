using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;

namespace UnityLeanMcp
{
    /// <summary>
    /// Immutable data read by socket worker threads. These types deliberately have
    /// no Unity dependencies so a worker can inspect durable state while the
    /// main thread is executing synchronously or reloading its domain.
    /// </summary>
    internal sealed class WorkerTestRunStateSnapshot
    {
        public WorkerTestRunStateSnapshot(string runId)
        {
            RunId = runId;
        }

        public string RunId { get; }
    }

    internal static class WorkerThreadSnapshots
    {
        internal static bool TryReadTestRunState(string path, out WorkerTestRunStateSnapshot snapshot)
        {
            snapshot = null;
            if (!TryReadObject(path, out var values))
            {
                return false;
            }

            string runId = GetString(values, "runId");
            if (string.IsNullOrEmpty(runId))
            {
                return false;
            }

            snapshot = new WorkerTestRunStateSnapshot(runId);
            return true;
        }

        internal static string ReadFileWithRetry(string path, int maxRetries = 3, int delayMs = 10)
        {
            if (string.IsNullOrEmpty(path) || maxRetries <= 0)
            {
                return null;
            }

            for (int i = 0; i < maxRetries; i++)
            {
                try
                {
                    using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    using (var reader = new StreamReader(stream, Encoding.UTF8))
                    {
                        return reader.ReadToEnd();
                    }
                }
                catch (FileNotFoundException)
                {
                    return null;
                }
                catch (DirectoryNotFoundException)
                {
                    return null;
                }
                catch (IOException) when (i < maxRetries - 1)
                {
                    Thread.Sleep(delayMs);
                }
                catch (UnauthorizedAccessException) when (i < maxRetries - 1)
                {
                    Thread.Sleep(delayMs);
                }
                catch (IOException)
                {
                    return null;
                }
                catch (UnauthorizedAccessException)
                {
                    return null;
                }
            }
            return null;
        }

        private static bool TryReadObject(string path, out Dictionary<string, object> values)
        {
            values = null;
            if (string.IsNullOrEmpty(path) || !File.Exists(path))
            {
                return false;
            }

            string json = ReadFileWithRetry(path);
            if (string.IsNullOrWhiteSpace(json))
            {
                return false;
            }

            try
            {
                values = UnityLeanJson.DeserializeObject(json, StringComparer.OrdinalIgnoreCase);
                return values != null;
            }
            catch (FormatException)
            {
                return false;
            }
            catch (ArgumentException)
            {
                return false;
            }
        }

        private static string GetString(Dictionary<string, object> values, string key)
        {
            return values.TryGetValue(key, out var value) ? value as string : null;
        }
    }
}

